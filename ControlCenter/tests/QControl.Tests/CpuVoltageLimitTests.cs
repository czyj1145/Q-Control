using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 欠压（MSR 0x150 的 FIVR 偏移）的取值规则。
/// 范围 -125 ~ 0 mV：下限是本机能稳住的最深档（2026-11-28 用户拍定只给到 -125），
/// 加压一律不给。钳制只碰边界，区间内的值原样保留。
/// </summary>
public class CpuVoltageLimitTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, -5)]
    [InlineData(-24, -24)]
    [InlineData(-125, -125)]
    [InlineData(-130, -125)]     // 越界往里收
    [InlineData(-200, -125)]     // 老下限也要收到 -125
    public void 只钳边界且下限收到负一百二十五(int input, int expected)
        => Assert.Equal(expected, CpuVoltageLimit.Clamp(input));

    [Fact]
    public void 加压一律不给()
    {
        Assert.Equal(0, CpuVoltageLimit.Clamp(1));
        Assert.Equal(0, CpuVoltageLimit.Clamp(500));
    }

    [Fact]
    public void 钳制是幂等的()
    {
        foreach (var v in new[] { -300, -125, -125, -60, 0, 40 })
        {
            var once = CpuVoltageLimit.Clamp(v);
            Assert.Equal(once, CpuVoltageLimit.Clamp(once));
        }
    }

    [Fact]
    public void 文案_零说成不偏移_负值是毫伏()
    {
        Assert.Equal("不偏移", CpuVoltageLimit.Label(0));
        Assert.Equal("-125 mV", CpuVoltageLimit.Label(-125));
    }
}
