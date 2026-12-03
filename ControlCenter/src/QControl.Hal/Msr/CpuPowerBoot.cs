using System.IO;
using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Hal.Msr;

/// <summary>
/// 把功耗墙与四路电压偏移**记下来并在开机 / 唤醒时重放**。
///
/// 为什么必须重放：MSR 是易失的 —— 重启、睡眠、休眠之后 PL1/PL2 与 FIVR 偏移都会回到
/// 固件默认。不重放的话，用户设的「狂暴 110W / 欠压 -150」过一夜就没了，而界面上还显示着
/// 他设的值（那正是本项目最忌讳的"界面在骗人"）。
///
/// 为什么不写注册表/计划任务：一个 JSON 就够（值小、写得少、人看得懂），
/// 路径在 `ProgramData\Q-Control\cpu-power.json`，与采集包放在一起，卸载时一起走。
///
/// 通道：<see cref="MsrAccess"/>（PawnIO）。**启动服务是允许的，创建服务绝对不行** ——
/// 自己造孤儿服务会让 ACPI 句柄变空指针（项目里有过 0x50 蓝屏的教训）。
///
/// <para>
/// 2026-12-02 起这份文件还是一份**两阶段提交日志**（见 <see cref="CpuPowerJournal"/>）：
/// 写 MSR 之前先记 pending，稳定 60 秒才提交；下次启动看到 pending = 上次那笔没确认
/// （蓝屏 / 断电 / 硬杀）⇒ 回退到上一份并**关掉 CPU 调校总开关**，避免"重启后又照旧写一遍"
/// 的连环崩溃。
/// </para>
/// </summary>
public static class CpuPowerBoot
{
    private static string StorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Q-Control", "cpu-power.json");

    private static readonly CpuPowerJournal Journal = new(StorePath);

    /// <summary>一份没确认的写入正在等待提交。</summary>
    public static bool Pending => Journal.Pending;

    /// <summary>还有几秒提交（0 = 没 pending 或已经到点）。</summary>
    public static double CommitInSeconds => Journal.RetryIn(NowUnix);

    /// <summary>上次回退掉的设定是什么（`/api/guard` 用；null = 从没回退过）。</summary>
    public static (CpuPowerValues Abandoned, CpuPowerValues Restored)? LastRollback { get; private set; }

    /// <summary>
    /// 文件里记着的"上次回退"（跨重启保留）：<c>{at, count}</c>；null = 从没回退过。
    /// 内存里那份 <see cref="LastRollback"/> 只覆盖本次进程，界面要能说出"几天前也回退过一次"
    /// 就得读这个。
    /// </summary>
    public static JsonObject? RollbackHistory => Journal.LastRollback;

    /// <summary>确保通道就绪：先看模块能不能装，不行就启动已存在的 PawnIO 服务再试。</summary>
    public static bool EnsureDriver() => MsrAccess.EnsureDriver();

    /// <summary>上次由 Q-Control 写入的功耗墙（null = 从没设过）。</summary>
    public static (int Pl1, int Pl2)? Load()
    {
        var v = Journal.Committed;
        return v.Pl1W is { } x && v.Pl2W is { } y ? (x, y) : null;
    }

    /// <summary>上次由 Q-Control 写入的六路电压偏移（某一路没写过就是 null）。</summary>
    public static (int? Core, int? Cache, int? Gt, int? GtUnslice, int? Sa, int? ECache) LoadVoltages()
    {
        var v = Journal.Committed;
        return (v.CoreMv, v.CacheMv, v.GtMv, v.GtUnsliceMv, v.SaMv, v.ECacheMv);
    }

    /// <summary>
    /// 记住这次写入的功耗墙。**与电压共用同一个文件**，所以走"读-改-写"合并，
    /// 不能整个覆盖 —— 覆盖会把上次记的电压抹掉，开机就只剩 PL 被重放。
    /// </summary>
    public static void Save(int pl1Watts, int pl2Watts)
        => Journal.SetValues(Journal.Committed with { Pl1W = pl1Watts, Pl2W = pl2Watts });

    /// <summary>记住这次写入的电压偏移（只覆盖传了值的那几路）。</summary>
    public static void SaveVoltages(int? core, int? cache, int? gt, int? gtUnslice, int? sa, int? eCache)
    {
        var v = Journal.Committed;
        Journal.SetValues(v with
        {
            CoreMv = core ?? v.CoreMv,
            CacheMv = cache ?? v.CacheMv,
            GtMv = gt ?? v.GtMv,
            GtUnsliceMv = gtUnslice ?? v.GtUnsliceMv,
            SaMv = sa ?? v.SaMv,
            ECacheMv = eCache ?? v.ECacheMv,
        });
    }

    // ================================================================ 两阶段提交

    /// <summary>
    /// 在**写 MSR 之前**调用：把当前已确认的值抄进 prev 并置 pending。
    /// 连续改多次只保留最初那份 prev（要回退的是"这串改动之前"的状态）。
    /// </summary>
    public static bool BeginChange() => Journal.BeginChange(NowUnix, DateTimeOffset.Now);

    /// <summary>稳定运行到点后提交（由采样线程每拍调，不 pending 时只是一个标志位判断）。</summary>
    public static void TryCommitIfStable()
    {
        if (!Journal.Pending) return;
        if (Journal.RetryIn(NowUnix) > 0) return;
        if (Journal.Commit())
            Console.WriteLine($"[cpu] 本次写入已确认（稳定运行 {Journal.StableSeconds:0} 秒），提交为下次开机的重放值");
    }

    /// <summary>用户正常退出 / 关总开关时主动提交：别把"关个程序"留成"疑似崩溃"。</summary>
    public static void CommitNow()
    {
        if (!Journal.Commit()) return;
        Console.WriteLine("[cpu] 退出前提交本次写入（不是崩溃，下次开机照常重放）");
    }

    /// <summary>写入**完全失败**时放弃这一笔：值退回 prev，不留 pending。</summary>
    public static void CancelChange() => Journal.Cancel();

    /// <summary>
    /// 开机检查（**只由进程启动路径调用**，别在睡眠唤醒里调）：
    /// 有未确认的写入就回退到 prev，返回"被放弃的值 / 恢复成的值"；null = 本来就没有 pending。
    /// </summary>
    public static (CpuPowerValues Abandoned, CpuPowerValues Restored)? RollbackUnconfirmed()
    {
        var abandoned = Journal.RollbackPending(DateTimeOffset.Now);
        if (abandoned is not { } bad) return null;

        var restored = Journal.Committed;
        LastRollback = (bad, restored);

        Console.Error.WriteLine("[cpu] 上次写入后没能确认（蓝屏 / 断电 / 强杀）："
                                + $"已放弃 {Describe(bad)}，记录回退到 {Describe(restored)}"
                                + "（总开关随之关闭，不往 MSR 写值）");
        return (bad, restored);
    }

    private static string Describe(CpuPowerValues v)
        => v.IsEmpty ? "固件默认（不重放任何值）" : v.ToJson().ToJsonString();

    private static double NowUnix => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>
    /// 重放：确保通道 → 写回上次的功耗墙与四路电压。**失败静默**
    /// （没装 PawnIO / 模块被更新 / MSR 被锁都属正常，界面自己会隐藏）。
    ///
    /// 调用点有两个：① 开机；② 采样线程发现墙钟出现长空档（睡眠/休眠唤醒，见
    /// <c>AppState.WatchWakeGap</c>）。只补 PL 不补电压的话，用户会看到"睡醒之后温度上去了
    /// 但界面还显示着上次设的 -150"。
    ///
    /// ⚠️ 重放**不**置 pending：重放的是已经确认过的值，不该被当成一次新的冒险写入。
    /// </summary>
    public static (bool DriverReady, bool Applied) ApplySaved()
    {
        var pl = Load();
        var volt = LoadVoltages();
        if (pl is null && volt is (null, null, null, null, null, null)) return (false, false);

        if (!EnsureDriver()) return (false, false);

        var applied = false;

        if (pl is { } v && PkgPowerLimitMsr.Write(v.Pl1, v.Pl2).Ok) applied = true;

        foreach (var (plane, mv) in new[]
                 {
                     (FivrPlane.Core, volt.Core),
                     (FivrPlane.Cache, volt.Cache),
                     (FivrPlane.Gt, volt.Gt),
                     (FivrPlane.GtUnslice, volt.GtUnslice),
                     (FivrPlane.Sa, volt.Sa),
                     (FivrPlane.ECache, volt.ECache),
                 })
        {
            if (mv is not { } m) continue;
            if (FivrOffset.Write(plane, m).Ok) applied = true;
        }

        return (true, applied);
    }
}
