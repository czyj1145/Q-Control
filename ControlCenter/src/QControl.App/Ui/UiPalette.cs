using System.Windows;
using System.Windows.Media;

namespace QControl.App.Ui;

/// <summary>
/// WPF 侧的颜色令牌 —— **全站唯一的一套色号**。
///
/// 为什么不在 XAML 里散写颜色：双主题（暗/亮）需要一处改、全局跟着走。这里只做一件事：
/// 把色号翻成 Brush，键名与 CSS 变量同名（AccBrush ↔ --acc）。
///
/// ⚠️ 浅色主题那三档（Dim / Line / Panel2）是全局可读性的根，别自己调浅：
///    Dim 7.4:1、Line 1.34→加深、Panel2 要与卡片渐变末端拉开。
/// ⚠️ 卡片底色不是纯色而是**渐变**（--panel → #11151d / #e9eef7），所以 CardBrush
///    必须是 LinearGradientBrush；WPF 的 Border 只在 BorderBrush 上用画刷，Background 同样吃渐变。
/// </summary>
internal sealed record UiPalette
{
    public required Color Bg { get; init; }
    public required Color BgBottom { get; init; }
    public required Color Panel { get; init; }
    public required Color Panel2 { get; init; }
    public required Color CardBottom { get; init; }
    public required Color Line { get; init; }
    public required Color Txt { get; init; }
    public required Color Dim { get; init; }
    public required Color Acc { get; init; }
    public required Color Acc2 { get; init; }
    public required Color Ok { get; init; }

    public required Color Ok2 { get; init; }

    public required Color Warn { get; init; }
    public required Color Hot { get; init; }
    public required Color Rail { get; init; }
    public required Color Topbar { get; init; }
    public required Color RingTrack { get; init; }

    /// <summary>卡片悬停时的描边（CSS: .card:hover border-color #2f3949 / #b7c4da）。</summary>
    public required Color LineHover { get; init; }

    /// <summary>
    /// 滑块（input[type=range]）空轨的颜色。
    ///
    /// ⚠️ **不能复用 <see cref="RingTrack"/>**：
    ///    RingTrack 的暗色 #222a38 是给环形仪表内圈衬底用的，而滑块的底是 Panel2 #1b2130 ——
    ///    两者几乎同色，4px 的轨道在面板里完全看不出来，只剩一颗孤立的小圆点，
    ///    用户以为"滑块没了"。暗色取 #2f3949（比 Panel2 亮两档），浅色 #cbd5e5。
    /// </summary>
    public required Color SliderTrack { get; init; }

    /// <summary>侧栏选中项的淡蓝底（CSS: rgba(77,214,255,.10) / rgba(15,134,204,.12)）。</summary>
    public required Color NavOnFill { get; init; }

    /// <summary>侧栏选中项的描边（CSS: rgba(77,214,255,.22) / rgba(15,134,204,.30)）。</summary>
    public required Color NavOnBorder { get; init; }

    /// <summary>
    /// 选中态按钮的渐变（CSS: <c>button.on</c> 的 <c>linear-gradient(135deg,--acc,--acc2)</c>）。
    /// ⚠️ 浅色主题**不是**把 --acc/--acc2 直接拿来用：CSS 那边另给了 #0c74b2→#5c36e2，
    ///    因为深蓝紫压白字才够对比（浅色下 --acc 是 #0f86cc，配白字只有 2.9:1）。
    /// </summary>
    public required Color AccGradStart { get; init; }
    public required Color AccGradEnd { get; init; }

    /// <summary>选中态按钮上的文字色（暗色近黑 / 浅色纯白，见 <see cref="AccGradStart"/> 的注释）。</summary>
    public required Color OnAccText { get; init; }

    public static readonly UiPalette Dark = new()
    {
        Bg = C("#0b0d12"),
        BgBottom = C("#0a0c10"),
        // 下面这 5 个与托盘自绘菜单共用，色号钉在 ThemeHex（那里不含 WPF 类型）
        Panel = C(ThemeHex.DarkPanel),
        Panel2 = C("#1b2130"),
        CardBottom = C(ThemeHex.DarkCardBottom),
        Line = C(ThemeHex.DarkLine),
        Txt = C(ThemeHex.DarkTxt),
        Dim = C("#afbbcf"),
        Acc = C(ThemeHex.DarkAcc),
        Acc2 = C("#7c5cff"),
        Ok = C("#39d98a"),
        Ok2 = C("#2dd4bf"),
        Warn = C("#ffb547"),
        Hot = C("#ff5c6c"),
        Rail = C("#0d1017"),
        Topbar = C("#0f121a"),
        RingTrack = C("#222a38"),
        SliderTrack = C("#2f3949"),
        LineHover = C("#2f3949"),
        NavOnFill = A(77, 214, 255, 0x1a),
        NavOnBorder = A(77, 214, 255, 0x38),
        AccGradStart = C("#4dd6ff"),
        AccGradEnd = C("#7c5cff"),
        OnAccText = C("#0b0d12"),
    };

    public static readonly UiPalette Light = new()
    {
        // ⚠️ 2026-11-28 浅色整体降亮（用户报「白天模式太亮太白」）：
        //    窗口底 #eef1f7→#dce2ee、卡片 #ffffff→#f4f7fc、顶栏/侧栏一起压下来。
        //    Line 同时从 #ccd5e4 加深到 #bfc8d9 —— 底色压深后原来的描边在 Panel2 上只剩 1.3:1，
        //    不跟着加深就整块变"没边框"。
        Bg = C("#dce2ee"),
        BgBottom = C("#d1d9e7"),
        Panel = C(ThemeHex.LightPanel),
        Panel2 = C("#e3e9f3"),
        CardBottom = C(ThemeHex.LightCardBottom),
        Line = C(ThemeHex.LightLine),
        Txt = C(ThemeHex.LightTxt),
        // 浅色 Txt 取 #3b4553（比 #4b5566 再深一档）：
        // 7.4:1 虽然过了 AA 小字线，但 11px 常规字重的细笔画压在白/淡灰底上，
        // 视觉重量仍然只有"灰雾" —— 加深到 8.7:1（#f4f7fc 卡片底）才"立得住"。
        // ⚠️ Dim 也是浅色下所有次要文字的色号，ChartCanvas 的轴标签同取这一个值。
        Dim = C("#3b4553"),
        Acc = C(ThemeHex.LightAcc),
        Acc2 = C("#6a45f0"),
        Ok = C("#12a05c"),
        Ok2 = C("#0f8f86"),
        Warn = C("#b0700a"),
        Hot = C("#d63a4c"),
        Rail = C("#edf1f8"),
        Topbar = C("#f0f4fa"),
        RingTrack = C("#cbd5e5"),
        // ⚠️ 2026-11-28 再压一档：底色从 #eef2f9 降到 Panel #f4f7fc / Panel2 #e3e9f3 之后，
        //    原来的 #cbd5e5 空轨几乎和面板糊在一起（截图上只剩一颗孤立圆点），改 #b8c3d5。
        SliderTrack = C("#b8c3d5"),
        LineHover = C("#a6b4c9"),
        NavOnFill = A(15, 134, 204, 0x1f),
        NavOnBorder = A(15, 134, 204, 0x4d),
        AccGradStart = C("#0c74b2"),
        AccGradEnd = C("#5c36e2"),
        OnAccText = C("#ffffff"),
    };

    // 文字、实色按钮和三组数据系列分别取色，避免亮色按钮在白底上直接充当文字色。
    internal sealed record Scheme(string Ink,string Fill,string Secondary,string Chart,string Detail,
        string Canvas,string Panel,string Tile,string Sidebar,string Header,string Edge,string Text,string Muted);
    // 夜间用明度区分背景、卡片和控件，主题色仅用于交互和数据。
    private static Scheme NightScheme(string primary, string secondary, string chart, string detail) =>
        new(primary, primary, secondary, chart, detail,
            "#101114", "#202226", "#2B2E34", "#191B1F", "#17191D", "#393D45", "#F0F2F5", "#B2B8C2");

    internal sealed record AccentPreset(string Key,string Label,Scheme? Day = null,Scheme? Night = null);
    internal static readonly AccentPreset[] Presets =
    [
        new("default","默认蓝"),
        new("crimson","朱砂红",
            new("#AE2634","#C5323F","#93445F","#34629C","#7851A5",
                "#F6F2F2","#FFFFFF","#F5EAEB","#FFFBFB","#F6F2F2","#E3D5D7","#302329","#624E55"),
            NightScheme("#FF5147","#FF8370","#83BBFF","#C3A5FF")),
        new("sunset","落日橙",
            new("#AC400B","#BD460F","#96305E","#23627B","#6A4594",
                "#F3EFEC","#FFFEFC","#F3EAE5","#FCF9F6","#F3EFEC","#DDD3CD","#33282A","#604F4B"),
            NightScheme("#FFAB62","#FF86AE","#6FD5DE","#C4A1FF")),
        new("endfield","信标黄",
            new("#805900","#FFEA00","#126B79","#B34813","#505C72",
                "#ECEEED","#FDFDFC","#E9EDEE","#FAFBF9","#ECEEED","#CFD5D6","#202528","#485158"),
            NightScheme("#FFEA00","#64DFE4","#FF9559","#ACBBDD")),
        new("mint","薄荷绿",
            new("#006F59","#00765F","#315AA8","#945117","#944269",
                "#EAF1EF","#FBFEFD","#E4EFEC","#F7FBFA","#EAF1EF","#C9D9D6","#172E30","#415859"),
            NightScheme("#58E6AE","#82B6FF","#FFCB70","#FFA0C5")),
        new("nebula","星云紫",
            new("#6738AE","#7042BD","#006F86","#AB3674","#3E55B1",
                "#EFEEF5","#FDFCFF","#ECEAF5","#F9F8FD","#EFEEF5","#D6D2E4","#27243B","#534F68"),
            NightScheme("#C9A7FF","#53DFF2","#FF8ACF","#9EAFFF")),
        new("graphite","黑白调",
            new("#2C2F34","#2C2F34","#525B69","#3466AA","#B74868",
                "#F4F6F9","#FFFFFF","#F6F8FA","#FFFFFF","#F4F6F9","#E3E9F0","#192638","#526177"),
            new("#F4F6F9","#F4F6F9","#CED4DD","#90B8F5","#F29BB4",
                "#1C1F24","#2C2F34","#393E46","#24272C","#24272C","#464C56","#F4F6F9","#C5CDDA"))
    ];

    private bool NightPreset { get; init; }
    internal bool Graphite { get; init; }
    private Color? AccentFill { get; init; }
    private Color? Chart { get; init; }
    private Color? Detail { get; init; }

    /// <summary>主强调色（实心按钮/色块用的那一个，不是压过对比度的文字色）。</summary>
    internal Color AccentColor => AccentFill ?? Acc;

    internal UiPalette WithAccent(AccentPreset preset) => WithAccent(preset.Key);

    /// <summary>按主题色 token（预设 key 或 <c>#RRGGBB</c>）派生整套画笔；default 返回自身。</summary>
    internal UiPalette WithAccent(string accent)
    {
        var key = AccentSpec.Normalize(accent);
        var scheme = AccentSpec.Scheme(key, this == Light);
        if (scheme == null) return this;
        var primary = C(scheme.Ink);
        var fill = C(scheme.Fill);
        var secondary = C(scheme.Secondary);
        var edge = C(scheme.Edge);
        var canvas = C(scheme.Canvas);
        var panel = C(scheme.Panel);
        var tile = C(scheme.Tile);
        var yellow = key == "endfield";
        var mono = key == "graphite";
        var custom = AccentSpec.IsCustom(key);
        var onAcc = custom ? C(AccentSpec.ReadableInk(Rgb.Hex(scheme.Fill), Rgb.Hex(scheme.Secondary)))
                           : mono && this == Dark ? Colors.Black : yellow ? C("#201F14") : OnAccText;
        return this with
        {
            Acc = primary, Acc2 = secondary, Chart = C(scheme.Chart), Detail = C(scheme.Detail),
            Graphite = mono,
            NightPreset = this == Dark, AccentFill = fill, OnAccText = onAcc,
            AccGradStart = fill, AccGradEnd = mono ? fill : yellow ? C("#FFC800") : secondary,
            Bg = canvas, BgBottom = mono ? canvas : this == Dark ? C("#0C0D10") : Blend(Txt,canvas,.015),
            Panel = panel, CardBottom = mono ? panel : this == Dark ? C("#1B1D21") : Blend(tile,panel,.4), Panel2 = tile,
            Rail = C(scheme.Sidebar), Topbar = C(scheme.Header),
            Txt = C(scheme.Text), Dim = C(scheme.Muted),
            Line = edge, LineHover = Blend(primary,edge,this == Dark ? .42 : .28),
            RingTrack = mono ? Blend(primary, edge, .09) : edge,
            SliderTrack = Blend(C(scheme.Muted), edge, mono ? .34 : .22),
            NavOnFill = WithAlpha(fill,NavOnFill.A), NavOnBorder = WithAlpha(primary,NavOnBorder.A)
        };
    }

    public void Apply(ResourceDictionary res)
    {
        res["BgBrush"] = Solid(Bg);
        res["BgGradBrush"] = new LinearGradientBrush(Bg, BgBottom, 90);
        res["PanelBrush"] = Solid(Panel);
        // 浮层专用底色（ToolTip / 模态确认框 / 下拉菜单）：背景图模式下大面积表面会压成
        // 半透明让照片透出来，但浮层叠在页面文字上，半透明就没法读了，永远保持不透明。
        res["PopupBrush"] = Solid(Panel);
        res["DisabledVeilBrush"] = Solid(WithAlpha(Blend(Colors.Gray, Panel, .20), 0x78));
        res["Panel2Brush"] = Solid(Panel2);
        res["CardBrush"] = new LinearGradientBrush(Panel, CardBottom, 90);
        res["LineBrush"] = Solid(Line);
        res["LineHoverBrush"] = Solid(LineHover);
        res["TxtBrush"] = Solid(Txt);
        res["DimBrush"] = Solid(Dim);
        res["AccBrush"] = Solid(Acc);
        res["AccentFillBrush"] = Solid(AccentFill ?? Acc);
        res["Acc2Brush"] = Solid(Acc2);
        // 新版按 HTML 的 color-mix 配比强调紫色读数和图表标记。
        static Color Mix(Color a, Color b, double weight)
        {
            byte Blend(byte x,byte y) => (byte)Math.Round(x*(1-weight) + y*weight);
            return Color.FromRgb(Blend(a.R,b.R),Blend(a.G,b.G),Blend(a.B,b.B));
        }
        var violet = this == Dark ? Mix(Acc2,Txt,.27) : Acc2;
        if (Graphite) violet = C(NightPreset ? "#C2AEF5" : "#7056A6");
        res["CpuMeterBrush"] = Solid(Graphite ? Detail ?? Acc : Acc);
        res["GpuMeterBrush"] = Solid(Graphite ? Chart ?? violet : violet);
        res["CpuFanBarBrush"] = Graphite ? res["CpuMeterBrush"] : Solid(Ok2);
        res["CpuFanTextBrush"] = Graphite ? res["CpuMeterBrush"] : Solid(Txt);
        res["GpuFanTextBrush"] = Graphite ? res["GpuMeterBrush"] : Solid(Txt);
        res["ConsoleViolet"] = Solid(violet);
        res["ConsoleVioletSoftBrush"] = Solid(WithAlpha(violet, 0x1e));
        res["Ok2SoftBrush"] = Solid(WithAlpha(Ok2, 0x1e));
        res["ConsoleSky"] = Solid(Chart ?? Mix(Acc,violet,.30));
        res["ConsoleRose"] = Solid(Detail ?? Mix(Hot,violet,.26));
        res["ShortcutTint"] = Chart.HasValue && !NightPreset ? .035d : 0d;
        res["ConsoleTrack"] = Solid(this == Dark ? C("#39465c") : SliderTrack);
        res["OkBrush"] = Solid(Ok);
        res["Ok2Brush"] = Solid(Ok2);
        // 成功态徽章的淡底（更新完成卡片）：跟 WarnSoftBrush 同一个透明度口径。
        res["OkSoftBrush"] = Solid(WithAlpha(Ok, 0x1e));
        res["WarnBrush"] = Solid(Warn);
        // 警告块的淡底（确认框里的「未适配机型」那一段）：1px 描边 + 8% 填充太重，
        // 只铺底色、把描边留给左侧那根 3px 竖条。
        res["WarnSoftBrush"] = Solid(WithAlpha(Warn, 0x1e));
        res["HotBrush"] = Solid(Hot);
        res["RailBrush"] = Solid(Rail);
        res["TopbarBrush"] = Solid(Topbar);
        res["RingTrackBrush"] = Solid(RingTrack);
        res["SliderTrackBrush"] = Solid(SliderTrack);
        res["NavOnFillBrush"] = Solid(NavOnFill);
        res["NavOnBorderBrush"] = Solid(NavOnBorder);
        res["NavHoverBrush"] = Solid(Blend(Txt, Bg, 0.045));
        res["AccSoftBrush"] = Solid(WithAlpha(AccentFill ?? Acc, AccentFill == null || NightPreset ? (byte)0x1a : (byte)0x20));
        // 紫调淡底：散热页「编辑中」那一档的底（CSS: rgba(124,92,255,.11)）
        res["Acc2SoftBrush"] = Solid(WithAlpha(Acc2, 0x1c));
        res["HotSoftBrush"] = Solid(WithAlpha(Hot, 0x24));
        res["AccGradBrush"] = new LinearGradientBrush(AccGradStart, AccGradEnd, 45);   // 135deg
        res["OnAccFgBrush"] = Solid(OnAccText);

        // 少数地方要的是 **Color** 不是 Brush（渐变 Stop、圆角条的描边）。
        // XAML 里 Color 属性的默认值类型是 Color，喂 Brush 会当场类型转换失败。
        res["AccColor"] = Acc;
        res["Acc2Color"] = Acc2;
        res["TxtColor"] = Txt;
        res["DimColor"] = Dim;
        res["LineColor"] = Line;
        res["PanelColor"] = Panel;
        res["BgColor"] = Bg;
        res["OnAccColor"] = OnAccText;
    }

    // ---------------------------------------------------------------- 小工具

    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex)!;

    private static Color A(byte r, byte g, byte b, byte a) => Color.FromArgb(a, r, g, b);

    private static Color WithAlpha(Color c, byte a) => Color.FromArgb(a, c.R, c.G, c.B);

    /// <summary>按比例把 <paramref name="over"/> 叠在 <paramref name="under"/> 上（模拟 CSS 的半透明填充）。</summary>
    private static Color Blend(Color over, Color under, double ratio)
    {
        byte Mix(byte o, byte u) => (byte)Math.Round(u + (o - u) * ratio);
        return Color.FromRgb(Mix(over.R, under.R), Mix(over.G, under.G), Mix(over.B, under.B));
    }

    private static SolidColorBrush Solid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }
}
