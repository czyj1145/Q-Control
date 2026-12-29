namespace QControl.Core.Safety;

/// <summary>
/// EC 慢性退化（断链 / 连续慢拍）触发进程级自救的判据 —— 纯逻辑，可单测。
///
/// <para>
/// 已有的 <c>AppState.StallRestartSeconds</c> 只认「180 秒完全没出帧」；而现场形态是
/// 每拍照常出帧、只是 EC 往返被拖到几百毫秒乃至十几秒，风扇写入失败、用户只能重开。
/// 本判据补上「链路明确断掉或连续慢拍、等自愈仍不恢复」这一类，不读时钟、不碰硬件。
/// </para>
/// </summary>
public static class EcLinkLostPolicy
{
    /// <summary>断路器断开 / 通道闩锁持续多久仍未自愈 ⇒ 触发自救重启（秒）。</summary>
    public const int BrokenLinkSeconds = 60;

    /// <summary>连续几拍超过慢拍阈值（8 秒）仍降不下来 ⇒ 触发自救重启。</summary>
    public const int SlowTickStreak = 5;

    public static bool ShouldRestart(
        bool frameSeen,
        bool linkBroken,
        double brokenSeconds,
        int slowTickStreak = 0,
        int brokenThresholdSeconds = BrokenLinkSeconds)
        => frameSeen && (
            (linkBroken && brokenSeconds >= brokenThresholdSeconds)
            || slowTickStreak >= SlowTickStreak);
}
