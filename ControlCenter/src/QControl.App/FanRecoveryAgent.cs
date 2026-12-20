using System.Diagnostics;
using QControl.Core.Devices;
using QControl.Hal.Ec;
using QControl.Hal.Wmi;

namespace QControl.App;

/// <summary>
/// 风扇接管恢复代理：主进程持有 EC 的 UFA 期间由它作为子进程盯着父进程存活与租约心跳。
/// 父进程被强杀、崩溃或采样线程长时间停更时，由它执行固定交回序列
/// （`0x0206=0` + 三路 UFA=`0xFF`）并删除租约。对应 g16pro- 的独立恢复代理思路，
/// 但不常驻系统、只在有风扇占用时随主程序起一个轻量进程。
/// </summary>
internal static class FanRecoveryAgent
{
    /// <summary>租约文件超过这个时间没刷新就认为主进程卡死（主进程每 5 秒续期一次）。</summary>
    private const int HeartbeatStaleMs = 12_000;

    /// <summary>父进程状态轮询间隔；进程被强杀后约 0.4~1 秒内开始交回。</summary>
    private const int PollMs = 400;

    /// <summary>正常退出时主进程会自己交回并删租约，给它的宽限。</summary>
    private const int ExitGraceMs = 1_000;

    public static int Run(int parentPid, string? leasePath)
    {
        if (string.IsNullOrWhiteSpace(leasePath)) return 2;

        Process? parent = null;
        if (parentPid > 0)
        {
            try { parent = Process.GetProcessById(parentPid); } catch { /* 已经退出：直接走交回 */ }
        }

        var reason = "父进程不存在";
        try
        {
            while (true)
            {
                if (!File.Exists(leasePath)) return 0;
                if (parent is null || parent.HasExited)
                {
                    reason = "父进程已退出";
                    break;
                }

                try
                {
                    var age = (DateTime.UtcNow - File.GetLastWriteTimeUtc(leasePath)).TotalMilliseconds;
                    if (age > HeartbeatStaleMs)
                    {
                        reason = $"租约心跳超时（{age / 1000:0} 秒）";
                        break;
                    }
                }
                catch
                {
                    // 读时间失败不当作故障；下一轮再看。
                }

                Thread.Sleep(PollMs);
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T("[fan-agent] 监视线程异常：") + e.Message);
        }

        // 正常退出路径会在这几百毫秒里交回并删租约；租约消失了就什么都不用做。
        Thread.Sleep(ExitGraceMs);
        if (!File.Exists(leasePath)) return 0;

        // 用用户档案目录解析真实机型（与主程序一致），但恢复动作走 escape 交回路径。
        var cfgDir = Path.GetDirectoryName(Path.GetDirectoryName(leasePath));
        if (!string.IsNullOrEmpty(cfgDir))
            DeviceResolver.UseUserProfiles(Path.Combine(cfgDir, "devices"));

        Console.Error.WriteLine(Loc.T("[fan-agent] 监听到") + reason + Loc.T("，执行风扇自动交回"));
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                var dev = DeviceResolver.Resolve(MachineIdent.Collect());
                using var io = new GmWmi(dev.Ec);
                using var ec = new EcHal(io, () => dev);
                ec.ReleaseToEc();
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
}
