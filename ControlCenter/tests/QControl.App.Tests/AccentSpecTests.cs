using System.Windows;
using System.Windows.Media;
using QControl.App.Tray;
using QControl.App.Ui;

namespace QControl.App.Tests;

public class AccentSpecTests
{
    [Theory]
    [InlineData("#1a2b3c", "#1A2B3C")]
    [InlineData("1a2b3c", "#1A2B3C")]
    [InlineData(" #Ff00Aa ", "#FF00AA")]
    public void HEX归一为大写六位(string raw, string expected)
    {
        Assert.True(AccentSpec.TryHex(raw, out var hex));
        Assert.Equal(expected, hex);
        Assert.Equal(expected, AccentSpec.Normalize(raw));
    }

    [Theory]
    [InlineData("")]
    [InlineData("red")]
    [InlineData("#123")]
    [InlineData("#12345")]
    [InlineData("#1234567")]
    [InlineData("#GGGGGG")]
    public void 非法HEX被拒绝(string raw)
    {
        Assert.False(AccentSpec.TryHex(raw, out _));
        Assert.False(AccentSpec.TryNormalize(raw, out _));
        Assert.Equal(AccentSpec.Default, AccentSpec.Normalize(raw));
    }

    [Theory]
    [InlineData("MINT", "mint")]
    [InlineData(" default ", "default")]
    [InlineData("unknown", "default")]
    public void 预设key大小写无关且非法回退默认(string raw, string expected)
        => Assert.Equal(expected, AccentSpec.Normalize(raw));

    [Fact]
    public void 暗色可读范围内的主色原样保留()
    {
        var scheme = AccentSpec.CustomScheme("#4DD6FF", light: false);
        Assert.NotNull(scheme);
        Assert.Equal("#4DD6FF", scheme.Ink);
        Assert.Equal("#4DD6FF", scheme.Fill);
        Assert.Equal("#101114", scheme.Canvas);
        Assert.Equal("#202226", scheme.Panel);
    }

    [Theory]
    [InlineData("#000000", false)]
    [InlineData("#101114", false)]
    [InlineData("#FFFFFF", true)]
    [InlineData("#F4F7FC", true)]
    public void 过暗过亮的主色按明暗夹紧以保证可读(string hex, bool light)
    {
        var scheme = AccentSpec.CustomScheme(hex, light);
        Assert.NotNull(scheme);
        var ink = Rgb.Hex(scheme.Ink);
        var lum = (ink.R * 0.2126 + ink.G * 0.7152 + ink.B * 0.0722) / 255.0;
        if (light) Assert.True(lum < 0.5, $"浅色强调色太亮：{scheme.Ink}");
        else Assert.True(lum > 0.5, $"深色强调色太暗：{scheme.Ink}");
    }

    [Fact]
    public void 渐变按钮文字按两端对比度选黑白()
    {
        Assert.Equal("#0b0d12", AccentSpec.ReadableInk(Rgb.Hex("#FFFF00"), Rgb.Hex("#FFC800")));
        Assert.Equal("#ffffff", AccentSpec.ReadableInk(Rgb.Hex("#001122"), Rgb.Hex("#330044")));
    }

    [Fact]
    public void 自定义色灌进调色板字典并维持按钮文字对比()
    {
        var res = new ResourceDictionary();
        var palette = UiPalette.Dark.WithAccent("#4DD6FF");
        palette.Apply(res);
        Assert.Equal(Color.FromRgb(0x4D, 0xD6, 0xFF), ((SolidColorBrush)res["AccentFillBrush"]).Color);
        Assert.Equal(Color.FromRgb(0x4D, 0xD6, 0xFF), ((SolidColorBrush)res["AccBrush"]).Color);
        var grad = Assert.IsType<LinearGradientBrush>(res["AccGradBrush"]);
        var onAcc = ((SolidColorBrush)res["OnAccFgBrush"]).Color;
        var ink = Rgb.Hex(AccentSpec.Hex(new Rgb(onAcc.R, onAcc.G, onAcc.B)));
        foreach (var stop in grad.GradientStops)
        {
            var bg = Rgb.Hex(AccentSpec.Hex(new Rgb(stop.Color.R, stop.Color.G, stop.Color.B)));
            var la = Luminance(bg);
            var lb = Luminance(ink);
            Assert.True((Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05) >= 4.5);
        }
    }

    [Fact]
    public void 预设顺序把朱砂红放在默认蓝下面()
        => Assert.Equal(["default", "crimson", "sunset", "endfield", "mint", "nebula", "graphite"],
            UiPalette.Presets.Select(p => p.Key).ToArray());

    [Fact]
    public void 非法主题色沿用基础配色而不产生半套色()
        => Assert.Same(UiPalette.Dark, UiPalette.Dark.WithAccent("bogus"));

    [Fact]
    public void 托盘菜单跟随自定义色()
    {
        var dark = TrayPalette.Resolve("dark", "#4DD6FF");
        Assert.Equal(Rgb.Hex("#4DD6FF"), dark.Acc);
        Assert.Equal(Rgb.Hex("#202226"), dark.BgTop);
        var light = TrayPalette.Resolve("light", "#FFFFFF");
        Assert.Equal(Rgb.Hex(AccentSpec.CustomScheme("#FFFFFF", light: true)!.Ink), light.Acc);
        Assert.Equal(Rgb.Hex(ThemeHex.DarkAcc), TrayPalette.Resolve("dark", "bogus").Acc);
    }

    private static double Luminance(Rgb c)
    {
        static double Ch(byte v)
        {
            var x = v / 255.0;
            return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }
}
