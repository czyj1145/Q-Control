using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 关机让路之后的"兜底恢复"判据。
///
/// 现场：长睡眠（走休眠这条会话结束路径）之后"界面能开、功能全失效、重启才好"。
/// 修法是"结束请求过了窗口、进程还活着 ⇒ 自己抬闸门"，但**窗口一开始给了 60 秒**，
/// 而 QUERYENDSESSION 只是询问阶段、慢关机本来就超过一分钟 —— 于是兜底把"正在关机"
/// 抬成了"没结束"，采样线程重新读 EC，反而让关机更卡。这几条把窗口和三个条件钉死。
/// </summary>
public sealed class ResumeGatePolicyTests
{
    [Fact]
    public void 窗口至少覆盖一次慢关机_不能回到一分钟()
    {
        // 用户现场是"关机要长按电源 30 秒"，询问阶段就可能拖过一分钟。
        // 谁把窗口缩回去，这条会红 —— 那是本文件存在的唯一理由。
        Assert.True(ResumeGatePolicy.WaitMs >= 3 * 60_000,
            "兜底窗口太短：QUERYENDSESSION 之后 Windows 可能还要等很久，短窗口会把"
            + "\"正在关机\"误判成\"没结束\"，抬起闸门重开采样，反而卡住关机");
    }

    [Fact]
    public void 慢关机的第60秒还不算没结束()
    {
        // 这正是原来那个 bug 的现场：60 秒一到就恢复 ⇒ 关机更卡。
        Assert.False(ResumeGatePolicy.ShouldResume(
            shuttingDown: true, disposed: false, elapsedMs: 60_000));
    }

    [Fact]
    public void 等满窗口而进程还在_才恢复()
    {
        Assert.True(ResumeGatePolicy.ShouldResume(
            shuttingDown: true, disposed: false, elapsedMs: ResumeGatePolicy.WaitMs));
        Assert.True(ResumeGatePolicy.ShouldResume(
            shuttingDown: true, disposed: false, elapsedMs: ResumeGatePolicy.WaitMs + 1));
    }

    [Fact]
    public void 差一毫秒都不恢复()
    {
        Assert.False(ResumeGatePolicy.ShouldResume(
            shuttingDown: true, disposed: false, elapsedMs: ResumeGatePolicy.WaitMs - 1));
    }

    [Fact]
    public void 闸门本来就抬着_不做任何事()
    {
        // 电源广播已经恢复过了（或者压根没落过闸门）：不能再"恢复"一次，
        // 那会重复起采样线程、抢同一条 EC 通道。
        Assert.False(ResumeGatePolicy.ShouldResume(
            shuttingDown: false, disposed: false, elapsedMs: ResumeGatePolicy.WaitMs * 10));
    }

    [Fact]
    public void 已经退出收尾了_绝不再恢复()
    {
        // 用户在一次"关机询问被取消"之后点了退出：句柄都关了，
        // 这时抬闸门会起一堆手里拿着已关闭句柄的线程，退出也被拖住。
        Assert.False(ResumeGatePolicy.ShouldResume(
            shuttingDown: true, disposed: true, elapsedMs: ResumeGatePolicy.WaitMs * 10));
    }

    [Fact]
    public void 时间倒流不恢复()
    {
        // TickCount64 不会倒流，但调用方传错（比如没记录时刻）时不能误判成"早就过期了"。
        Assert.False(ResumeGatePolicy.ShouldResume(
            shuttingDown: true, disposed: false, elapsedMs: -1));
    }
}
