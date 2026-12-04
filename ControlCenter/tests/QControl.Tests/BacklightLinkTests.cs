using QControl.Core.Devices;
using QControl.Core.Lights;

namespace QControl.Tests;

public class BacklightLinkTests
{
    [Fact]
    public async Task FailedColorWriteNeverSavesLink()
    {
        var result = await BacklightLink.ChangeAsync(() => Task.FromResult(false),
            () => throw new InvalidOperationException("配色失败不能保存联动"));
        Assert.Equal(LinkOutcome.ColorFailed, result);
    }

    [Fact]
    public async Task SuccessfulColorWriteAndFailedSaveReportsPartialSuccessWithoutRewriting()
    {
        var events = new List<string>();
        var result = await BacklightLink.ChangeAsync(
            () => { events.Add("color"); return Task.FromResult(true); },
            () => { events.Add("save"); return Task.FromResult(false); });
        Assert.Equal(new[] { "color", "save" }, events);
        Assert.Equal(LinkOutcome.SettingFailed, result);
    }

    [Fact]
    public async Task TurningOffOnlySavesSetting()
        => Assert.Equal(LinkOutcome.Saved, await BacklightLink.ChangeAsync(null, () => Task.FromResult(true)));

    [Theory]
    [InlineData(null, 3, 2, LinkTarget.Keyboard, BacklightModes.EffectAmbilight)]
    [InlineData("logo", 3, 2, LinkTarget.ExtraLights, 2)]
    [InlineData("tail", 3, 2, LinkTarget.ExtraLights, 3)]
    [InlineData("logo", 3, 1, LinkTarget.None, 2)]
    [InlineData(null, 1, 2, LinkTarget.None, BacklightModes.EffectAmbilight)]
    [InlineData("tail", 0, 2, LinkTarget.ExtraLights, 3)]
    public void SwitchAndEffectFollowEditingTarget(string? extra, int zones, int lights, LinkTarget target, long effect)
    {
        var effects = new Dictionary<string, long> { ["logo"] = 2, ["tail"] = 3 };
        Assert.Equal(target, BacklightLink.VisibleSwitch(extra, zones, lights));
        Assert.Equal(effect, BacklightLink.ActiveEffect(extra, BacklightModes.EffectAmbilight, effects));
    }
}
