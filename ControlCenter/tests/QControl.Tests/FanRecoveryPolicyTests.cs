using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>
/// 恢复代理「该继续盯、该交回、还是该退出」的判据。
///
/// 代理只有在父进程被强杀、崩溃或租约心跳停了才会真的去动风扇，这类现场没法在单测里
/// 真造一个进程来等，所以把判定抽成纯函数，用假事实把每条分支钉住 —— 尤其判定顺序
/// 和阈值：顺序错了会把"主进程正常退出"误判成交回，阈值错了会让风扇在卡顿期间没人管。
/// </summary>
public sealed class FanRecoveryPolicyTests
{
    [Fact]
    public void 租约不在_一律干净退出()
    {
        // 租约删掉意味着主进程已经自己交回；这时再发交回序列是多余的写。
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: false, FanRecoveryParentState.Exited, leaseAgeMs: 999_999);
        Assert.Equal(FanRecoveryAction.Exit, d.Action);
        Assert.Equal(FanRecoveryReason.LeaseReleased, d.Reason);
    }

    [Fact]
    public void 租约检查优先于父进程状态()
    {
        // 即使父进程已经没了，租约消失也按"已交回"处理 —— 顺序不能反。
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: false, FanRecoveryParentState.Missing, 0);
        Assert.Equal(FanRecoveryAction.Exit, d.Action);
    }

    [Fact]
    public void 拿不到父进程句柄_按已退出交回()
    {
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: true, FanRecoveryParentState.Missing, 0);
        Assert.Equal(FanRecoveryAction.Restore, d.Action);
        Assert.Equal(FanRecoveryReason.ParentMissing, d.Reason);
    }

    [Fact]
    public void 父进程已退出_交回()
    {
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: true, FanRecoveryParentState.Exited, 0);
        Assert.Equal(FanRecoveryAction.Restore, d.Action);
        Assert.Equal(FanRecoveryReason.ParentExited, d.Reason);
    }

    [Fact]
    public void 父进程状态优先于心跳超时()
    {
        // 父进程没了 + 心跳也超时，理由应落在父进程退出上；两条都触发交回，但理由要可追溯。
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: true, FanRecoveryParentState.Exited, 999_999);
        Assert.Equal(FanRecoveryReason.ParentExited, d.Reason);
    }

    [Fact]
    public void 心跳超时_交回()
    {
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: true, FanRecoveryParentState.Running,
            FanRecoveryPolicy.HeartbeatStaleMs + 1);
        Assert.Equal(FanRecoveryAction.Restore, d.Action);
        Assert.Equal(FanRecoveryReason.HeartbeatStale, d.Reason);
    }

    [Fact]
    public void 心跳刚好到阈值不算超时()
    {
        // 严格大于才超时；卡在边界上就再观察一拍，避免多一次不必要的写。
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: true, FanRecoveryParentState.Running,
            FanRecoveryPolicy.HeartbeatStaleMs);
        Assert.Equal(FanRecoveryAction.Monitor, d.Action);
    }

    [Fact]
    public void 一切正常_继续监视()
    {
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: true, FanRecoveryParentState.Running, 0);
        Assert.Equal(FanRecoveryAction.Monitor, d.Action);
        Assert.Equal(FanRecoveryReason.None, d.Reason);
    }

    [Fact]
    public void 心跳超时阈值可自定义()
    {
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: true, FanRecoveryParentState.Running, 6_000, heartbeatStaleMs: 5_000);
        Assert.Equal(FanRecoveryAction.Restore, d.Action);
    }

    [Fact]
    public void 读时间失败传零_当作刚续过继续监视()
    {
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: true, FanRecoveryParentState.Running, 0);
        Assert.Equal(FanRecoveryAction.Monitor, d.Action);
    }

    [Fact]
    public void 负的租约年龄不误判成超时()
    {
        // 系统时间被回调时 age 可能是负数；不能因为"小于阈值"之外的原因触发交回。
        var d = FanRecoveryPolicy.Evaluate(
            leasePresent: true, FanRecoveryParentState.Running, -1);
        Assert.Equal(FanRecoveryAction.Monitor, d.Action);
    }

    [Fact]
    public void 监视线程异常_按交回处理并留下理由()
    {
        var d = FanRecoveryPolicy.OnMonitorFault();
        Assert.Equal(FanRecoveryAction.Restore, d.Action);
        Assert.Equal(FanRecoveryReason.MonitorFault, d.Reason);
    }

    [Fact]
    public void 宽限期内租约被删_干净退出()
    {
        var d = FanRecoveryPolicy.AfterGrace(false, FanRecoveryReason.ParentExited);
        Assert.Equal(FanRecoveryAction.Exit, d.Action);
        Assert.Equal(FanRecoveryReason.LeaseReleased, d.Reason);
    }

    [Fact]
    public void 宽限期内租约还在_按原理由交回()
    {
        var d = FanRecoveryPolicy.AfterGrace(true, FanRecoveryReason.HeartbeatStale);
        Assert.Equal(FanRecoveryAction.Restore, d.Action);
        Assert.Equal(FanRecoveryReason.HeartbeatStale, d.Reason);
    }

    [Fact]
    public void 宽限期保留监视故障理由()
    {
        // 异常导致的交回，宽限后不能把理由丢成"无"，否则日志里看不出为什么动的风扇。
        var d = FanRecoveryPolicy.AfterGrace(true, FanRecoveryReason.MonitorFault);
        Assert.Equal(FanRecoveryAction.Restore, d.Action);
        Assert.Equal(FanRecoveryReason.MonitorFault, d.Reason);
    }

    [Theory]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    public void TakeoverRequiresLiveAcknowledgedLease(bool signal, bool alive, bool lease, bool expected)
    {
        using var ready = new ManualResetEvent(signal);
        Assert.Equal(expected, FanRecoveryPolicy.CanTakeOver(ready, 0, () => alive, () => lease));
        ready.Set();
        Assert.True(FanRecoveryPolicy.CanTakeOver(ready, 0, () => true, () => true));
    }
}
