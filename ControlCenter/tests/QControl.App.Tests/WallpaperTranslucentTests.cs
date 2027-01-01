using System.Windows;
using System.Windows.Media;
using QControl.App.Ui;

namespace QControl.App.Tests;

/// <summary>
/// 背景图模式的表面透明化（<see cref="UiTheme.ApplyTranslucentSurfaces"/>）：
/// 大面积表面压成半透明让照片透出来，浮层画刷（PopupBrush）不在名单里、保持不透明。
/// </summary>
public class WallpaperTranslucentTests
{
    private static ResourceDictionary MakeDictionary()
    {
        var res = new ResourceDictionary
        {
            ["PanelBrush"] = MakeSolid(0x11, 0x15, 0x1D),
            ["Panel2Brush"] = MakeSolid(0x1B, 0x21, 0x30),
            ["RailBrush"] = MakeSolid(0x16, 0x1A, 0x24),
            ["TopbarBrush"] = MakeSolid(0x14, 0x18, 0x22),
            ["PopupBrush"] = MakeSolid(0x11, 0x15, 0x1D),
            ["CardBrush"] = new LinearGradientBrush(
                Color.FromRgb(0x11, 0x15, 0x1D), Color.FromRgb(0x1B, 0x1D, 0x21), 90),
            ["TxtBrush"] = MakeSolid(0xE6, 0xE9, 0xEF),   // 文字画刷不许被碰
        };
        return res;
    }

    private static SolidColorBrush MakeSolid(byte r, byte g, byte b)
    {
        var b2 = new SolidColorBrush(Color.FromRgb(r, g, b));
        b2.Freeze();
        return b2;
    }

    [Fact]
    public void 暗色下大面积表面压成百分之七十透明度()
    {
        var res = MakeDictionary();

        UiTheme.ApplyTranslucentSurfaces(res);

        var panel2 = Assert.IsType<SolidColorBrush>(res["Panel2Brush"]);
        Assert.Equal(0xB4, panel2.Color.A);
        Assert.Equal(0x1B, panel2.Color.R);            // RGB 不变，只动 alpha
        Assert.True(panel2.IsFrozen);
        Assert.Equal(0xB4, Assert.IsType<SolidColorBrush>(res["RailBrush"]).Color.A);
        Assert.Equal(0xB4, Assert.IsType<SolidColorBrush>(res["TopbarBrush"]).Color.A);
        Assert.Equal(0xB4, Assert.IsType<SolidColorBrush>(res["PanelBrush"]).Color.A);

        var card = Assert.IsType<LinearGradientBrush>(res["CardBrush"]);
        Assert.All(card.GradientStops, s => Assert.Equal(0xB4, s.Color.A));
        Assert.Equal(2, card.GradientStops.Count);
    }

    [Fact]
    public void 亮色与暗色统一到同一档透明度()
    {
        var light = MakeDictionary();
        var dark = MakeDictionary();

        UiTheme.ApplyTranslucentSurfaces(light);
        UiTheme.ApplyTranslucentSurfaces(dark);

        Assert.Equal(
            Assert.IsType<SolidColorBrush>(dark["Panel2Brush"]).Color.A,
            Assert.IsType<SolidColorBrush>(light["Panel2Brush"]).Color.A);
        Assert.Equal(0xB4, Assert.IsType<SolidColorBrush>(light["Panel2Brush"]).Color.A);
    }

    [Fact]
    public void 浮层画刷保持不透明()
    {
        var res = MakeDictionary();

        UiTheme.ApplyTranslucentSurfaces(res);

        Assert.Equal(0xFF, Assert.IsType<SolidColorBrush>(res["PopupBrush"]).Color.A);
        // 文字画刷根本不在名单里
        Assert.Equal(0xFF, Assert.IsType<SolidColorBrush>(res["TxtBrush"]).Color.A);
    }
}
