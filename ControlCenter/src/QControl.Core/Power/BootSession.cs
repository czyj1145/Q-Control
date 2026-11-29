namespace QControl.Core.Power;

/// <summary>
/// 「本次进程启动是不是这次开机的第一次」—— 决定要不要采开机快照（见 `AppState.CaptureBootStockPl`）。
///
/// 为什么不能只看"系统已运行多久"（2026-11-29）：
///   · 只看 `uptime &lt; 3 分钟` 的话，**开机自启要等用户登录**，倒杯水回来就超时了，
///     那就永远采不到 —— 而采不到等于这个功能对"登录慢的人"不存在；
///   · 只看"我们是不是第一个跑的"又太弱：别的软件可能已经改过 0x610。
///
/// 所以两条判据取并集：
///   ① **uptime 比上次我们见到的小** ⇒ 机器重启过（同一次开机里 uptime 只增不减）。
///      这条正好解决"登录慢"：哪怕开机 40 分钟才启动，只要这次开机我们还没跑过，就能采。
///   ② 没有历史记录（第一次装 / 文件丢了）时退回 3 分钟窗口 —— 只在这种"首次"场景才靠它。
///
/// ⚠️ 同一 次开机里第二次启动 Q-Control 一定不 fresh（uptime 只会更大），
///    否则会把我们自己上次写的值当成固件值 —— 那是错的观测，比没有更糟。
/// </summary>
public static class BootSession
{
    /// <summary>没有历史记录时可接受的开机时长上限（秒）。</summary>
    public const long FreshWindowSec = 180;

    /// <summary>
    /// <paramref name="uptimeSec"/> = 本次进程启动时的系统已运行秒数；
    /// <paramref name="lastUptimeSec"/> = 上一次启动时记下的那个数（null = 没有记录）。
    /// </summary>
    public static bool IsFresh(long uptimeSec, long? lastUptimeSec)
    {
        if (uptimeSec < 0) return false;
        if (lastUptimeSec is not { } last) return uptimeSec <= FreshWindowSec;   // 首次：只信 3 分钟内
        return uptimeSec < last;                                                // 回退 ⇒ 重启过
    }
}
