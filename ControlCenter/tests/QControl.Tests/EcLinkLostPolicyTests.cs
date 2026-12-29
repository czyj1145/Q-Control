using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>
/// EC 慢性退化触发进程级自救的判据。
///
/// 现场不是「180 秒完全没出帧」，而是照常出帧、EC 往返却被拖慢到数百毫秒乃至十几秒，
/// 风扇写入与交回跟着失败；判据必须接住这种形态，又不能把启动阶段或偶发一拍慢当成卡死。
/// </summary>
public sealed class EcLinkLostPolicyTests
{
    [Fact]
    public void 断链满60秒且已跑过首帧_触发自救()
    {
        Assert.True(EcLinkLostPolicy.ShouldRestart(
            frameSeen: true, linkBroken: true, brokenSeconds: EcLinkLostPolicy.BrokenLinkSeconds));
    }

    [Fact]
    public void 断链未满阈值_继续等自愈探针()
    {
        Assert.False(EcLinkLostPolicy.ShouldRestart(
            frameSeen: true, linkBroken: true, brokenSeconds: EcLinkLostPolicy.BrokenLinkSeconds - 1));
    }

    [Fact]
    public void 连续慢拍达到阈值_触发自救()
    {
        Assert.True(EcLinkLostPolicy.ShouldRestart(
            frameSeen: true, linkBroken: false, brokenSeconds: 0,
            slowTickStreak: EcLinkLostPolicy.SlowTickStreak));
    }

    [Fact]
    public void 偶发慢拍不触发自救()
    {
        Assert.False(EcLinkLostPolicy.ShouldRestart(
            frameSeen: true, linkBroken: false, brokenSeconds: 0,
            slowTickStreak: EcLinkLostPolicy.SlowTickStreak - 1));
    }

    [Fact]
    public void 还没跑过首帧_不判启动期慢()
    {
        Assert.False(EcLinkLostPolicy.ShouldRestart(
            frameSeen: false, linkBroken: true, brokenSeconds: 999,
            slowTickStreak: 99));
    }
}
