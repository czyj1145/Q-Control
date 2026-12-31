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

    /// <summary>
    /// 灯珠联动开着时调一颗，两颗都要下发：界面已把两颗都预览成新色，
    /// 而后端"点哪颗只写哪颗"，漏发一颗就是开关说同色、灯却不同色。
    /// </summary>
    [Fact]
    public void 联动开着时调一颗要写两颗()
    {
        Assert.Equal(["logo", "tail"],
            BacklightLink.WriteTargets(true, "logo", new[] { "logo", "tail" }));
        Assert.Equal(["logo", "tail"],
            BacklightLink.WriteTargets(true, "tail", new[] { "logo", "tail" }));
    }

    [Fact]
    public void 联动关着时只写点名那颗()
        => Assert.Equal(["logo"],
            BacklightLink.WriteTargets(false, "logo", new[] { "logo", "tail" }));

    [Fact]
    public void 只有一颗灯或名单漏了点名那颗时也不错写别的灯()
    {
        Assert.Equal(["logo"], BacklightLink.WriteTargets(true, "logo", new[] { "logo" }));
        Assert.Equal(["logo"], BacklightLink.WriteTargets(true, "logo", new[] { "tail" }));
    }

    [Theory]
    [InlineData(3, true, true, true)]      // 键盘 + 两颗灯珠：提供
    [InlineData(3, true, false, true)]     // 键盘 + Logo 灯：也提供
    [InlineData(3, false, true, true)]     // 键盘 + 尾灯：也提供
    [InlineData(3, false, false, false)]   // 两路独立灯珠都没有：不提供
    [InlineData(0, true, true, true)]      // 只有亮度、两颗灯珠都在：两颗灯珠之间可以同步
    [InlineData(0, true, false, false)]    // 只有亮度、只有一颗灯珠：没有第二路可同步，不摆
    [InlineData(0, false, true, false)]    // 同上
    public void 神光同步总开关在具备同步目标时显示(int zones, bool logo, bool tail, bool show)
        => Assert.Equal(show, BacklightLink.ShowSyncAll(zones, logo, tail));
}
