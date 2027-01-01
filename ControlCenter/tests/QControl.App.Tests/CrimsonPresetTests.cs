using QControl.App.Tray;
using QControl.App.Ui;

namespace QControl.App.Tests;

public class CrimsonPresetTests
{
    [Theory]
    [InlineData("light", "#AE2634")]
    [InlineData("dark", "#FF777C")]
    public void 朱砂红紧跟默认蓝且托盘与主界面同色(string mode, string ink)
    {
        Assert.Equal("default", UiPalette.Presets[0].Key);
        var preset = UiPalette.Presets[1];
        Assert.Equal("crimson", preset.Key);
        var palette = (mode == "light" ? UiPalette.Light : UiPalette.Dark).WithAccent(preset);
        Assert.Equal(ink, $"#{palette.Acc.R:X2}{palette.Acc.G:X2}{palette.Acc.B:X2}");
        Assert.Equal(Rgb.Hex(ink), TrayPalette.Resolve(mode, preset.Key).Acc);
    }
}
