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

    // fPPT 允许高于 sPPT/SPL（固件游戏档就是 102 W）：UI / AmdCpuProfile.Valid /
    // EC 写入口都放到 120 W，计划层必须接受同一区间，否则 96–120 W 永远写不进 EC。
    [Theory]
    [InlineData(75, 90, 96, true)]
    [InlineData(75, 90, 102, true)]
    [InlineData(75, 90, 108, true)]
    [InlineData(75, 90, 120, true)]
    [InlineData(75, 90, 121, false)]
    [InlineData(30, 96, 102, false)]   // sPPT 仍封顶 95
    [InlineData(96, 90, 102, false)]   // SPL 仍封顶 95
    public void FpptMayExceedThe95WSplAndSpptCap(int spl, int sppt, int fppt, bool expected)
        => Assert.Equal(expected, Dp118EcPptPlan.ValidRequest(spl, sppt, fppt));

    [Fact]
    public void PlansFpptAbove95WithoutThrowing()
    {
        // 固件游戏档 fPPT 102 W → 目标 108 W；sPPT 90 未饱和，只改 fPPT + SPL。
        var plan = Dp118EcPptPlan.Plan(new(30, 90, 102), 75, 90, 108);
        Assert.Equal([new Dp118EcPowerWrite(Dp118EcPowerField.Nfpt, 108),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspl, 75)], plan);
        Assert.True(Dp118EcPptPlan.ValidPlanTarget(75, 90, 108));
    }

    [Fact]
    public void EqualTargetNeedsNoWrite()
        => Assert.Empty(Dp118EcPptPlan.Plan(new(30, 30, 32), 30, 30, 32));

    [Fact]
    public void AlreadyEqualFieldsAreSkipped()
        => Assert.Equal([new Dp118EcPowerWrite(Dp118EcPowerField.Nspl, 40)],
            Dp118EcPptPlan.Plan(new(0, 34, 34), 40, 34, 34));

    [Fact]
    public void ExplicitApplyPinsZeroEcFieldsEvenWhenTargetEqualsEffectiveFirmwareValue()
    {
        // EC 三个字节都是 0（全跟随固件），当前读回 55 / 65 / 102；目标恰好也是 55 / 65 / 102。
        // 显式应用必须把三个字段都写成显式覆盖，否则切系统模式后限值又跟着固件走。
        var plan = Dp118EcPptPlan.Plan(new(55, 65, 102), 55, 65, 102, rawCurrent: new(0, 0, 0));
        Assert.Equal([
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspt, 65),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nfpt, 102),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspl, 55),
        ], plan);
    }

    [Fact]
    public void PinningKeepsOrderingSafeWhenComparedAgainstFirmwareDefaults()
    {
        // EC 只有 Slow 被覆盖成 90，Fast 为 0（固件默认 102）；目标 30 / 40：应先降 Slow，再降 Fast。
        var plan = Dp118EcPptPlan.Plan(new(55, 90, 102), 50, 30, 40, rawCurrent: new(0, 90, 0));
        Assert.Equal([
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspt, 30),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nfpt, 40),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspl, 50),
        ], plan);
    }

    [Fact]
    public void ReleaseLowersSlowBeforeClearingFastWhenBothFieldsAreOverridden()
    {
        // 办公档固件默认 45/45：若直接清 Fast，仍覆盖的 Slow 90 会高于新 Fast 45。
        var plan = Dp118EcPptPlan.PlanRelease(new(55, 90, 95));
        Assert.Equal([
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspt, Dp118EcPptPlan.MinW),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nfpt, 0),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspt, 0),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspl, 0),
        ], plan);
    }

    [Fact]
    public void ReleaseSkipsTemporaryPinWhenSlowAlreadyAtMinimumOrUnused()
    {
        Assert.Equal([
            new Dp118EcPowerWrite(Dp118EcPowerField.Nfpt, 0),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspt, 0),
            new Dp118EcPowerWrite(Dp118EcPowerField.Nspl, 0),
        ], Dp118EcPptPlan.PlanRelease(new(55, 15, 95)));

        Assert.Equal([new Dp118EcPowerWrite(Dp118EcPowerField.Nspt, 0)],
            Dp118EcPptPlan.PlanRelease(new(0, 40, 0)));

        Assert.Equal([new Dp118EcPowerWrite(Dp118EcPowerField.Nfpt, 0)],
            Dp118EcPptPlan.PlanRelease(new(0, 0, 50)));

        Assert.Empty(Dp118EcPptPlan.PlanRelease(new(0, 0, 0)));
    }
}
