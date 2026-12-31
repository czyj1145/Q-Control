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
    int? CoreMv, int? CacheMv, int? GtMv, int? GtUnsliceMv, int? SaMv, int? ECacheMv,
    int? SplW = null, int? SpptW = null, int? FpptW = null)
{
    public static readonly CpuPowerValues Empty = default;

    /// <summary>
    /// 已确认提交的记录里有没有**我们写进硬件的负偏移**（六路任一路 &lt; 0）。
    /// 切套清残留用它快速判断要不要进写入通道核对：没有负值就不可能有残留可清。
    /// </summary>
    public bool HasNegativeVoltages => CoreMv is < 0 || CacheMv is < 0 || GtMv is < 0
                                       || GtUnsliceMv is < 0 || SaMv is < 0 || ECacheMv is < 0;

    /// <summary>一项都没设过（回滚到"空" = 交回固件默认）。</summary>
    public bool IsEmpty => Pl1W is null && Pl2W is null && CoreMv is null && CacheMv is null
                           && GtMv is null && GtUnsliceMv is null && SaMv is null && ECacheMv is null
                           && SplW is null && SpptW is null && FpptW is null;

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
        if (SplW is { } i) o["spl_w"] = i;
        if (SpptW is { } j) o["sppt_w"] = j;
        if (FpptW is { } k) o["fppt_w"] = k;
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
            I(n, "sa_mv"), I(n, "e_cache_mv"),
            I(n, "spl_w"), I(n, "sppt_w"), I(n, "fppt_w"));
    }

    /// <summary>把这份快照覆盖到扁平对象上（先清掉旧键，避免"回滚了但留着新值"）。</summary>
    public void WriteTo(JsonObject target)
    {
        foreach (var k in Keys) target.Remove(k);
        foreach (var (k, v) in ToJson()) target[k] = v?.DeepClone();
    }

    private static readonly string[] Keys =
        ["pl1_w", "pl2_w", "core_mv", "cache_mv", "gt_mv", "gt_unslice_mv", "sa_mv", "e_cache_mv",
         "spl_w", "sppt_w", "fppt_w"];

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

/// <summary>启动时对"未确认写入"的处置结果。</summary>
public enum PendingOutcome
{
    /// <summary>文件里本来就没有 pending。</summary>
    None,

    /// <summary>回退到 prev（同一次开机内被杀 / 有蓝屏证据）。</summary>
    RolledBack,

    /// <summary>跨重启且没有崩溃证据：视为正常关机，保留这笔设定。</summary>
    Kept,
}

/// <summary>一次处置的结果：放弃了什么、最终留下来的是什么。</summary>
public readonly record struct PendingSettlement(
    PendingOutcome Outcome, CpuPowerValues Abandoned, CpuPowerValues Restored);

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
/// <item>下次启动如果看到 <c>pending</c> 还在 ⇒ 上次那笔**没能确认**：同一次开机内（进程被杀 /
///   崩溃）**回退到 prev** 并清掉 pending，把这条写进日志与告警；跨过一次重启且系统事件日志里
///   没有蓝屏证据 ⇒ 视为正常关机，**提交这笔设定**（见 <see cref="Settle"/>）。</item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ `prev` 只在**没有 pending 时**才写：连续改三次（拖滑块）不该把"上一次"也变成中间值 ——
/// 要回退的是"这串改动之前的稳定状态"。
/// </para>
/// <para>
/// ⚠️ 正常退出（`/api/app/quit`）会主动提交，所以"关个程序"不会被误判成崩溃。
/// 只有硬杀 / 断电 / 蓝屏才会留下 pending —— 其中"关机 / 重启"这一类**不算崩溃**：
/// 系统关机时进程被直接终止，`Dispose` 里的提交根本跑不到，一律按崩溃处理会变成
/// "改完设置一分钟内重启就把 CPU 调校关掉"（2026-12-06 用户反馈）。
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

    /// <summary>
    /// 本次开机**固件（BIOS / 开机时别的工具）写进 0x150 的六路偏移**（null = 还没采到）。
    ///
    /// 与 `committed` 那套值互不相干：那份是"我们写下去、下次开机要重放的"，这份是
    /// "开机时硬件本来就是多少"。用途只有界面说明 —— 配置里的「不偏移」= 不写这一路，
    /// 硬件仍按这份值跑（见 <see cref="CpuVoltageLimit.ResolveWrite"/>）。
    /// </summary>
    public CpuFirmwareOffsets? FirmwareOffsets
    {
        get
        {
            lock (_lock)
            {
                if (Read()?["firmware_offsets"] is not JsonObject o) return null;
                var v = new CpuFirmwareOffsets(
                    I(o, "core"), I(o, "cache"), I(o, "gt"),
                    I(o, "gt_unslice"), I(o, "sa"), I(o, "e_cache"));
                return v.IsEmpty ? null : v;
            }
        }
    }

    /// <summary>采这份基线时的系统 uptime（秒）。用来判"这次开机我们是不是已经采过了"。</summary>
    public long? FirmwareOffsetsUptimeSec
    {
        get
        {
            lock (_lock)
            {
                return Read()?["firmware_offsets_uptime_sec"] is JsonValue v
                       && v.TryGetValue<long>(out var sec) ? sec : null;
            }
        }
    }

    /// <summary>记下这份基线（**只覆盖有值的那几路**，读不到的那一路保持原样）。</summary>
    public void SetFirmwareOffsets(CpuFirmwareOffsets v, long uptimeSec, DateTimeOffset wall)
    {
        lock (_lock)
        {
            var n = Read() ?? new JsonObject();
            if (n["firmware_offsets"] is not JsonObject o)
            {
                o = new JsonObject();
                n["firmware_offsets"] = o;
            }
            if (v.Core is { } c1) o["core"] = c1;
            if (v.Cache is { } c2) o["cache"] = c2;
            if (v.Gt is { } c3) o["gt"] = c3;
            if (v.GtUnslice is { } c4) o["gt_unslice"] = c4;
            if (v.Sa is { } c5) o["sa"] = c5;
            if (v.ECache is { } c6) o["e_cache"] = c6;
            o["at"] = wall.ToString("yyyy-MM-dd HH:mm:ss");
            n["firmware_offsets_uptime_sec"] = uptimeSec;
            Write(n);
        }
    }

    private static int? I(JsonObject o, string key)
        => o[key] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    /// <summary>现在有没有一笔没确认的写入。</summary>
    public bool Pending
    {
        get { lock (_lock) return Read()?["pending"] is JsonValue v && v.TryGetValue<bool>(out var b) && b; }
    }

    /// <summary>这笔 pending 是在哪一次开机写下的（`墙钟 − TickCount64`；null = 老版本没记）。</summary>
    public long? PendingBootSkew
    {
        get
        {
            lock (_lock)
            {
                var n = Read();
                return n?["boot_skew_ms"] is JsonValue v && v.TryGetValue<long>(out var ms) ? ms : null;
            }
        }
    }

    /// <summary>现在这笔 pending 距离提交还差几秒（没 pending = 0）。</summary>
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
    public bool BeginChange(double nowUnix, DateTimeOffset wall, long bootSkewMs = 0)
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
                // 这次 pending 属于哪一次开机：`墙钟 − GetTickCount64`（含睡眠的 tick）。
                // 同一个 boot 内它是常数，重启后一定变 —— 启动时靠它区分
                // "同一次开机内进程被杀"（必须回退）和"正常关机/重启"（不该回退）。
                n["boot_skew_ms"] = bootSkewMs;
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

    /// <summary>
    /// 记下 AMD 的 SPL / sPPT / fPPT（null = 清掉该项）。与 <see cref="SetValues"/> 一样
    /// 只覆盖这三项，pending / prev 原样保留（稳定 60 秒后才由 <see cref="Commit"/> 清掉）。
    /// </summary>
    public void SetAmd(int? splW, int? spptW, int? fpptW)
    {
        lock (_lock)
        {
            var n = Read() ?? new JsonObject();
            void Put(string key, int? value)
            {
                if (value is { } x) n[key] = x;
                else n.Remove(key);
            }
            Put("spl_w", splW);
            Put("sppt_w", spptW);
            Put("fppt_w", fpptW);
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
            n.Remove("boot_skew_ms");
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
            n.Remove("boot_skew_ms");
            n.Remove("prev");
            Write(n);
        }
    }

    /// <summary>
    /// 开机检查：有一笔没确认的写入就回退到 `prev`（没有 prev = 清空，交回固件默认）。
    /// 返回被回退掉的那份"没确认的新值"（null = 本来就没有 pending，什么都没做）。
    ///
    /// <para>这是**无条件回退**的旧入口，只给单测与"确定崩过"的调用方用；
    /// 真机启动路径请用 <see cref="Settle"/>，它会区分"同一次开机内被杀"和"正常重启"。</para>
    /// </summary>
    public CpuPowerValues? RollbackPending(DateTimeOffset wall)
    {
        var r = Settle(sameBoot: true, crashEvidence: true, wall);
        return r.Outcome == PendingOutcome.RolledBack ? r.Abandoned : null;
    }

    /// <summary>
    /// 启动时处置一笔未确认的写入 —— **区分"崩溃"与"正常关机"**。
    ///
    /// <para>
    /// 为什么不能一律回退（2026-12-06 用户反馈"重启后 CPU 配置会被自动关掉"）：
    /// 改完设置后 60 秒内重启，`pending` 还没提交；而关机时进程被系统直接终止，
    /// `Dispose` 里的 <c>CommitNow</c> 根本没机会跑（界面刻意不创建 Application，
    /// 托盘态也没有消息泵接 WM_QUERYENDSESSION）。于是每次"改完就重启"都会被下次启动
    /// 当成崩溃 —— 回退并关掉 CPU 调校总开关。
    /// </para>
    ///
    /// <para>
    /// 判据：<paramref name="sameBoot"/> 为 false（`boot_skew_ms` 变了 = 中间重启/关机过）
    /// 且 <paramref name="crashEvidence"/> 为 false（系统事件日志里没有蓝屏）⇒ 按正常关机处理：
    /// **提交这笔设定**，开机照常重放。MSR 是易失的，重启后硬件本来就是固件值，
    /// 真正的连环崩风险由 `BugcheckProbe` 的硬证据兜（见 AppState.BugcheckGuard）。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 同一次开机内（进程被 taskkill / 崩溃，MSR 还带着可疑值）仍然无条件回退 ——
    /// 那是两阶段提交要防的原始场景，不能放宽。
    /// </para>
    /// </summary>
    public PendingSettlement Settle(bool sameBoot, bool crashEvidence, DateTimeOffset wall)
    {
        lock (_lock)
        {
            var n = Read();
            if (n is null || n["pending"] is not JsonValue pv || !pv.TryGetValue<bool>(out var p) || !p)
                return new PendingSettlement(PendingOutcome.None, CpuPowerValues.Empty, CpuPowerValues.Empty);

            var abandoned = CpuPowerValues.From(n);

            if (!sameBoot && !crashEvidence)
            {
                n.Remove("pending");
                n.Remove("pending_at");
                n.Remove("pending_ts");
                n.Remove("prev");
                n.Remove("boot_skew_ms");
                n["kept_at"] = wall.ToString("yyyy-MM-dd HH:mm:ss");
                Write(n);
                return new PendingSettlement(PendingOutcome.Kept, abandoned, abandoned);
            }

            var prev = CpuPowerValues.From(n["prev"] as JsonObject);

            prev.WriteTo(n);
            n.Remove("pending");
            n.Remove("pending_at");
            n.Remove("pending_ts");
            n.Remove("prev");
            n.Remove("boot_skew_ms");
            n["rolled_back_at"] = wall.ToString("yyyy-MM-dd HH:mm:ss");
            n["rollback_count"] = (n["rollback_count"] is JsonValue rc && rc.TryGetValue<int>(out var c) ? c : 0) + 1;
            Write(n);
            return new PendingSettlement(PendingOutcome.RolledBack, abandoned, prev);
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
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            // 名字带 GUID：自检 / 截图实例与主实例可能同时写这份日志，固定 .tmp 会被互相写花。
            File.WriteAllText(tmp, n.ToJsonString());
            File.Move(tmp, _path, overwrite: true);
            return true;
        }
        catch
        {
            // 落盘失败时收掉半成品，避免盘满 / 权限异常反复堆积 .tmp（与 SelfHealBook.Save 同一条规矩）
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }
}
