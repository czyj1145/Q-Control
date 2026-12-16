namespace QControl.Hal.Msr;

/// <summary>
/// Intel XTU 守卫：**它的程序跑着的时候不许我们写 MSR**（与 <see cref="ThrottleStopGuard"/> 同一条规矩）。
///
/// 为什么需要（2026-12-13 用户问「和 XTU 会冲突吗」）：
///   · XTU 与我们写的是同一批 MSR —— 0x150（FIVR 偏移）、0x610（PL1/PL2）；两边都是绝对值，
///     后写者生效，不存在"叠加"；
///   · XTU 自己会在**应用配置 / 开机自启 / 睡眠唤醒后的恢复**时重写它那份，
///     我们刚写进去的偏移与功耗墙会被它改回，界面看着就是"改了没生效"；
///   · 反过来我们切套 / 开机重放也会改掉它的设定 —— 同一个旋钮两个主人。
///
/// 所以写入侧直接拒绝并说清原因（读取侧照旧：读到的就是真值）；开机与唤醒重放同样跳过。
///
/// ⚠️ 进程名判定见 <see cref="QControl.Core.Power.XtuProcessName.IsApp"/>：`XTU*` 前缀且**排除服务进程**
///    （`XTU3SERVICE.exe`、旧版 `XtuService.exe`）。XTU 安装后服务是 Automatic，开不开界面都常驻；
///    把它算作"在跑"会让「XTU 接管」标签和整块置灰永远不消失（2026-12-16 用户反馈
///    「XTU 接管开不开都显示」）。真正会改写 MSR 的是 XTU 程序（`XTU.exe`、`XtuUiLauncher.exe` 等），
///    服务只在程序请求时代为落地，自己不会去写。
/// ⚠️ 用 <see cref="ThrottleStopGuard.ProcessNames"/> 同一份 Toolhelp 快照（<1 ms、不开进程句柄），
///    `/api/power/cpu-limit` 每秒都要查它，不能各写一套枚举。
/// ⚠️ 查不到进程时一律当"没在跑"：不能因为枚举失败就把功能锁死。
/// </summary>
public static class XtuGuard
{
    private const int CacheMs = 1000;

    private static readonly object Gate = new();
    private static bool _last;
    private static long _at = long.MinValue / 2;   // 第一次一定真查

    /// <summary>Intel XTU 程序（不含常驻服务进程）是否在跑。</summary>
    public static bool IsRunning()
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (now - _at < CacheMs) return _last;

            _at = now;
            _last = Probe();
            return _last;
        }
    }

    /// <summary>只丢掉缓存，下次调用真查一次（测试 / 用户重新检测用）。</summary>
    public static void Invalidate()
    {
        lock (Gate) _at = long.MinValue / 2;
    }

    private static bool Probe()
    {
        try
        {
            foreach (var name in ThrottleStopGuard.ProcessNames())
            {
                if (QControl.Core.Power.XtuProcessName.IsApp(name)) return true;
            }
            return false;
        }
        catch
        {
            return false;
        }
    }
}
