using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 原厂 LED 注册表值的编解码（<c>OemLedFormat</c>）。
///
/// 这些断言护的是一个很贵的事故：**段顺序错一位**，原厂 daemon 下次启动就会把
/// 键盘染成 Logo 的颜色（或者把那条灯带留成旧红），而且只在那时候才看得见。
/// 5 段 = LOGO / TRUNK / KB1..3，每段 <c>{dt3d:X2}{RRGGBB}</c> —— 反编译
/// <c>MY_DATA_LED_GROUP.str_format</c> 与本机实测双向对齐过。
/// </summary>
public class OemLedFormatTests
{
    [Theory]
    [InlineData("office", 0, 1, "10FF0000;1000FF00;100000FF")]
    [InlineData("game", 1, 6, "61FF0080;61FF0080;61FF0080")]
    [InlineData("custom", 1, 1, "1100FFFF;1100FFFF;1100FFFF")]
    [InlineData("beast", 2, 1, "12FF0000;12FF0000;12FF0000")]
    public void ResetUsesOemKeyboardSlots(string mode, int level, int effect, string slots)
    {
        var p = OemLedFormat.ResetProfile("quanta-nl5", mode, [3, 5, 4]);
        Assert.NotNull(p);
        Assert.Equal(level, p.Level);
        Assert.Equal(effect, p.Effect);
        Assert.Equal(new[] { 5, 4, 3 }, p.Zones.Select(z => z.Addr));
        Assert.EndsWith(";" + slots, OemLedFormat.Build(null, p));
    }

    [Fact]
    public void ResetLeavesOtherLayoutsAndUnknownModesAlone()
    {
        Assert.Null(OemLedFormat.ResetProfile("other", "game", [5, 4, 3]));
        Assert.Null(OemLedFormat.ResetProfile("quanta-nl5", "office", [3]));
        Assert.Null(OemLedFormat.ResetProfile("quanta-nl5", "office", [5, 4, 4]));
        Assert.Null(OemLedFormat.ResetProfile("quanta-nl5", "unknown", [5, 4, 3]));
    }

    private static BacklightProfile Profile(int level, int effect, params (int Addr, int[] Rgb)[] zones)
        => new(level, effect, zones);

    [Fact]
    public void Build_把键盘三段写进段3到段5_整条灯带跟主色()
    {
        var p = Profile(2, 1, (5, [0, 255, 255]), (4, [0, 255, 255]), (3, [0, 255, 255]));
        var s = OemLedFormat.Build("12ff0000;12ff0000;12ff0000;12ff0000;12ff0000", p);

        Assert.Equal("12ff0000;1200FFFF;1200FFFF;1200FFFF;1200FFFF", s);
    }

    /// <summary>
    /// 键盘没有分区的机型（ZERO NLZE）：段 1 = LOGO、段 2 = TRUNK（尾灯），键盘三段原样不动。
    /// EC 读不回灯色，原厂这套 5 段值是唯一能知道"这两颗灯现在什么颜色"的地方。
    /// </summary>
    [Fact]
    public void Build_没有分区时只写LOGO与尾灯两段()
    {
        var p = new BacklightProfile(1, 6, [], [255, 0, 0], [0, 0, 255]);
        var s = OemLedFormat.Build("1100FFFF;1100FFFF;1100FFFF;1100FFFF;1100FFFF", p).Split(';');

        Assert.Equal("61FF0000", s[0]);          // LOGO：dt3d = effect 6 / level 1
        Assert.Equal("610000FF", s[1]);          // TRUNK（尾灯）
        Assert.Equal("1100FFFF", s[2]);          // 键盘三段不动
        Assert.Equal("1100FFFF", s[4]);
    }

    [Fact]
    public void LightsOf_读出两路灯的颜色与档位灯效()
    {
        var (logo, tail, level, effect) = OemLedFormat.LightsOf(
            "61FF0000;610000FF;1100FFFF;1100FFFF;1100FFFF");

        Assert.Equal([255, 0, 0], logo ?? []);
        Assert.Equal([0, 0, 255], tail ?? []);
        Assert.Equal(1, level);
        Assert.Equal(6, effect);

        // 全 0 段 = 原厂没设过
        var empty = OemLedFormat.LightsOf("00000000;00000000;1100FFFF;1100FFFF;1100FFFF");
        Assert.Null(empty.Logo);
        Assert.Null(empty.Tail);
    }

    [Fact]
    public void Build_分区异色时按地址降序对应段3到段5()
    {
        var p = Profile(2, 1, (3, [255, 0, 0]), (5, [0, 255, 0]), (4, [0, 0, 255]));
        var s = OemLedFormat.Build(null, p).Split(';');

        Assert.Equal("1200FF00", s[2]);   // addr 5 = 默认 A 区
        Assert.Equal("120000FF", s[3]);   // addr 4
        Assert.Equal("12FF0000", s[4]);   // addr 3
    }

    [Fact]
    public void Build_单区机型三段重复同一个颜色()
    {
        var s = OemLedFormat.Build(null, Profile(1, 1, (6, [255, 255, 255]))).Split(';');

        Assert.Equal(5, s.Length);
        Assert.All(s[1..], seg => Assert.Equal("11FFFFFF", seg));   // TRUNK 也跟主色
        Assert.Equal("1100FFFF", s[0]);                             // LOGO 段保留兜底青色
    }

    [Fact]
    public void Build_没有Logo色时保留原厂Logo段_但有Logo色就覆盖()
    {
        var noLogo = OemLedFormat.Build("12ff0000;12ff0000;12ff0000;12ff0000;12ff0000",
            Profile(2, 1, (5, [0, 255, 255]), (4, [0, 255, 255]), (3, [0, 255, 255])));
        Assert.Equal("12ff0000", noLogo.Split(';')[0]);

        var withLogo = Profile(2, 1, (5, [0, 255, 255]), (4, [0, 255, 255]), (3, [0, 255, 255])) with
        {
            Logo = [255, 128, 0],
        };
        Assert.Equal("12FF8000", OemLedFormat.Build(null, withLogo).Split(';')[0]);
    }

    /// <summary>
    /// 声明了尾灯的机型：段 2 = **尾灯自己的颜色与灯效**，绝不跟键盘主色走 ——
    /// 以前一律写主色，等于"改键盘，尾灯跟着变色"（2026-12-04 报的 bug）。
    /// </summary>
    [Fact]
    public void Build_有尾灯时段2用尾灯自己的颜色与灯效()
    {
        var p = new BacklightProfile(2, 1,
            [(5, [0, 255, 255]), (4, [0, 255, 255]), (3, [0, 255, 255])],
            [255, 0, 0], [0, 0, 255], LogoEffect: 1, TailEffect: 3);

        var s = OemLedFormat.Build("12000000;12000000;12000000;12000000;12000000", p).Split(';');

        Assert.Equal("12FF0000", s[0]);   // LOGO：自己的颜色 + 自己的灯效（常亮 / 高亮）
        Assert.Equal("320000FF", s[1]);   // TRUNK/尾灯：自己的灯效 3（呼吸），不是键盘的青色
        Assert.Equal("1200FFFF", s[2]);   // 键盘三段仍按键盘那一档的灯效

        // 尾灯没单独设过灯效 ⇒ 退回键盘那一档（老配置行为不变）
        var fallback = OemLedFormat.Build(null, p with { TailEffect = null }).Split(';');
        Assert.Equal("120000FF", fallback[1]);
    }

    /// <summary>
    /// 每颗灯自己的亮度档逐段拼进 dt3d：键盘用键盘那一档，Logo / 尾灯用自己的；
    /// 没单独设过才退回键盘那一档。
    /// </summary>
    [Fact]
    public void Build_每段用各自的亮度档()
    {
        var p = new BacklightProfile(2, 1,
            [(5, [0, 255, 255]), (4, [0, 255, 255]), (3, [0, 255, 255])],
            [255, 0, 0], [0, 0, 255], LogoEffect: 1, TailEffect: 3, LogoLevel: 1, TailLevel: 0);

        var s = OemLedFormat.Build(null, p).Split(';');

        Assert.Equal("11FF0000", s[0]);   // LOGO：灯效 1 / 自己的亮度 1
        Assert.Equal("300000FF", s[1]);   // 尾灯：灯效 3 / 自己的亮度 0
        Assert.Equal("1200FFFF", s[2]);   // 键盘：亮度 2

        // 尾灯没单独设过亮度 ⇒ 跟键盘那一档（2）
        var fallback = OemLedFormat.Build(null, p with { TailLevel = null }).Split(';');
        Assert.Equal("320000FF", fallback[1]);
    }

    [Fact]
    public void Build_值比五段短或为空时补原厂默认白()
    {
        var s = OemLedFormat.Build("1100FFFF",
            Profile(2, 1, (5, [0, 255, 255]), (4, [0, 255, 255]), (3, [0, 255, 255]))).Split(';');

        Assert.Equal(5, s.Length);
        Assert.Equal("1100FFFF", s[0]);
    }

    [Fact]
    public void Parse_读回本机那串青色的狂暴档()
    {
        var p = OemLedFormat.Parse("12ff0000;12ff0000;1200FFFF;1200FFFF;1200FFFF", [5, 4, 3]);

        Assert.NotNull(p);
        Assert.Equal(2, p!.Level);          // 0x12 的低 4 位
        Assert.Equal(1, p.Effect);          // 0x12 的高 4 位
        Assert.Equal([5, 4, 3], p.Zones.Select(z => z.Addr).ToArray());
        Assert.All(p.Zones, z => Assert.Equal([0, 255, 255], z.Rgb));
    }

    [Fact]
    public void Parse_段为0的跳过_一条都解不出就返回null()
    {
        Assert.Null(OemLedFormat.Parse("12ff0000;12ff0000;00000000;00000000;00000000", [5, 4, 3]));
        Assert.Null(OemLedFormat.Parse("NULL", [5, 4, 3]));
        Assert.Null(OemLedFormat.Parse(null, [5, 4, 3]));
        Assert.Null(OemLedFormat.Parse("12ff0000;12ff0000;1200FFFF", []));
    }

    [Fact]
    public void Parse_按maxZones裁分区数()
    {
        var p = OemLedFormat.Parse("12ff0000;12ff0000;1200FFFF;12FF0000;120000FF", [5, 4, 3], maxZones: 2);

        Assert.NotNull(p);
        Assert.Equal(2, p!.Zones.Length);
        Assert.Equal(5, p.Zones[0].Addr);
    }

    [Fact]
    public void Build与Parse往返一致()
    {
        var p = Profile(1, 3, (5, [10, 20, 30]), (4, [40, 50, 60]), (3, [70, 80, 90]));
        var back = OemLedFormat.Parse(OemLedFormat.Build(null, p), [5, 4, 3]);

        Assert.NotNull(back);
        Assert.Equal(p.Level, back!.Level);
        Assert.Equal(p.Effect, back.Effect);
        Assert.Equal(p.Zones.Select(z => (z.Addr, z.Rgb[0], z.Rgb[1], z.Rgb[2])),
                     back.Zones.Select(z => (z.Addr, z.Rgb[0], z.Rgb[1], z.Rgb[2])));
    }
}
