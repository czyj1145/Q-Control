namespace QControl.Core.Safety;

/// <summary>恢复代理监视的父进程状态。</summary>
public enum FanRecoveryParentState
{
    /// <summary>父进程还在跑。</summary>
    Running,

    /// <summary>父进程曾拿到句柄，但已经退出。</summary>
    Exited,

    /// <summary>一开始就拿不到父进程句柄（进程已不存在，或 PID 无效）。</summary>
    Missing,
}

/// <summary>恢复代理该采取的动作。</summary>
public enum FanRecoveryAction
{
    /// <summary>继续监视，什么都不做。</summary>
    Monitor,

    /// <summary>执行固定交回序列，把风扇还给固件。</summary>
    Restore,

    /// <summary>干净退出，不需要交回。</summary>
    Exit,
}

/// <summary>动作背后的判定理由，用于日志追溯。</summary>
public enum FanRecoveryReason
{
    None,
    LeaseReleased,
    ParentMissing,
    ParentExited,
    HeartbeatStale,
    MonitorFault,
}

/// <summary>一次判定的结果：动作 + 理由。</summary>
public sealed record FanRecoveryDecision(FanRecoveryAction Action, FanRecoveryReason Reason);

/// <summary>
/// 独立恢复代理「现在该继续盯、该交回、还是该退出」的唯一判据 —— 纯逻辑，可单测。
///
/// <para>
/// 判定所需的全部事实都由调用方喂进来：租约在不在、父进程什么状态、租约多久没续期。
/// 本类不读时钟、不碰文件、不查进程，所以判定顺序和阈值写错时单测能直接钉住，
/// 不需要真起一个代理进程去等心跳超时。
/// </para>
///
/// <para>
/// 这是一个**判据**不是**动作**：真正把风扇交回固件仍由应用层的恢复代理做，
/// 这里只回答「该不该交回、为什么」。
/// </para>
/// </summary>
public static class FanRecoveryPolicy
{
    /// <summary>只有本轮代理已应答、仍存活且租约存在时，才能开始写入。</summary>
    public static bool CanTakeOver(WaitHandle ready, int timeoutMs, Func<bool> alive, Func<bool> leased)
        => ready.WaitOne(timeoutMs) && alive() && leased();


    /// <summary>租约心跳超过这个时长没续，就认为主进程卡死。</summary>
    public const int HeartbeatStaleMs = 12_000;

    /// <summary>
    /// 监视循环每一拍的判定。
    ///
    /// <param name="leasePresent">租约文件当前是否存在。</param>
    /// <param name="parentState">父进程状态。</param>
    /// <param name="leaseAgeMs">租约距上次续期过了多久；读不出来传 0（当作刚续过）。</param>
    /// <param name="heartbeatStaleMs">心跳超时阈值，默认 <see cref="HeartbeatStaleMs"/>。</param>
    /// </summary>
    public static FanRecoveryDecision Evaluate(
        bool leasePresent,
        FanRecoveryParentState parentState,
        double leaseAgeMs,
        int heartbeatStaleMs = HeartbeatStaleMs)
    {
        if (!leasePresent)
            return new(FanRecoveryAction.Exit, FanRecoveryReason.LeaseReleased);

        if (parentState == FanRecoveryParentState.Missing)
            return new(FanRecoveryAction.Restore, FanRecoveryReason.ParentMissing);

        if (parentState == FanRecoveryParentState.Exited)
            return new(FanRecoveryAction.Restore, FanRecoveryReason.ParentExited);

        if (leaseAgeMs > heartbeatStaleMs)
            return new(FanRecoveryAction.Restore, FanRecoveryReason.HeartbeatStale);

        return new(FanRecoveryAction.Monitor, FanRecoveryReason.None);
    }

    /// <summary>监视线程自身抛异常时的判定：按固定交回处理，理由记为监视故障。</summary>
    public static FanRecoveryDecision OnMonitorFault()
        => new(FanRecoveryAction.Restore, FanRecoveryReason.MonitorFault);

    /// <summary>
    /// 退出宽限期之后的判定。主进程在这几百毫秒里已经自己交回并删了租约就干净退出；
    /// 租约还在就按先前观察到的理由交回。
    /// </summary>
    public static FanRecoveryDecision AfterGrace(bool leaseStillPresent, FanRecoveryReason pending)
        => leaseStillPresent
            ? new(FanRecoveryAction.Restore, pending)
            : new(FanRecoveryAction.Exit, FanRecoveryReason.LeaseReleased);
}
