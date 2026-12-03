using System.Text.Json.Nodes;

namespace QControl.Core.Power;

/// <summary>
/// 一份 CPU 功耗 / 电压设定（null = 这一项没设过）。
///
/// <para>
/// 之所以要有这个类型：`cpu-power.json` 是**扁平**的（`pl1_w` / `core_mv` …），
/// 而"回滚"需要把整份快照作为一个单位搬来搬去 —— 逐键判断会漏项
/// （比如只在 `prev` 里留了 PL、把电压留在新值上，回滚就变成半截状态）。
/// </para>
/// </summary>
public readonly record struct CpuPowerValues(
    int? Pl1W, int? Pl2W,
    int? CoreMv, int? CacheMv, int? GtMv, int? GtUnsliceMv, int? SaMv, int? ECacheMv)
{
    public static readonly CpuPowerValues Empty = default;

    /// <summary>一项都没设过（回滚到"空" = 交回固件默认）。</summary>
    public bool IsEmpty => Pl1W is null && Pl2W is null && CoreMv is null && CacheMv is null
                           && GtMv is null && GtUnsliceMv is null && SaMv is null && ECacheMv is null;

    /// <summary>六路电压是不是都没设（只动墙时用）。</summary>
    public bool NoVoltage => CoreMv is null && CacheMv is null && GtMv is null
                             && GtUnsliceMv is null && SaMv is null && ECacheMv is null;

    public JsonObject ToJson()
    {
        var o = new JsonObject();
        if (Pl1W is { } a) o["pl1_w"] = a;
        if (Pl2W is { } b) o["pl2_w"] = b;
        if (CoreMv is { } c) o["core_mv"] = c;
        if (CacheMv is { } d) o["cache_mv"] = d;
        if (GtMv is { } e) o["gt_mv"] = e;
        if (GtUnsliceMv is { } f) o["gt_unslice_mv"] = f;
        if (SaMv is { } g) o["sa_mv"] = g;
        if (ECacheMv is { } h) o["e_cache_mv"] = h;
        return o;
    }

    /// <summary>从扁平对象读一份（键不存在 / 类型不对一律当 null，不让一处手改毁掉整份回滚）。</summary>
    public static CpuPowerValues From(JsonObject? n)
    {
        if (n is null) return Empty;
        return new CpuPowerValues(
            I(n, "pl1_w"), I(n, "pl2_w"),
            I(n, "core_mv"), I(n, "cache_mv"),
            I(n, "gt_mv"), I(n, "gt_unslice_mv"),
            I(n, "sa_mv"), I(n, "e_cache_mv"));
    }

    /// <summary>把这份快照覆盖到扁平对象上（先清掉旧键，避免"回滚了但留着新值"）。</summary>
    public void WriteTo(JsonObject target)
    {
        foreach (var k in Keys) target.Remove(k);
        foreach (var (k, v) in ToJson()) target[k] = v?.DeepClone();
    }

    private static readonly string[] Keys =
        ["pl1_w", "pl2_w", "core_mv", "cache_mv", "gt_mv", "gt_unslice_mv", "sa_mv", "e_cache_mv"];

    private static int? I(JsonObject o, string key)
    {
        try
        {
            return o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// CPU 功耗设定的**两阶段提交日志**（`%ProgramData%\Q-Control\cpu-power.json`）。
///
/// <para>
/// 为什么需要它（现场形态）：欠压压过头会**直接蓝屏**，而 MSR 是不可回滚的易失状态 ——
/// 现在的代码只做"开机 / 唤醒重放"，于是最坏的循环是：用户把电压压到 -150 → 蓝屏 →
/// 重启后照着配置再写一遍 → 又蓝屏。用户没有任何窗口去改回来（开机几秒就崩）。
/// </para>
///
/// <para>
/// 做法（对应"两阶段提交"）：
/// <list type="number">
/// <item>写 MSR **之前**先落一份日志：把当前已确认的值抄进 <c>prev</c>，置 <c>pending</c>；</item>
/// <item>写 MSR；</item>
/// <item>稳定运行 <see cref="StableSeconds"/> 秒后 <b>提交</b>（清掉 pending 与 prev）；</item>
/// <item>下次启动如果看到 <c>pending</c> 还在 ⇒ 上次那笔**没能确认**（蓝屏 / 断电 / 硬杀），
///   **回退到 prev** 并清掉 pending，把这条写进日志与告警。</item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ `prev` 只在**没有 pending 时**才写：连续改三次（拖滑块）不该把"上一次"也变成中间值 ——
/// 要回退的是"这串改动之前的稳定状态"。
/// </para>
/// <para>
/// ⚠️ 正常退出（`/api/app/quit`）会主动提交，所以"关个程序"不会被误判成崩溃。
/// 只有硬杀 / 断电 / 蓝屏才会留下 pending —— 那种情况本来就该保守。
/// </para>
/// </summary>
public sealed class CpuPowerJournal
{
    /// <summary>写完之后稳定多久算"确认"（秒）。比一次蓝屏的时间长，比"用户忘了"短。</summary>
    public double StableSeconds { get; set; } = 60;

    private readonly object _lock = new();
    private readonly string _path;

    public CpuPowerJournal(string path) => _path = path;

    public string Path => _path;

    /// <summary>当前"已提交"的设定（也就是开机/唤醒要重放的那份）。</summary>
    public CpuPowerValues Committed
    {
        get { lock (_lock) return CpuPowerValues.From(Read()); }
    }

    /// <summary>现在有没有一笔没确认的写入。</summary>
    public bool Pending
    {
        get { lock (_lock) return Read()?["pending"] is JsonValue v && v.TryGetValue<bool>(out var b) && b; }
    }

    /// <summary>距离提交还差几秒（没 pending = 0）。</summary>
    public double RetryIn(double nowUnix)
    {
        lock (_lock)
        {
            var n = Read();
            if (n?["pending"] is not JsonValue pv || !pv.TryGetValue<bool>(out var p) || !p) return 0;
            if (n["pending_ts"] is not JsonValue tv || !tv.TryGetValue<double>(out var ts)) return 0;
            return Math.Max(0, Math.Round(ts + StableSeconds - nowUnix, 1));
        }
    }

    /// <summary>
    /// 开始一次改动：把当前值抄进 `prev` 并置 pending。**已经 pending 时不动 prev**。
    /// 返回落盘后的 pending 标记（false = 写不进磁盘，这时调用方仍可继续写硬件，
    /// 只是失去了回滚能力 —— 不该因为日志写不了就拒绝用户的操作）。
    /// </summary>
    public bool BeginChange(double nowUnix, DateTimeOffset wall)
    {
        lock (_lock)
        {
            var n = Read() ?? new JsonObject();
            var already = n["pending"] is JsonValue pv && pv.TryGetValue<bool>(out var p) && p;

            if (!already)
            {
                n["prev"] = CpuPowerValues.From(n).ToJson();
                n["pending"] = true;
                n["pending_at"] = wall.ToString("yyyy-MM-dd HH:mm:ss");
                n["pending_ts"] = nowUnix;
            }

            if (!Write(n)) return false;

            // 上面那句 `pending` 可能写不进去（盘满 / 只读），这里以落盘结果为准
            return Read()?["pending"] is JsonValue chk && chk.TryGetValue<bool>(out var ok) && ok;
        }
    }

    /// <summary>把这一版设定记成新的"已提交"值（pending / prev 原样保留）。</summary>
    public void SetValues(CpuPowerValues v)
    {
        lock (_lock)
        {
            var n = Read() ?? new JsonObject();
            v.WriteTo(n);
            n["saved_at"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss");
            Write(n);
        }
    }

    /// <summary>提交：清 pending 与 prev。返回是否真的清掉了。</summary>
    public bool Commit()
    {
        lock (_lock)
        {
            var n = Read();
            if (n is null) return false;
            var was = n["pending"] is JsonValue pv && pv.TryGetValue<bool>(out var p) && p;
            n.Remove("pending");
            n.Remove("pending_at");
            n.Remove("pending_ts");
            n.Remove("prev");
            Write(n);
            return was;
        }
    }

    /// <summary>
    /// 放弃这一次改动（写入**完全失败**时用）：把值退回 prev，清 pending。
    /// 注意这只是把"下次要重放的值"退回去，不负责把硬件改回来。
    /// </summary>
    public void Cancel()
    {
        lock (_lock)
        {
            var n = Read();
            if (n is null) return;
            var prev = CpuPowerValues.From(n["prev"] as JsonObject);
            prev.WriteTo(n);
            n.Remove("pending");
            n.Remove("pending_at");
            n.Remove("pending_ts");
            n.Remove("prev");
            Write(n);
        }
    }

    /// <summary>
    /// 开机检查：有一笔没确认的写入就回退到 `prev`（没有 prev = 清空，交回固件默认）。
    /// 返回被回退掉的那份"没确认的新值"（null = 本来就没有 pending，什么都没做）。
    /// </summary>
    public CpuPowerValues? RollbackPending(DateTimeOffset wall)
    {
        lock (_lock)
        {
            var n = Read();
            if (n is null) return null;
            if (n["pending"] is not JsonValue pv || !pv.TryGetValue<bool>(out var p) || !p) return null;

            var abandoned = CpuPowerValues.From(n);
            var prev = CpuPowerValues.From(n["prev"] as JsonObject);

            prev.WriteTo(n);
            n.Remove("pending");
            n.Remove("pending_at");
            n.Remove("pending_ts");
            n.Remove("prev");
            n["rolled_back_at"] = wall.ToString("yyyy-MM-dd HH:mm:ss");
            n["rollback_count"] = (n["rollback_count"] is JsonValue rc && rc.TryGetValue<int>(out var c) ? c : 0) + 1;
            Write(n);
            return abandoned;
        }
    }

    /// <summary>落盘时留下的诊断（`/api/guard` 用）：上次回退掉了什么。</summary>
    public JsonObject? LastRollback
    {
        get
        {
            lock (_lock)
            {
                var n = Read();
                if (n?["rolled_back_at"] is not JsonValue at || !at.TryGetValue<string>(out var s)) return null;
                return new JsonObject
                {
                    ["at"] = s,
                    ["count"] = n["rollback_count"] is JsonValue rc && rc.TryGetValue<int>(out var c) ? c : 1,
                };
            }
        }
    }

    private JsonObject? Read()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            return JsonNode.Parse(File.ReadAllText(_path)) as JsonObject;
        }
        catch
        {
            return null;    // 手改坏了 / 权限问题：当作没设过，绝不让开机重放整个失败
        }
    }

    /// <summary>原子写：先写唯一 tmp 再 Move(overwrite) —— 断电时不会留下半截 JSON。</summary>
    private bool Write(JsonObject n)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // 名字带 GUID：自检 / 截图实例与主实例可能同时写这份日志，固定 .tmp 会被互相写花。
            var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, n.ToJsonString());
            File.Move(tmp, _path, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
