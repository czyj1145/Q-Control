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

    // ---- 0 = 「不偏移」：落到硬件上是回到本次开机的固件基线，**不是**写 0 ----
    // 用户可能在 BIOS 里设了 -50 mV：写 0 就等于把他的欠压静默抹掉（2026-12-13）。

    [Fact]
    public void 不偏移时写固件基线的值而不是零()
        => Assert.Equal(-50, CpuVoltageLimit.ResolveWrite(0, -50));

    [Fact]
    public void 不偏移且基线是零时才写零()
        => Assert.Equal(0, CpuVoltageLimit.ResolveWrite(0, 0));

    [Fact]
    public void 不偏移且不知道基线时这一路不动()
        => Assert.Null(CpuVoltageLimit.ResolveWrite(0, null));

    [Fact]
    public void 明确的欠压照写_与基线无关()
    {
        Assert.Equal(-80, CpuVoltageLimit.ResolveWrite(-80, -50));
        Assert.Equal(-80, CpuVoltageLimit.ResolveWrite(-80, null));
        Assert.Equal(-80, CpuVoltageLimit.ResolveWrite(-80, 0));
    }

    [Fact]
    public void 没给值就是不动()
        => Assert.Null(CpuVoltageLimit.ResolveWrite(null, -50));

    [Fact]
    public void 基线与请求都过钳制()
    {
        Assert.Equal(-125, CpuVoltageLimit.ResolveWrite(0, -200));   // 基线越界往里收
        Assert.Equal(-125, CpuVoltageLimit.ResolveWrite(-200, null));
    }
}
