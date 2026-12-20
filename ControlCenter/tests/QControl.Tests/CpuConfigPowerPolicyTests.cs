using QControl.Core.Power;

namespace QControl.Tests;

public class CpuConfigPowerPolicyTests
{
    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, null, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, false, null, false)]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, false, true)]
    [InlineData(false, true, null, true)]
    [InlineData(false, false, true, false)]
    [InlineData(false, false, false, false)]
    [InlineData(false, false, null, false)]
    public void AutomaticPowerSuspensionOnlyAffectsAmd(bool isAmd, bool requested,
        bool? acPlugged, bool expected)
        => Assert.Equal(expected, CpuConfigPowerPolicy.IsEnabledForPlatform(isAmd, requested, acPlugged));

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, null, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, null, false)]
    public void ConfigurationOnlyRunsWhenRequestedAndAcIsConfirmed(bool requested, bool? acPlugged, bool expected)
        => Assert.Equal(expected, new CpuConfigPowerPolicy(requested, acPlugged).Enabled);

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, null, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    [InlineData(false, null, false)]
    public void EditingRemainsAvailableDuringAutomaticSuspension(bool requested, bool? acPlugged, bool expected)
        => Assert.Equal(expected, new CpuConfigPowerPolicy(requested, acPlugged).CanEdit);

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    [InlineData(true, false, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, null, true, false)]
    [InlineData(true, null, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(false, false, true, false)]
    public void OnlyTheActiveConfigurationOnAcCanReachHardware(bool requested, bool? acPlugged,
        bool isActive, bool expected)
        => Assert.Equal(expected, new CpuConfigPowerPolicy(requested, acPlugged).ShouldApply(isActive));

    [Fact]
    public void BatterySuspensionPreservesPreferenceAndResumesOnAc()
    {
        var state = new CpuConfigPowerPolicy(true, true);

        state = state with { AcPlugged = false };
        Assert.False(state.Enabled);
        Assert.True(state.Requested);
        Assert.Contains("电池供电", state.BlockReason);

        state = state with { AcPlugged = true };
        Assert.True(state.Enabled);
        Assert.Null(state.BlockReason);
    }

    [Fact]
    public void DisabledPreferenceRemainsDisabledAfterReconnect()
    {
        var state = new CpuConfigPowerPolicy(false, false);

        state = state with { AcPlugged = true };

        Assert.False(state.Enabled);
        Assert.False(state.Requested);
    }

    [Fact]
    public void ManualDisableWhileSuspendedCancelsAutomaticResume()
    {
        var state = new CpuConfigPowerPolicy(true, false);

        state = state with { Requested = false, AcPlugged = true };

        Assert.False(state.Enabled);
    }

    [Fact]
    public void UnknownPowerPausesWithoutLosingPreference()
    {
        var state = new CpuConfigPowerPolicy(true, null);

        Assert.False(state.Enabled);
        Assert.True(state.Requested);
        Assert.Contains("尚未确认", state.BlockReason);
        Assert.True((state with { AcPlugged = true }).Enabled);
    }
}
