using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 真功耗墙（MSR 0x610 的 PL1/PL2）的取值规则。
/// 范围来自本机实测：PL1 三档 35/55/110W、PL2 固件 157W ⇒ 上限定 125/175，
/// 下限 15W（再低连基础频率都撑不住）。对齐用**向下取整**，绝不放宽用户给的上限。
/// </summary>
public class CpuPowerLimitTests
{
    [Theory]
    [InlineData(-10, 15)]
    [InlineData(15, 15)]
    [InlineData(35, 35)]
    [InlineData(73, 73)]
    [InlineData(110, 110)]
    [InlineData(125, 125)]
    [InlineData(200, 125)]
    public void Pl1只钳边界不做步进对齐(int input, int expected)
        => Assert.Equal(expected, CpuPowerLimit.ClampPl1(input));

    [Theory]
    [InlineData(0, 15)]
    [InlineData(157, 157)]
    [InlineData(175, 175)]
    [InlineData(300, 175)]
    public void Pl2保留固件默认的一百五十七瓦(int input, int expected)
        => Assert.Equal(expected, CpuPowerLimit.ClampPl2(input));

    [Fact]
    public void 固件默认值必须原样保留_不能被对齐成一百五十五()
        => Assert.Equal(157, CpuPowerLimit.ClampPl2(157));

    [Fact]
    public void 区间内的值原样保留_不做任何改写()
        => Assert.Equal(74, CpuPowerLimit.ClampPl1(74));

    [Fact]
    public void 钳制是幂等的()
    {
        foreach (var v in new[] { -5, 0, 16, 73, 124, 125, 999 })
        {
            var once = CpuPowerLimit.ClampPl1(v);
            Assert.Equal(once, CpuPowerLimit.ClampPl1(once));
        }
    }

    [Fact]
    public void 文案带瓦特单位()
        => Assert.Equal("80 W", CpuPowerLimit.Label(80));

    [Fact]
    public void Pl2低于Pl1时要能判出来()
    {
        Assert.True(CpuPowerLimit.Pl2BelowPl1(80, 60));
        Assert.False(CpuPowerLimit.Pl2BelowPl1(60, 80));
        Assert.False(CpuPowerLimit.Pl2BelowPl1(80, 80));
    }

    [Fact]
    public void 非法配对给出可复用的提示_合法配对没有提示()
    {
        Assert.Null(CpuPowerLimit.PairError(110, 157));
        Assert.Null(CpuPowerLimit.PairError(80, 80));   // 相等合法
        Assert.Equal("PL2（60 W）低于 PL1（80 W）：CPU 会按 PL1 跑，PL2 不会生效；请把 PL2 调到不低于 PL1。",
            CpuPowerLimit.PairError(80, 60));
    }

    // ---- 上限跟着"当前读到的值"走（换机型也能正常调，2026-11-29）----

    [Theory]
    [InlineData(110, 0, 110)]     // 在默认量程内：原样
    [InlineData(200, 0, 125)]     // 超出默认量程、当前值也不高 ⇒ 钳到 125
    [InlineData(200, 200, 200)]   // 这台机器的原厂就是 200 W ⇒ 200 能原样写回
    [InlineData(300, 200, 200)]   // 上限跟着当前值放大到 200，再高就钳住
    [InlineData(5, 0, 15)]        // 下限恒 15
    public void Pl1上限跟着当前值走(int input, int current, int expected)
        => Assert.Equal(expected, CpuPowerLimit.ClampPl1(input, current));

    [Theory]
    [InlineData(157, 0, 157)]
    [InlineData(176, 0, 175)]
    [InlineData(200, 0, 175)]
    [InlineData(200, 200, 200)]
    public void Pl2上限跟着当前值走(int input, int current, int expected)
        => Assert.Equal(expected, CpuPowerLimit.ClampPl2(input, current));

    // 原厂墙整条去掉了（2026-11-29 用户定：0x610 里没有三档表，那几个数没有可信出处）。
    // 现在没有任何"该是多少"的默认值 —— 恢复默认只归零欠压，墙保持当前值。
}
