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

    // ---- 「恢复默认」要回到的原厂墙（EC 切档时固件自己写的值）----

    [Theory]
    [InlineData("office", 35)]
    [InlineData("game", 55)]
    [InlineData("beast", 110)]
    public void 各档原厂PL1按实测三十五六十一百一十(string mode, int pl1)
    {
        var stock = CpuPowerLimit.Stock(mode);
        Assert.NotNull(stock);
        Assert.Equal(pl1, stock!.Value.Pl1);
        Assert.Equal(157, stock.Value.Pl2);      // PL2 三档恒 157，不许跟着档位变
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("office1")]      // 差一个字也不能命中
    public void 档位未知时不给猜的瓦数(string? mode)
        => Assert.Null(CpuPowerLimit.Stock(mode));

    [Fact]
    public void 原厂墙必须落在滑块区间内_否则恢复默认会被钳成另一个数()
    {
        foreach (var mode in new[] { "office", "game", "beast" })
        {
            var (pl1, pl2) = CpuPowerLimit.Stock(mode)!.Value;
            Assert.Equal(pl1, CpuPowerLimit.ClampPl1(pl1));
            Assert.Equal(pl2, CpuPowerLimit.ClampPl2(pl2));
        }
    }
}
