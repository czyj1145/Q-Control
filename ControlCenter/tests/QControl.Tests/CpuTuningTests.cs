using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 「CPU 功耗调节」的取值规则。**两项都不是 PL1/PL2**（那两个字段用户态写不进去），
/// 也不是「最大处理器状态」（在 Intel HWP 机器上实测不生效）。
/// 这里钉三件事：EPP 的钳制/对齐、Turbo 开关的判据（用 &gt; 0 而不是 == 2）、
/// 以及重新启用时写回的是 2（Aggressive）而不是 1 —— 后者会悄悄改掉用户的策略。
/// </summary>
public class CpuTuningTests
{
    [Theory]
    [InlineData(-50, 0)]
    [InlineData(0, 0)]
    [InlineData(7, 7)]
    [InlineData(33, 33)]
    [InlineData(100, 100)]
    [InlineData(999, 100)]
    public void Epp只钳边界不做步进对齐(int input, int expected)
        => Assert.Equal(expected, CpuTuning.ClampEpp(input));

    [Fact]
    public void 默认值三十三必须原样保留_不能被对齐成三十()
        => Assert.Equal(33, CpuTuning.ClampEpp(CpuTuning.EppDefault));

    [Fact]
    public void Epp钳制是幂等的()
    {
        foreach (var v in new[] { -1, 0, 3, 33, 99, 100, 500 })
        {
            var once = CpuTuning.ClampEpp(v);
            Assert.Equal(once, CpuTuning.ClampEpp(once));
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(3, true)]
    public void Turbo判据_零才是关(int mode, bool expected)
        => Assert.Equal(expected, CpuTuning.IsBoostOn(mode));

    [Fact]
    public void Turbo读不到时返回空_不给默认值()
        => Assert.Null(CpuTuning.IsBoostOn(null));

    [Fact]
    public void 重新启用Turbo写回二而不是一()
    {
        Assert.Equal(2, CpuTuning.BoostValue(true));    // Aggressive = 本机默认
        Assert.Equal(0, CpuTuning.BoostValue(false));   // Disabled
    }

    [Fact]
    public void Epp文案_默认值要标出来()
        => Assert.Equal("33（默认）", CpuTuning.EppLabel(33));

    [Fact]
    public void Epp文案_非默认值只给数字()
    {
        Assert.Equal("100", CpuTuning.EppLabel(100));
        Assert.Equal("0", CpuTuning.EppLabel(0));
    }
}
