using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>风扇交回后读回确认的判据：只有明确读到接管标志为 0 才算交回完成。</summary>
public sealed class FanReleaseVerifyPolicyTests
{
    [Fact]
    public void 接管标志为零_确认交回()
    {
        Assert.Equal(FanReleaseVerify.Confirmed, FanReleaseVerifyPolicy.Evaluate(0));
        Assert.True(FanReleaseVerifyPolicy.ReleaseCompleted(FanReleaseVerify.Confirmed));
    }

    [Fact]
    public void 接管标志仍立着_交回未确认()
    {
        Assert.Equal(FanReleaseVerify.NotCleared, FanReleaseVerifyPolicy.Evaluate(1));
        Assert.False(FanReleaseVerifyPolicy.ReleaseCompleted(FanReleaseVerify.NotCleared));
    }

    [Fact]
    public void 读不到标志_按写命令结果处理()
    {
        Assert.Equal(FanReleaseVerify.Unverifiable, FanReleaseVerifyPolicy.Evaluate(null));
        Assert.True(FanReleaseVerifyPolicy.ReleaseCompleted(FanReleaseVerify.Unverifiable));
    }
}
