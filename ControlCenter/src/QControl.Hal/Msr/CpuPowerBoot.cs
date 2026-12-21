using System.IO;
using System.Text.Json.Nodes;
using QControl.Core.Power;
using QControl.Core.Localization;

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

    /// <summary>
    /// 上次由 Q-Control 写入的功耗墙（null = 从没设过）。
    ///
    /// ⚠️ **重放前过一遍边界**（与配置解析同一口径 <see cref="CpuPowerLimit.ParsePl1"/>，只防硬顶）：
    ///    这份 JSON 落在 ProgramData 里，手改或半截写入不能让 0x610 拿到一个 15 位装不下的数 ——
    ///    位域那边只掩码不报错，超范围会被截成另一个完全不同的墙。
    /// </summary>
    public static (int Pl1, int Pl2)? Load()
    {
        var v = Journal.Committed;
        return v.Pl1W is { } x && v.Pl2W is { } y
            ? (CpuPowerLimit.ParsePl1(x), CpuPowerLimit.ParsePl2(y))
            : null;
    }

    /// <summary>
    /// 上次由 Q-Control 写入的六路电压偏移（某一路没写过就是 null）。
    /// 越界一律钳回 <see cref="CpuVoltageLimit"/> 的允许区间：**加压（正值）重放路径上也不给**。
    /// </summary>
    public static (int? Core, int? Cache, int? Gt, int? GtUnslice, int? Sa, int? ECache) LoadVoltages()
    {
        var v = Journal.Committed;
        return (Mv(v.CoreMv), Mv(v.CacheMv), Mv(v.GtMv),
                Mv(v.GtUnsliceMv), Mv(v.SaMv), Mv(v.ECacheMv));
    }

    /// <summary>
    /// 旧日志里已确认的那份值（原样，不做钳制）。只给「三套配置都没存过」的兜底迁移用：
    /// 有配置时一律按所选配置生成计划，旧日志里那笔欠压不许再被重放回来。
    /// </summary>
    public static CpuPowerValues CommittedValues => Journal.Committed;

    /// <summary>
    /// 把当前所选配置同步回旧日志，保证老的重放路径也不会把已经改成「不偏移」的域写回来。
    /// 「不偏移」记 0（重放时 ResolveWrite 会跳过），配置里没有的项保持原记录；
    /// 墙只成对记，单侧配置不猜另一侧。pending / prev 原样保留，不影响两阶段提交。
    /// </summary>
    public static void RecordReplay(CpuTuningPlan plan)
    {
        if (!plan.HasWrites && plan.ZeroPlanes.Count == 0) return;

        var v = Journal.Committed;
        if (plan.Pl1W is { } pl1 && plan.Pl2W is { } pl2)
            v = v with { Pl1W = pl1, Pl2W = pl2 };

        Journal.SetValues(v with
        {
            CoreMv = plan.RecordMv(CpuVoltagePlane.Core) ?? v.CoreMv,
            CacheMv = plan.RecordMv(CpuVoltagePlane.Cache) ?? v.CacheMv,
            GtMv = plan.RecordMv(CpuVoltagePlane.Gt) ?? v.GtMv,
            GtUnsliceMv = plan.RecordMv(CpuVoltagePlane.GtUnslice) ?? v.GtUnsliceMv,
            SaMv = plan.RecordMv(CpuVoltagePlane.Sa) ?? v.SaMv,
            ECacheMv = plan.RecordMv(CpuVoltagePlane.ECache) ?? v.ECacheMv,
        });
    }

    private static int? Mv(int? milliVolts)
        => milliVolts is { } m ? CpuVoltageLimit.Clamp(m) : null;

    /// <summary>
    /// 本次开机**固件（BIOS / 开机时别的工具）写进 0x150 的六路偏移**（null = 还没采到）。
    ///
    /// 现在**只用于界面说明**（"BIOS 里已经是多少，我们的「不偏移」不会去动它"）：
    /// 写入侧对 0 的做法是什么都不写（见 `CpuVoltageLimit.ResolveWrite`），不再回写这份值。
    /// </summary>
    public static CpuFirmwareOffsets? FirmwareOffsets => Journal.FirmwareOffsets;

    /// <summary>
    /// 采一次「固件基线」：**本次开机第一次启动**、ThrottleStop 没在跑、六路都读得到才采。
    ///
    /// <para>
    /// 时机必须在 `ApplySaved`（开机重放）**之前**：重放会把我们自己的值写进 0x150，
    /// 之后读到的就不是固件值了 —— 那等于把"我们的设定"当成基线，基线也就没有意义。
    /// </para>
    /// <para>
    /// 判"第一次启动"用 uptime 回退（同 <see cref="BootSession"/>）：同一开机里第二次启动
    /// uptime 一定更大 ⇒ 不采（寄存器里可能已经是重放进去的值）。TS 在跑时不采 ——
    /// 那是它的 profile，不是固件值，抄下来就成了"我们的基线是 -125"。
    /// </para>
    /// </summary>
    public static bool CaptureFirmwareOffsets()
    {
        var upSec = Environment.TickCount64 / 1000;
        var lastUptime = Journal.FirmwareOffsetsUptimeSec;
        if (!BootSession.IsFresh(upSec, lastUptime))
        {
            Console.WriteLine(lastUptime is null
                ? Loc.T($"[cpu] 固件基线跳过：本次开机已经运行 {upSec / 60} 分钟，此刻 0x150 里的值")
                  + Loc.T("可能已经是别人（或我们自己上一版）写进去的，不能当固件值 —— 下次开机第一次启动再采")
                : Loc.T("[cpu] 固件基线跳过：本次开机已经采过（这次读到的可能就是我们重放进去的值）"));
            return false;
        }

        if (ThrottleStopGuard.IsRunning())
        {
            Console.WriteLine(Loc.T("[cpu] 固件基线跳过：ThrottleStop 正在运行，此刻 0x150 里是它的设定"));
            return false;
        }

        if (XtuGuard.IsRunning())
        {
            Console.WriteLine(Loc.T("[cpu] 固件基线跳过：Intel XTU 正在运行，此刻 0x150 里是它的设定"));
            return false;
        }

        if (!EnsureDriver())
        {
            Console.WriteLine(Loc.T("[cpu] 固件基线跳过：MSR 通道不可用"));
            return false;
        }

        if (FivrOffset.ReadAll() is not { Complete: true } v)
        {
            Console.WriteLine(Loc.T("[cpu] 固件基线跳过：六路没全读到（缺的那几路之后一律按「不动」处理）"));
            return false;
        }

        var fw = new CpuFirmwareOffsets(v.Core, v.Cache, v.Gt, v.GtUnslice, v.Sa, v.ECache);
        Journal.SetFirmwareOffsets(fw, upSec, DateTimeOffset.Now);
        Console.WriteLine(Loc.T("[cpu] 记下本次开机的固件电压基线：")
                          + $"Core {MvText(fw.Core)} / P Cache {MvText(fw.Cache)} / E Cache {MvText(fw.ECache)}"
                          + $" / GT {MvText(fw.Gt)} / GT Unslice {MvText(fw.GtUnslice)} / SA {MvText(fw.Sa)}"
                          + Loc.T("（只用于界面说明：本程序的「不偏移」= 不写电压，不覆盖这些值）"));
        return true;

        static string MvText(int? mv) => mv is { } m
            ? CpuVoltageLimit.Label(m)
            : "未知";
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

    /// <summary>记住这次写入的 AMD 功耗配置（null = 清掉这三项，交回固件默认）。</summary>
    public static void SaveAmd(int? spl, int? sppt, int? fppt) => Journal.SetAmd(spl, sppt, fppt);

    // ================================================================ 两阶段提交

    /// <summary>
    /// 在**写 MSR 之前**调用：把当前已确认的值抄进 prev 并置 pending。
    /// 连续改多次只保留最初那份 prev（要回退的是"这串改动之前"的状态）。
    /// </summary>
    public static bool BeginChange() => Journal.BeginChange(NowUnix, DateTimeOffset.Now, BootSkewMs);

    /// <summary>
    /// 本次开机的标识：`墙钟 − GetTickCount64`（含睡眠的 tick）。
    ///
    /// 同一个 boot 内它是常数（睡眠时 tick 与墙钟一起走），重启后一定变 ——
    /// 启动时靠它区分"同一次开机内进程被杀"（要回退）和"正常关机 / 重启"（不该回退）。
    /// 刻意不用 `AwakeMs`：那个不含睡眠，睡一觉就会被误判成换过一次开机。
    /// </summary>
    public static long BootSkewMs => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - Environment.TickCount64;

    /// <summary>稳定运行到点后提交（由采样线程每拍调，不 pending 时只是一个标志位判断）。</summary>
    public static void TryCommitIfStable()
    {
        if (!Journal.Pending) return;
        if (Journal.RetryIn(NowUnix) > 0) return;
        if (Journal.Commit())
            Console.WriteLine(Loc.T($"[cpu] 本次写入已确认（稳定运行 {Journal.StableSeconds:0} 秒），提交为下次开机的重放值"));
    }

    /// <summary>用户正常退出 / 关总开关时主动提交：别把"关个程序"留成"疑似崩溃"。</summary>
    public static void CommitNow(string? log = null)
    {
        if (!Journal.Commit()) return;
        Console.WriteLine(log ?? Loc.T("[cpu] 退出前提交本次写入（不是崩溃，下次开机照常重放）"));
    }

    /// <summary>
    /// 开机检查（**只由进程启动路径调用**，别在睡眠唤醒里调）：
    /// 有一笔未确认的写入时按"这次算不算崩溃"处置，返回"被放弃的值 / 恢复成的值"；
    /// null = 没有 pending，或者这笔是正常关机留下的（已提交、什么都不关）。
    ///
    /// <para>
    /// <paramref name="crashEvidence"/> = 系统事件日志里这次启动前有蓝屏证据
    /// （Kernel-Power 41 且 BugcheckCode≠0 / WER 1001，见 AppState.BugcheckGuard）。
    /// </para>
    /// <para>
    /// 判定顺序（2026-12-06 用户反馈"重启后 CPU 配置会被自动关掉"）：
    /// ① 同一次开机内（`boot_skew_ms` 没变）= 进程被杀 / 崩溃，MSR 还带着可疑值 ⇒ 无条件回退；
    /// ② 跨过重启但**有**蓝屏证据 ⇒ 回退（连环崩要防）；
    /// ③ 跨过重启且**没有**蓝屏证据 ⇒ 正常关机，提交这笔设定，开机照常重放。
    /// </para>
    /// </summary>
    public static (CpuPowerValues Abandoned, CpuPowerValues Restored)? RollbackUnconfirmed(bool crashEvidence)
    {
        if (!Journal.Pending) return null;

        var pendingBoot = Journal.PendingBootSkew;
        // 老版本文件没有 boot_skew_ms：按"同一次开机"保守处理（宁可回退，也别把可疑值重放一遍）
        var sameBoot = pendingBoot is not { } b || Math.Abs(b - BootSkewMs) < 5_000;

        var r = Journal.Settle(sameBoot, crashEvidence, DateTimeOffset.Now);
        switch (r.Outcome)
        {
            case PendingOutcome.None:
                return null;

            case PendingOutcome.Kept:
                Console.WriteLine(Loc.T("[cpu] 上次关机前改的设定还没到确认时间（不是崩溃，是正常关机）：")
                                  + Loc.T($"照常保留 {Describe(r.Abandoned)}，开机继续重放"));
                return null;

            default:
                LastRollback = (r.Abandoned, r.Restored);
                Console.Error.WriteLine(Loc.T("[cpu] 上次写入后没能确认（同一次开机内被强杀，或系统记录了蓝屏）：")
                                        + Loc.T($"已放弃 {Describe(r.Abandoned)}，记录回退到 {Describe(r.Restored)}")
                                        + Loc.T("（总开关随之关闭，不往 MSR 写值）"));
                return (r.Abandoned, r.Restored);
        }
    }

    private static string Describe(CpuPowerValues v)
        => v.IsEmpty ? "固件默认（不重放任何值）" : v.ToJson().ToJsonString();

    private static double NowUnix => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>
    /// 重放：确保通道 → 写回上次的功耗墙与四路电压。**失败静默**
    /// （没装 PawnIO / 模块被更新 / MSR 被锁都属正常，界面自己会隐藏）。
    ///
    /// 开机 / 唤醒现在走 <see cref="CpuTuningSequence.Apply"/>：按当前所选配置生成计划，
    /// 旧日志只在没有存档配置时兜底（见 <see cref="CpuTuningPlan.FromLegacy"/>）。
    /// 这个方法保留给老调用方与手工诊断，语义不变：直接重放日志里已确认的值。
    ///
    /// ⚠️ 重放**不**置 pending：重放的是已经确认过的值，不该被当成一次新的冒险写入。
    /// </summary>
    public static (bool DriverReady, bool Applied) ApplySaved()
    {
        var pl = Load();
        var volt = LoadVoltages();
        if (pl is null && volt is (null, null, null, null, null, null)) return (false, false);

        // ⚠️ ThrottleStop 在跑就让路（与 SetCpuLimit 同一条规矩）：它守着同一批 MSR 按自己的
        //    profile 回写，我们这一笔要么几秒后被改回、要么在它下次回写之前把它的偏移短暂盖掉。
        //    开机自启 / 睡眠唤醒这两条路以前不查它 —— 那正是"还会不会和 TS 冲突"的答案（2026-12-13）。
        if (ThrottleStopGuard.IsRunning())
        {
            Console.WriteLine(Loc.T("[cpu] 重放跳过：ThrottleStop 正在运行（功耗墙与电压由它接管，我们一个字节都不写）"));
            return (true, false);
        }

        // XTU 同理：它会在应用配置 / 系统恢复时重写同一批 MSR，我们这一笔随后会被改回。
        if (XtuGuard.IsRunning())
        {
            Console.WriteLine(Loc.T("[cpu] 重放跳过：Intel XTU 正在运行（功耗墙与偏移电压由它接管，我们一个字节都不写）"));
            return (true, false);
        }

        if (!EnsureDriver()) return (false, false);

        var applied = false;

        if (pl is { } v && PkgPowerLimitMsr.Write(v.Pl1, v.Pl2).Ok) applied = true;

        // ⚠️ 存着的 0 = 「不偏移」= **不写**这一路（写 0 会把 BIOS 里设的偏移抹掉，
        //    见 CpuVoltageLimit.ResolveWrite）。所以重放时 0 一律跳过。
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
            if (CpuVoltageLimit.ResolveWrite(mv) is not { } target) continue;
            if (FivrOffset.Write(plane, target).Ok) applied = true;
        }

        return (true, applied);
    }
}
