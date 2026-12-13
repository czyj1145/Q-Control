using System.Text.Json.Nodes;

namespace QControl.Core.Safety;

/// <summary>一次"要不要自救重启"的裁决。</summary>
public enum HealVerdict
{
    /// <summary>现在就可以重启。</summary>
    Go,

    /// <summary>还得再等等（距上一次太近），<see cref="HealDecision.WaitFor"/> 是还要等多久。</summary>
    Wait,

    /// <summary>一小时内已经救过太多次：停止自救，交给人工。</summary>
    Stop,
}

public readonly record struct HealDecision(HealVerdict Verdict, TimeSpan WaitFor, int Attempts);

/// <summary>
/// 「卡死自救」的**跨进程账本**（`&lt;配置目录&gt;\state\selfheal.json`）。
///
/// <para>
/// 两个执行者共用一本账：进程内的 <see cref="AppState.SelfHealRestart"/> 与进程外的
/// <see cref="Watchdog"/>。共用是必须的 —— 否则同一台机器上"界面卡死 → 进程内重启"
/// 紧接着"看护任务发现端口没起来 → 再重启一次"，两套策略叠起来就是重启风暴。
/// </para>
///
/// <para>
/// 账本记两件事：
/// <list type="bullet">
/// <item><b>wanted</b>：用户是不是**要**这个程序在跑。启动时置 true，正常退出 / 系统关机时置 false。
///   看护任务据此区分"程序崩了/卡了"与"用户自己退出了" —— 少了这一位，用户每次点「退出」
///   都会在两分钟内被看护拉起来。</item>
/// <item><b>times</b>：最近一小时的自救时刻。政策是：前两次立刻救；之后 10 / 20 / 30 分钟退避；
///   一小时内到第 6 次就停手（连续卡死说明还有没修掉的缺陷，反复重启只会把现场冲掉）。</item>
/// </list>
/// </para>
///
/// <para>
/// 时间一律本地时间带时区（与其它状态文件同一条规矩）。读不到 / 文件坏了按"没有记录"处理 ——
/// 宁可多救一次，也不能因为账本坏了就看着程序卡死不动。
/// </para>
/// </summary>
public sealed class SelfHealBook
{
    /// <summary>一小时内允许的立即自救次数（之后开始退避）。</summary>
    private const int ImmediateAttempts = 2;

    /// <summary>一小时内最多自救几次（到上限就停手）。</summary>
    public const int MaxAttemptsPerHour = 6;

    /// <summary>退避步长（分钟）：第 3 次等 10 分钟，第 4 次 20 分钟，第 5 次起 30 分钟。</summary>
    private const int BackoffStepMin = 10;

    /// <summary>退避上限（分钟）。</summary>
    private const int BackoffCapMin = 30;

    /// <summary>账本只留最近这么多条（一小时一裁，留 8 条足够）。</summary>
    private const int KeepTimes = 8;

    private static readonly TimeSpan Window = TimeSpan.FromHours(1);

    private readonly string? _path;

    private SelfHealBook(string? path) => _path = path;

    /// <summary>按配置目录打开账本（<paramref name="configDir"/> 为 null/空 ⇒ 内存账本，不落盘）。</summary>
    public static SelfHealBook Open(string? configDir)
        => new(string.IsNullOrEmpty(configDir) ? null : Path.Combine(configDir, "state", "selfheal.json"));

    /// <summary>"用户要不要它在跑"。读不到按 <paramref name="fallback"/>（启动路径传 true，看护传 false）。</summary>
    public bool ReadWanted(bool fallback) => Read()?.Wanted ?? fallback;

    /// <summary>记下"Intent"：true = 应该有一个常驻实例在跑；false = 用户/系统打算让它停。</summary>
    public void WriteWanted(bool wanted)
    {
        try
        {
            var node = Read() ?? new Record(true, [], null, default);
            Save(node with { Wanted = wanted });
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("[selfheal] 账本没写成（不影响运行）：" + e.Message);
        }
    }

    /// <summary>现在能不能自救（政策见类注释）。</summary>
    public HealDecision Ask(DateTimeOffset now)
    {
        var times = Recent(now);
        var n = times.Count;

        if (n >= MaxAttemptsPerHour) return new HealDecision(HealVerdict.Stop, TimeSpan.Zero, n);
        if (n < ImmediateAttempts) return new HealDecision(HealVerdict.Go, TimeSpan.Zero, n);

        // 第 3 次起按次数退避：10 / 20 / 30（封顶）分钟
        var gap = TimeSpan.FromMinutes(Math.Min(BackoffCapMin, BackoffStepMin * (n - ImmediateAttempts + 1)));
        var wait = times[^1] + gap - now;
        return wait <= TimeSpan.Zero
            ? new HealDecision(HealVerdict.Go, TimeSpan.Zero, n)
            : new HealDecision(HealVerdict.Wait, wait, n);
    }

    /// <summary>窗口内已经自救过几次（给"要不要告诉用户已经停手"用）。</summary>
    public int RecentCount(DateTimeOffset now) => Recent(now).Count;

    /// <summary>最近一次自救的时刻（null = 一小时内没救过）。</summary>
    public DateTimeOffset? LastAttempt(DateTimeOffset now)
    {
        var times = Recent(now);
        return times.Count == 0 ? null : times[^1];
    }

    /// <summary>记一次自救（调用方在真的动手之前调）。</summary>
    public void Note(DateTimeOffset now)
    {
        try
        {
            var node = Read() ?? new Record(true, [], null, default);
            var times = Recent(now);
            times.Add(now);
            if (times.Count > KeepTimes) times.RemoveRange(0, times.Count - KeepTimes);
            Save(node with { Wanted = true, Times = times });
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("[selfheal] 自救时刻没记上（下次可能重复自救）：" + e.Message);
        }
    }

    /// <summary>
    /// 这一类提示现在能不能写日志（同类 30 分钟内只写一行）。
    ///
    /// 为什么需要：看护任务每 2 分钟被拉起一次。处于"退避中 / 已停手"时它每轮都会得出
    /// 同一个结论，不节流就是一天几百行同样的字 —— 那会把真正有用的日志淹掉。
    /// </summary>
    public bool AllowLog(string kind, DateTimeOffset now, TimeSpan gap = default)
    {
        if (gap == default) gap = TimeSpan.FromMinutes(30);
        var rec = Read() ?? new Record(true, [], null, default);
        if (rec.LastLogKind == kind && now - rec.LastLogAt < gap) return false;
        try { Save(rec with { LastLogKind = kind, LastLogAt = now }); }
        catch { /* 节流记录写不上就允许写日志，宁可多一行 */ }
        return true;
    }

    /// <summary>窗口内的自救时刻（升序）。</summary>
    private List<DateTimeOffset> Recent(DateTimeOffset now)
    {
        var rec = Read();
        if (rec is null) return [];
        return rec.Times
                  .Where(t => now - t < Window && t <= now.AddMinutes(1))
                  .OrderBy(t => t)
                  .ToList();
    }

    private sealed record Record(bool Wanted, List<DateTimeOffset> Times,
                                 string? LastLogKind, DateTimeOffset LastLogAt);

    private Record? Read()
    {
        if (_path is null) return null;
        try
        {
            if (!File.Exists(_path)) return null;
            if (JsonNode.Parse(File.ReadAllText(_path)) is not JsonObject o) return null;

            var wanted = o["wanted"] is JsonValue wv && wv.TryGetValue<bool>(out var b) && b;
            var times = new List<DateTimeOffset>();
            if (o["times"] is JsonArray arr)
                foreach (var item in arr)
                {
                    if (item is JsonValue v && v.TryGetValue<string>(out var s)
                        && DateTimeOffset.TryParse(s, out var at))
                        times.Add(at);
                }

            var kind = o["log_kind"] is JsonValue kv && kv.TryGetValue<string>(out var k) ? k : null;
            var logAt = o["log_at"] is JsonValue lv && lv.TryGetValue<string>(out var ls)
                        && DateTimeOffset.TryParse(ls, out var lat) ? lat : default;

            return new Record(wanted, times, kind, logAt);
        }
        catch
        {
            return null;   // 读不到 / 坏了：按"没有记录"处理（宁可多救一次）
        }
    }

    private void Save(Record rec)
    {
        if (_path is null) return;
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var arr = new JsonArray();
        foreach (var t in rec.Times) arr.Add(t.ToString("O"));

        var o = new JsonObject
        {
            ["wanted"] = rec.Wanted,
            ["times"] = arr,
            ["log_kind"] = rec.LastLogKind,
            // default 表示没有记录（写 null 而不是 0001 年那种假时间）
            ["log_at"] = rec.LastLogAt == default ? null : rec.LastLogAt.ToString("O"),
        };
        File.WriteAllText(_path, o.ToJsonString());
    }
}
