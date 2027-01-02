using System.Diagnostics.Eventing.Reader;

namespace QControl.Hal.Sys;

/// <summary>一条 Windows System 日志中的 ACPI 事件（只读诊断，不碰 EC）。</summary>
public readonly record struct AcpiEvent(long RecordId, int Id, DateTime TimeUtc);

/// <summary>一次扫描的结果：窗口内的 13/15 计数、新事件与游标。</summary>
public sealed record AcpiEventScan(
    int Timeouts,
    int Other,
    long Cursor,
    IReadOnlyList<AcpiEvent> Fresh,
    bool QueryOk);

/// <summary>ACPI 13（EC 超时未响应）与 15（返回未请求的数据）的分级策略。</summary>
public static class AcpiEventPolicy
{
    /// <summary>EC 超时未响应：参与熔断统计。</summary>
    public const int TimeoutId = 13;

    /// <summary>返回未请求的数据：只记录，绝不触发熔断（免得无关事件误伤风扇控制）。</summary>
    public const int OtherId = 15;

    /// <summary>统计窗口（分钟）。</summary>
    public const int WindowMinutes = 10;

    /// <summary>窗口内事件 13 达到这个次数 ⇒ 停止曲线写入并交回固件。</summary>
    public const int FuseThreshold = 4;

    /// <summary>查询失败（日志服务不可用等）时返回 false，沿用原有通道自我保护，不做当次判定。</summary>
    public static bool ShouldFuse(int timeoutsInWindow) => timeoutsInWindow >= FuseThreshold;
}

/// <summary>
/// 只读扫描 Windows System 日志里 Provider=ACPI 的 13/15 事件，按 EventRecordID 游标去重。
///
/// <para>
/// 为什么只看 13：13 是「EC 超时未响应」，能用窗口计数识别固件已经不舒服；
/// 15 是「返回未请求的数据」，同一时段常有其它驱动/设备产生，拿它熔断会误伤正常的风扇接管。
/// 时间相近只说明相关，不证明因果 —— 新事件附带的 EC 操作上下文仅用于回放定位。
/// </para>
///
/// <para>
/// 首次扫描只建立游标基线，不把历史旧事件当新事件；查询失败保持游标不动，
/// 且如实返回 <c>QueryOk=false</c>，不据此断定 EC 健康或触发熔断。
/// </para>
/// </summary>
public sealed class AcpiEventWatch
{
    private const string Query =
        "*[System[Provider[@Name='ACPI'] and (EventID=13 or EventID=15) "
        + "and TimeCreated[timediff(@SystemTime) <= 600000]]]";

    private long _cursor = -1;

    public long Cursor => Interlocked.Read(ref _cursor);

    public AcpiEventScan Scan()
    {
        var since = DateTime.UtcNow.AddMinutes(-AcpiEventPolicy.WindowMinutes);
        var found = new List<AcpiEvent>();
        try
        {
            using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, Query));
            while (reader.ReadEvent() is { } ev)
            {
                using (ev)
                {
                    if (ev.Id is not (AcpiEventPolicy.TimeoutId or AcpiEventPolicy.OtherId)) continue;
                    var when = ev.TimeCreated?.ToUniversalTime();
                    if (when is null || when.Value < since) continue;
                    found.Add(new AcpiEvent(ev.RecordId ?? 0, ev.Id, when.Value));
                }
            }
        }
        catch
        {
            // 事件日志服务不可用 / 权限不足：不猜、不动游标、不熔断
            return new AcpiEventScan(0, 0, Cursor, [], false);
        }

        found.Sort(static (a, b) => a.RecordId.CompareTo(b.RecordId));
        var prev = Cursor;
        var fresh = prev < 0 ? [] : found.Where(e => e.RecordId > prev).ToArray();
        var next = NextCursor(prev, found);
        if (next != prev)
            Interlocked.Exchange(ref _cursor, next);

        var timeouts = found.Count(static e => e.Id == AcpiEventPolicy.TimeoutId);
        return new AcpiEventScan(timeouts, found.Count - timeouts, Cursor, fresh, true);
    }

    /// <summary>
    /// 下一拍游标：历史最大值与本次窗口最大值取较大者 —— **只进不退**。
    ///
    /// 为什么不能直接拿 <c>found[^1]</c>：事件日志被清空（或滚动归档重建）后，
    /// 新事件的 EventRecordID 从小号重新编起。若照抄本次窗口的最大值，游标就会倒退，
    /// 下一拍又把同一批事件当成「新事件」重复上报，诊断回放里出现两份同样的记录。
    /// RecordId 取不到（映射为 0）的事件不推进游标。
    /// </summary>
    public static long NextCursor(long prev, IReadOnlyList<AcpiEvent> found)
    {
        var next = prev;
        foreach (var e in found)
            if (e.RecordId > next) next = e.RecordId;
        return next;
    }
}
