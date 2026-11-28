using System.Diagnostics;

namespace QControl.Hal.Msr;

/// <summary>
/// ThrottleStop 进程守卫：**它跑着的时候不许我们写 MSR**。
///
/// 为什么需要它（2026-11-28 本机实测）：
///   · TS 的驱动与 PawnIO 互不干扰（两个服务、两个设备），装在一起、同时开着都不冲突；
///   · 但它们写的是**同一批 MSR**（0x610 功耗墙、0x150 OC mailbox）。TS 主程序在跑时按自己的
///     profile 持续回写 —— 我们写 70/70 W，约六秒后读回 80/80 W，界面上就是"改了没生效"。
///   · 这不是协议冲突，也不会伤硬件（单次 wrmsr 是原子的），纯粹是同一个旋钮两个主人。
///     所以**写入侧直接拒绝**，并说清"先退出 TS 再调"；读取侧照旧（读到的就是真值）。
///
/// ⚠️ 只看进程名 `ThrottleStop`。TS 退出时会连驱动一起删掉，那种情况不需要拦 ——
///    驱动没了，我们的写本来就会失败并给出自己的原因。
/// ⚠️ 2 秒缓存：进页面读一次状态、拖一次滑块各查一次，不必每次都枚举进程表。
/// </summary>
public static class ThrottleStopGuard
{
    private const int CacheMs = 2000;
    private const string ProcessName = "ThrottleStop";

    private static readonly object Gate = new();
    private static bool _last;
    private static long _at = long.MinValue / 2;   // 第一次一定真查

    /// <summary>ThrottleStop 主程序是否在跑。</summary>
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

    private static bool Probe()
    {
        try
        {
            var procs = Process.GetProcessesByName(ProcessName);
            if (procs.Length == 0) return false;

            foreach (var p in procs) p.Dispose();
            return true;
        }
        catch
        {
            // 枚举失败就当作"没在跑"：不能因为查不到进程就把功能锁死
            return false;
        }
    }
}
