using System.Diagnostics;
using QControl.Core.Devices;
using QControl.Core.Safety;
using QControl.Hal.Ec;
using QControl.Hal.Wmi;

namespace QControl.App;

/// <summary>
/// 风扇接管恢复代理：主进程持有 EC 的 UFA 期间由它作为子进程盯着父进程存活与租约心跳。
/// 父进程被强杀、崩溃或采样线程长时间停更时，由它执行固定交回序列
/// （`0x0206=0` + 三路 UFA=`0xFF`）并删除租约。只在有风扇占用时随主程序起一个轻量进程，
/// 不常驻系统。
///
/// <para>
/// 「该不该交回」由 <see cref="FanRecoveryPolicy"/> 判定（纯逻辑、可单测）；本类只负责
/// 采集事实（文件、进程）、等待宽限期、以及真正执行交回。
/// </para>
/// </summary>
internal static class FanRecoveryAgent
{
    /// <summary>租约文件超过这个时间没刷新就认为主进程卡死（主进程每 5 秒续期一次）。</summary>
    private const int HeartbeatStaleMs = FanRecoveryPolicy.HeartbeatStaleMs;

    /// <summary>父进程状态轮询间隔；进程被强杀后约 0.4~1 秒内开始交回。</summary>
    private const int PollMs = 400;

    /// <summary>正常退出时主进程会自己交回并删租约，给它的宽限。</summary>
    private const int ExitGraceMs = 1_000;

    public static int Run(int parentPid, string? leasePath, string? readyName = null)
    {
        if (string.IsNullOrWhiteSpace(leasePath)) return 2;

        // 主进程失联后的交回兜底：满载时也要按时轮询父进程与租约心跳。
        ProcessScheduling.ApplyFanAgent();

        Process? parent = null;
        if (parentPid > 0)
        {
            try { parent = Process.GetProcessById(parentPid); } catch { /* 已经退出：直接走交回 */ }
        }

        var decision = Decide(parent, leasePath);
        if (readyName != null && decision.Action == FanRecoveryAction.Monitor)
        {
            try
            {
                using var ready = EventWaitHandle.OpenExisting(readyName);
                ready.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { /* 主进程已退出，继续按租约监视 */ }
        }
        try
        {
            while (decision.Action == FanRecoveryAction.Monitor)
            {
                Thread.Sleep(PollMs);
                decision = Decide(parent, leasePath);
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T("[fan-agent] 监视线程异常：") + e.Message);
            decision = FanRecoveryPolicy.OnMonitorFault();
        }

        // 租约已被主进程删掉：干净退出，不必等宽限。
        if (decision.Action == FanRecoveryAction.Exit) return 0;

        // 正常退出路径会在这几百毫秒里交回并删租约；租约消失了就什么都不用做。
        Thread.Sleep(ExitGraceMs);
        decision = FanRecoveryPolicy.AfterGrace(File.Exists(leasePath), decision.Reason);
        if (decision.Action == FanRecoveryAction.Exit) return 0;

        return Restore(leasePath, decision);
    }

    // 常驻监视不需要加载硬件恢复路径的类型。
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int Restore(string leasePath, FanRecoveryDecision decision)
    {
        // 用用户档案目录解析真实机型（与主程序一致），但恢复动作走 escape 交回路径。
        var cfgDir = Path.GetDirectoryName(Path.GetDirectoryName(leasePath));
        if (!string.IsNullOrEmpty(cfgDir))
            DeviceResolver.UseUserProfiles(Path.Combine(cfgDir, "devices"));

        Console.Error.WriteLine(Loc.T("[fan-agent] 监听到") + Describe(decision.Reason) + Loc.T("，执行风扇自动交回"));
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                var dev = DeviceResolver.Resolve(MachineIdent.Collect());
                using var io = new GmWmi(dev.Ec);
                using var ec = new EcHal(io, () => dev);
                var r = ec.ReleaseToEc();
                if (r.TryGetPropertyValue("release_verified", out var v)
                    && v is System.Text.Json.Nodes.JsonValue jv
                    && jv.TryGetValue<bool>(out var verified) && !verified)
                {
                    Console.Error.WriteLine(Loc.T("[fan-agent] 交回后回读未确认接管标志已清零：") + $"{attempt}/3");
                    if (attempt < 3) Thread.Sleep(1500);
                    continue;
                }
                try { File.Delete(leasePath); } catch { /* 删不掉会留到下次启动再交回 */ }
                Console.WriteLine(Loc.T("[fan-agent] 已将残留风扇控制交回 EC 固件并删除租约：") + dev.Id);
                return 0;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(Loc.T("[fan-agent] 交回失败：") + $"{attempt}/3: {e.Message}");
                if (attempt < 3) Thread.Sleep(1500);
            }
        }

        // 交回失败保留租约，下次主程序启动时 RecoverStaleFanLease 还会再试。
        Console.Error.WriteLine(Loc.T("[fan-agent] 三次交回均失败，保留租约待下次启动恢复"));
        return 1;
    }

    /// <summary>采集当前事实，交给判据得出这一拍该做什么。</summary>
    private static FanRecoveryDecision Decide(Process? parent, string leasePath)
    {
        if (!File.Exists(leasePath))
            return FanRecoveryPolicy.Evaluate(leasePresent: false, FanRecoveryParentState.Running, 0);

        // 读时间失败不当作故障；当作刚续过，下一轮再看。
        var ageMs = 0.0;
        try { ageMs = (DateTime.UtcNow - File.GetLastWriteTimeUtc(leasePath)).TotalMilliseconds; }
        catch { }

        var parentState = parent is null
            ? FanRecoveryParentState.Missing
            : parent.HasExited
                ? FanRecoveryParentState.Exited
                : FanRecoveryParentState.Running;

        return FanRecoveryPolicy.Evaluate(leasePresent: true, parentState, ageMs, HeartbeatStaleMs);
    }

    private static string Describe(FanRecoveryReason reason) => reason switch
    {
        FanRecoveryReason.ParentMissing => "父进程不存在",
        FanRecoveryReason.ParentExited => "父进程已退出",
        FanRecoveryReason.HeartbeatStale => "租约心跳超时",
        FanRecoveryReason.MonitorFault => "监视线程异常",
        _ => "父进程已退出",
    };
}
