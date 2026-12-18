using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 应用 AMD 功耗配置后的读回判据：只认「三项同时命中 + 末两次连续 + 中途没有回变」。
/// 读不到 / 第一次命中 / 被别的控制源改回去，都不能报成功。
/// </summary>
public class AmdPowerReadbackTests
{
    private static AmdCpuProfile Target => new(45, 35, 55);

    // DragonRangePpt 的顺序是 (STAPM, Fast, Slow)。
    private static DragonRangePpt Hit => new(45, 55, 35);
    private static DragonRangePpt Miss => new(55, 65, 102);

    [Fact]
    public void 没有读回值不能报成功()
    {
        var r = AmdPowerReadback.Apply(Target, []);
        Assert.False(r.Ok);
        Assert.Contains("没有拿到", r.Message);
    }

    [Fact]
    public void 第一次命中还不算稳定()
    {
        var r = AmdPowerReadback.Apply(Target, [Miss, Hit]);
        Assert.False(r.Ok);
        Assert.Contains("连续两次", r.Message);
    }

    [Fact]
    public void 连续两次命中才算成功()
    {
        var r = AmdPowerReadback.Apply(Target, [Miss, Hit, Hit]);
        Assert.True(r.Ok);
        Assert.Contains("连续两次读回匹配", r.Message);
    }

    [Fact]
    public void 命中后回变再命中也不能报成功()
    {
        var r = AmdPowerReadback.Apply(Target, [Hit, Miss, Hit, Hit]);
        Assert.False(r.Ok);
        Assert.Contains("发生变化", r.Message);
        Assert.Contains("来源未确定", r.Message);
    }

    [Fact]
    public void 从没命中要说清楚()
    {
        var r = AmdPowerReadback.Apply(Target, [Miss, Miss]);
        Assert.False(r.Ok);
        Assert.Contains("未观察到", r.Message);
    }

    [Fact]
    public void SPL不一样也不算命中()
    {
        var wrongSpl = new DragonRangePpt(55, 55, 35);
        var r = AmdPowerReadback.Apply(Target, [wrongSpl, wrongSpl]);
        Assert.False(r.Ok);
        Assert.Contains("未观察到", r.Message);
    }
}
