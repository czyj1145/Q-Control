using QControl.Core.Power;

namespace QControl.Tests;

public class Dp118EcPptPlanTests
{
    [Theory]
    [InlineData(15, 15, 15, true)]
    [InlineData(95, 95, 95, true)]
    [InlineData(14, 30, 40, false)]
    [InlineData(96, 30, 40, false)]
    [InlineData(30, 40, 35, false)]
    [InlineData(30, 35, 40, true)]
    public void RequestRequiresAllThreeAndSlowNotAboveFast(int spl, int sppt, int fppt, bool expected)
        => Assert.Equal(expected, Dp118EcPptPlan.ValidRequest(spl, sppt, fppt));

    [Fact]
    public void LoweringFromOfficeBaselineLowersSlowBeforeFastThenSetsSpl()
    {
        var plan = Dp118EcPptPlan.Plan(new(0x00, 0x22, 0x22), 28, 30, 32);
        Assert.Equal([new Dp118EcPowerWrite(Dp118EcPowerField.Nspt, 30),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nfpt, 32),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspl, 28)], plan);
        Assert.True(30 <= 34 && 32 >= 30, "intermediate pair must keep Slow <= Fast");
    }

    [Fact]
    public void RaisingAboveCurrentFastRaisesFastFirst()
    {
        var plan = Dp118EcPptPlan.Plan(new(0x00, 0x22, 0x22), 40, 42, 48);
        Assert.Equal([Dp118EcPowerField.Nfpt, Dp118EcPowerField.Nspt, Dp118EcPowerField.Nspl],
            plan.Select(x => x.Field));
    }

    [Fact]
    public void RaisingBackToOfficeBaselineRestoresFastBeforeSlowAndThenSpl()
    {
        var plan = Dp118EcPptPlan.Plan(new(28, 30, 32), 45, 34, 34);
        Assert.Equal([new Dp118EcPowerWrite(Dp118EcPowerField.Nfpt, 34),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspt, 34),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspl, 45)], plan);
    }

    [Fact]
    public void ZeroCanOnlyBePlannedAsRestorationOfNspl()
    {
        var plan = Dp118EcPptPlan.Plan(new(30, 34, 34), 0, 34, 34);
        Assert.Equal([new Dp118EcPowerWrite(Dp118EcPowerField.Nspl, 0)], plan);
        Assert.False(Dp118EcPptPlan.ValidRequest(0, 34, 34));
        Assert.True(Dp118EcPptPlan.ValidPlanTarget(0, 34, 34));
    }

    [Fact]
    public void EqualTargetNeedsNoWrite()
        => Assert.Empty(Dp118EcPptPlan.Plan(new(30, 30, 32), 30, 30, 32));

    [Fact]
    public void AlreadyEqualFieldsAreSkipped()
        => Assert.Equal([new Dp118EcPowerWrite(Dp118EcPowerField.Nspl, 40)],
            Dp118EcPptPlan.Plan(new(0, 34, 34), 40, 34, 34));
}
