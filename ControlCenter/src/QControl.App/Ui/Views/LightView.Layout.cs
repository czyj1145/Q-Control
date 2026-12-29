using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using QControl.App.Http.Contract;
using QControl.App.Ui.Controls;
using QControl.Core.Devices;
using QControl.Core.Lights;
using ShapePath = System.Windows.Shapes.Path;

namespace QControl.App.Ui.Views;

public partial class LightView
{
    // ================================================================ 构建


    private void BuildTabs()
    {
        // 键盘没有分区的机型：tab 就是那两颗灯（选谁左边看谁 —— 见 LightPreview）
        if (_lighting.BrightnessOnly)
        {
            AddExtraLightTabs();
            return;
        }

        var addrs = _lighting.Zones;
        var names = ZoneNames(addrs.Length);
        for (var i = 0; i < addrs.Length; i++)
        {
            var tab = new CardButton
            {
                Content = names.Length == 3
                    ? Loc.T(new[] { "左区","中区","右区" }[i]) : names[i],
                Style = (Style)FindResource("KbTab"),
                // EC 地址写进提示：排障时一眼能对上抓包。
                // 非三区时再补一句"位置是示意"—— 原厂只给了地址，没给物理位置，
                // 图上按色彩数均分画，别让人以为那是标定过的分区边界。
                ToolTip = Loc.T("EC 地址 ") + addrs[i]
                          + (addrs.Length != 3 ? Loc.T("（示意图按色彩数均分，不是实测分区位置）") : ""),
                Tag = i,
            };
            tab.Click += Tab_Click;
            _tabs.Add(tab);
            TabsHost.Children.Add(tab);
        }

        // 三区 + Logo + 尾灯共用同一排 tab
        AddExtraLightTabs();
    }

    /// <summary>
    /// 分区 tab 之后追加 Logo / 尾灯两颗（2026-12-03 用户要求："背光显示三分区加 logo 灯与尾灯"）。
    /// 它们不进 `caps.kb_zones` / 分区表 —— 只是同一排 tab 上的另外两个编辑目标。
    /// </summary>
    private void AddExtraLightTabs()
    {
        foreach (var (name, addr) in _lighting.Extras.OrderBy(kv => kv.Key == "logo" ? 0 : 1))
        {
            var tab = new CardButton
            {
                Content = name == "logo" ? "LOGO" : Loc.T("尾灯"),
                Style = (Style)FindResource("KbTab"),
                ToolTip = (name == "logo" ? Loc.T("Logo 灯") : Loc.T("尾灯")) + Loc.T("（EC 地址 ") + addr + Loc.T("，独立灯珠，不计入键盘分区）"),
                Tag = name,
            };
            tab.Click += Tab_Click;
            _extraTabs[name] = tab;
            TabsHost.Children.Add(tab);
        }
        {
            foreach (var tab in TabsHost.Children.OfType<CardButton>())
            {
                tab.HorizontalContentAlignment = HorizontalAlignment.Center;
                tab.MinWidth = 68;
                tab.Height = 36;
                tab.FontSize = 14;
                tab.Padding = new Thickness(10,4,10,4);
                tab.Margin = new Thickness(0,0,7,0);
                var mark = new System.Windows.Shapes.Rectangle { Width=7,Height=7,Margin=new Thickness(0,0,6,0) };
                mark.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
                    tab.Tag is int n ? n switch { 0=>"AccBrush",1=>"ConsoleSky",_=>"ConsoleViolet" } : "AccBrush");
                tab.Content = ConsoleLayout.Inline(mark,new TextBlock { Text=tab.Content?.ToString() });
            }
        }
    }

    /// <summary>tab 名字。三区沿用 A/B/C（本机标定），其它数量按字母顺延。</summary>
    private static string[] ZoneNames(int count)
        => count <= 1
            ? [Loc.T("键盘")]
            : Enumerable.Range(0, count).Select(i => Loc.T("键盘") + (char)('A' + i) + Loc.T("区")).ToArray();

    private void BuildEffects()
    {
        // 机型声明"一种灯效都没有"（`ec.kb_effects: []`）⇒ 整排收掉，不留一颗假按钮
        if (_effects.Length == 0)
        {
            EffHost.Visibility = Visibility.Collapsed;
            return;
        }

        // 三种灯效时要"左中右"均分，但**按钮不能变大**（用户 2026-12-03）：
        // 用 12 列、每颗占 3 列、起点 0 / 4 / 8 ⇒ 每颗仍是整行的 1/4（与四码时一样宽），
        // 左右间隔也均等。四码时退回原来的 4 列各占 1 列。
        EffHost.ColumnDefinitions.Clear();
        for (var i = 0; i < (4); i++)
            EffHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        {
            // 用星号列随面板缩放，按语言给较长的灯效名称留出空间。
            EffHost.MaxWidth = 404;
            EffHost.HorizontalAlignment = HorizontalAlignment.Left;
            EffHost.SetBinding(WidthProperty,new System.Windows.Data.Binding("ActualWidth")
                { RelativeSource = new System.Windows.Data.RelativeSource(System.Windows.Data.RelativeSourceMode.FindAncestor,typeof(StackPanel),1) });
            int[] widths = Loc.IsEnglish ? [93,115,106,90] : [87,87,115,115];
            for (int i=0;i<widths.Length;i++)
                EffHost.ColumnDefinitions[i].Width = new GridLength(widths[i],GridUnitType.Star);
        }
        for (var index = 0; index < _effects.Length; index++)
        {
            var (code, name, icon) = _effects[index];
            var stack = new StackPanel { Orientation = Orientation.Vertical };
            stack.Children.Add(new ShapePath
            {
                Data = icon,
                Style = (Style)FindResource("KbEffIcon"),
            });
            stack.Children.Add(new TextBlock
            {
                Text = name,
                Style = (Style)FindResource("KbEffText"),
            });

            {
                stack.Orientation = Orientation.Horizontal;
                var glyph = (ShapePath)stack.Children[0];
                glyph.Width = glyph.Height = 17;
                ((TextBlock)stack.Children[1]).Margin = new Thickness(5,1,0,1);
            }
            var button = new CardButton
            {
                Content = stack,
                Style = (Style)FindResource("KbEff"),
                ToolTip = $"{name}（EC {code}）",
                Tag = code,
            };
            button.MinHeight = 36;
            button.Click += Effect_Click;
            _effButtons[code] = button;
            EffHost.Children.Add(button);
        }

        // 最后一颗不要再留右边距，否则整排看起来右缩了 8px
        if (EffHost.Children.Count > 0)
            ((FrameworkElement)EffHost.Children[^1]).Margin = new Thickness(0);

        LayoutEffects();
    }

    /// <summary>
    /// 灯效按钮的排布：键盘上有四码；**独立灯珠（Logo / 尾灯）没有流光溢彩**，那一颗收掉。
    /// 用 12 列固定网格：四颗各占 3 列（0/3/6/9），三颗各占 3 列（0/4/8）——
    /// 按钮宽度始终是整行的 1/4；三颗的中心落在 1/6 / 1/2 / 5/6（三个等分的正中）。
    /// </summary>
    private bool? _lastShowFlow;
    private void LayoutEffects()
    {
        var showFlow = _activeExtra is null && !_syncAll;
        if (_lastShowFlow == showFlow) return;
        _lastShowFlow = showFlow;
        var visible = _effects.Where(e => showFlow || e.Code != BacklightModes.EffectAmbilight).ToArray();

        foreach (var (code, _, _) in _effects)
        {
            var button = _effButtons[code];
            var slot = Array.FindIndex(visible, v => v.Code == code);
            button.Visibility = slot < 0 ? Visibility.Collapsed : Visibility.Visible;
            if (slot < 0) continue;

            {
                Grid.SetColumn(button,slot);
                button.Margin = new Thickness(0,0,slot == visible.Length-1 ? 0 : 7,0);
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
                button.Padding = new Thickness(7,4,7,4);
                if (button.Content is StackPanel stack && stack.Children[1] is TextBlock title)
                    title.FontSize = Loc.IsEnglish ? 13 : 14;
            }
        }

    }

    /// <summary>
    /// 预设纯色板：HSV 每 30° 抽一个纯色（s=v=1）再加白 —— 在色盘上描点很难正好落到"纯色"上，
    /// 这排就是给"我就要纯红 / 纯绿"用的。色值与色盘共用同一套 hsv2rgb，
    /// 所以点完色盘上的指示环会精确落在盘上对应位置。
    /// </summary>
    private void BuildPures()
    {
        (string Name, int[] Rgb)[] list =
        [
            (Loc.T("红"), FromHue(0)), (Loc.T("橙"), FromHue(30)), (Loc.T("黄"), FromHue(60)), (Loc.T("绿"), FromHue(120)),
            (Loc.T("青"), FromHue(180)), (Loc.T("蓝"), FromHue(240)), (Loc.T("紫"), FromHue(270)), (Loc.T("品红"), FromHue(300)),
            (Loc.T("白"), [255, 255, 255]),
        ];

        foreach (var (name, rgb) in list)
        {
            var button = new CardButton
            {
                Style = (Style)FindResource("ConsoleSwatch"),
                Background = Frozen(Color.FromRgb((byte)rgb[0], (byte)rgb[1], (byte)rgb[2])),
                ToolTip = name,
            };
            var color = button.Background;
            var gray = ColorWheel.Gray(rgb[0],rgb[1],rgb[2]);
            var disabled = Frozen(Color.FromRgb(gray,gray,gray));
            button.IsEnabledChanged += (_,_) => button.Background = button.IsEnabled ? color : disabled;
            button.Click += Pure_Click;
            _pures.Add((button, rgb));
            _swatchRow.Children.Add(button);
        }
    }

    private static int[] FromHue(double hue)
    {
        var (r, g, b) = ColorMath.HsvToRgb(hue, 1, 1);
        return [r, g, b];
    }

    /// <summary>
    /// 自动熄灭下拉（真源 `presets.light`）。选项见 <see cref="AutoOffChoices"/> ——
    /// 「闲置 X 分钟」与「锁屏就熄」互斥，所以是一个下拉而不是两颗控件。
    /// </summary>
    private void BuildAutoOff()
    {
        foreach (var (code, label) in AutoOffChoices)
            AutoOffCombo.Items.Add(new ComboBoxItem { Content = label, Tag = code });
        AutoOffCombo.SelectionChanged += AutoOff_Changed;
    }

    /// <summary>
    /// 分区联动开关（原厂叫「神光同步」，跟「灯光」并排放在右栏）。
    ///
    /// 为什么不是一颗「全部同色」按钮：那是**一次性动作**，原厂那个是**持续状态** ——
    /// 用户开一次，之后调哪个区都是全体一起变，不用每换一次颜色再点一次。
    /// 所以它做成开关 + 落盘（重启后还在），「全部同色」按钮已经撤掉（联动取代了它）。
    /// 单分区机型没有"联动"这回事（自己跟自己联动），整行收掉。
    /// </summary>
    /// <summary>
    /// 顶栏那颗联动开关**跟着"现在在编辑谁"换**，不是两颗并排：
    ///
    ///   · 选键盘分区 ⇒ 只摆「分区联动」（键盘有两个以上分区才有意义）；
    ///   · 选 Logo / 尾灯 ⇒ 只摆「灯珠联动」；机器**只有一颗灯珠**时什么都不摆
    ///     （选中它也没有第二颗可以同色，摆出来就是一颗按了没用的开关）；
    ///   · 两者都不适用 ⇒ 顶栏剩「灯光 / 恢复默认」两格。
    ///
    /// 为什么按选中换而不是并排：键盘有流光溢彩、灯珠没有，两条灯路的联动语义本来不同；
    /// 同一行摆两颗，用户会以为它们是一回事（2026-12-04 明确要求按选中切换）。
    /// </summary>
    private void RenderSyncLayout()
    {
        var zones = _lighting.Zones.Length;
        var lights = _lighting.Extras.Count;
        var target = BacklightLink.VisibleSwitch(_activeExtra, zones, lights);
        var showKb = target == LinkTarget.Keyboard;
        var showLight = target == LinkTarget.ExtraLights;
        // 全同步只在同时声明且可调色的 Logo 灯 + 尾灯都在时提供（缺一颗不摆）
        var showAll = BacklightLink.ShowSyncAll(_lighting.Extras.ContainsKey("logo"),
                                                _lighting.Extras.ContainsKey("tail"));

        SecSync.Visibility = showKb ? Visibility.Visible : Visibility.Collapsed;
        SecLightSync.Visibility = showLight ? Visibility.Visible : Visibility.Collapsed;
        SecAllSync.Visibility = showAll ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Logo / 尾灯的颜色块：只有**这次判定启用**的才显示。
    ///
    /// <para>
    /// 判据不只看"档案里写了地址"：`ec.kb_extra_lights` 写在机型档案里，而档案可能是
    /// 按三风扇 SKU 升级过来的 —— 同模具的三风扇机大多数没有 Logo 灯。所以真源是
    /// `Device.ExtraLightsByProfile`（见 ExtraLightsGateTests）：**只有名字命中档案**才为真。
    /// 没有用户开关（2026-11-18 撤掉），识别不到就一个控件都不摆。
    /// </para>
    /// </summary>
    private void BuildExtraLights()
    {
        var addrs = _lighting.Extras;
        _extraSig = SigOfExtraLights(addrs);
        _extraButtons.Clear();

        LogoRow.Visibility = addrs.ContainsKey("logo") ? Visibility.Visible : Visibility.Collapsed;
        TailRow.Visibility = addrs.ContainsKey("tail") ? Visibility.Visible : Visibility.Collapsed;
        if (addrs.ContainsKey("logo")) _extraButtons["logo"] = LogoSwatch;
        if (addrs.ContainsKey("tail")) _extraButtons["tail"] = TailSwatch;

        // 色盘原来指着的那一路可能没了（换机 / 识别变了）—— 别让 `_activeExtra` 指向不存在的色块
        if (_activeExtra is not null && !addrs.ContainsKey(_activeExtra))
            _activeExtra = addrs.ContainsKey("logo") ? "logo" : addrs.ContainsKey("tail") ? "tail" : null;

        // 独立灯珠的入口已经挪到上方那排 tab（LOGO / 尾灯），这里不再摆第二套色块行
        SecExtraLights.Visibility = Visibility.Collapsed;

        // 没有键盘分区时，色盘没有"键盘区"可指 —— 默认落在第一颗独立灯珠上，
        // 否则整页的色盘 / 纯色板点了都没反应（它们都要求先有一个目标）。
        // ⚠️ 必须带 `BacklightBrightnessOnly`：构造时 `_zones` 还没读配置（LoadFromPresets
        //    在后面），光看 `_zones.Length == 0` 会给三区机型的色盘也指到 Logo 上。
        if (_lighting.BrightnessOnly && _zones.Length == 0 && _activeExtra is null && addrs.Count > 0)
            _activeExtra = addrs.ContainsKey("logo") ? "logo" : "tail";
    }

    /// <summary>
    /// 键盘**只有亮度、没有分区**的机型（机型档案 `ec.backlight_mode: "brightness"`，
    /// 例：雷神 ZERO 2023 NLZE）的版式：
    /// 收掉分区 tab、键盘示意图与「分区联动」，左栏换成一句说明。
    ///
    /// 为什么不是"画一个整键盘分区"：那台机器的键盘只有一条白光灯带，原厂控制台也只能调
    /// 三档亮度（用户 2026-12-02 确认：连单区都没有）。画一个能点能调色的键盘 =
    /// 让用户对着一个不会变的色块调色。
    /// </summary>
    private void ApplyBrightnessOnlyLayout()
    {
        if (!_lighting.BrightnessOnly) return;

        if (_lighting.Extras.Count == 0)
        {
            // 连独立灯珠都没有的机器就只剩亮度：没有可选的灯 ⇒ tab / 示意图一起收掉，
            // 只留一句话（否则左边空着一大片，像页面加载失败）。
            TabsHost.Visibility = Visibility.Collapsed;
            Wheel.Visibility = Visibility.Collapsed;
            _swatchRow.Visibility = Visibility.Collapsed;
            if (_effects.Length > 0) EffHost.Visibility = Visibility.Collapsed;
            return;
        }
        // 色块行在 BuildExtraLights 里统一收掉（tab 已经是入口）
    }

    /// <summary>
    /// 左栏示意图：画"此刻色盘在改的那颗灯"，用当前颜色点亮。
    /// 顺便管底部那句提示 —— 只有**这盏灯的颜色还没记过**时才说，
    /// 因为那时调亮度/灯效不会带上它（EC 读不回颜色，见 _extraKnown）。
    /// </summary>
    /// <summary>
    /// 键盘分区 tab 选中 => 看键盘图；LOGO / 尾灯 tab 选中 => 看那颗灯的示意图。
    /// 纯粹的"只有亮度"机型没有键盘分区，左栏固定是灯珠示意图（由 ApplyBrightnessOnlyLayout 定）。
    /// </summary>
    private void RenderMainView()
    {
        // 灯效行按当前编辑目标摆：独立灯珠没有流光溢彩。
        // 必须放在亮度机型的早退之前 —— 那类机型从构造起 _activeExtra 就指着灯珠，
        // 而 BuildEffects 时的 null 只是初始状态，后面再也没有机会重摆。
        LayoutEffects();

    }


    /// <summary>灯珠集合的指纹：只用来判断"要不要重建"，顺序无关。</summary>
    private static string SigOfExtraLights(IReadOnlyDictionary<string, int> addrs)
        => string.Join("|", addrs.Keys.OrderBy(k => k, StringComparer.Ordinal));

    /// <summary>
    /// 左栏底部那四颗模式按钮（办公 / 游戏 / 狂暴 / 自定义）：图标在上、名字在下，
    /// 名字下面一行标状态（● 当前 / ◆ 接管中）—— 原厂背光页就是这一排，2026-11-28 用户指定照排。
    ///
    /// 前三颗点谁编辑谁；第四颗是接管开关（三档同一套）。
    /// 为什么不写成"切模式时自动把本页切过去"：那样用户没法给"现在没用到的档"调色
    /// （比如想在插电时先配好办公档的配色）。chip 把"编辑目标"和"系统当前档"分开了，
    /// 前者是用户的选择，后者用 ● 标出来，两个都不会骗人。
    /// </summary>
    private void BuildModes(bool? supported = null)
    {
        // 本机连系统性能档都没有（ZERO NLZE 那种原厂只给背光的机器）⇒ 整排收掉。
        // 那四颗是"每档各一套配色"的编辑目标，机器没有档位时它们纯属虚构。
        if (!(supported ?? _lighting.HasModes))
        {
            ModeHost.Visibility = Visibility.Collapsed;
            return;
        }
        foreach (var key in BacklightModes.Keys)
        {
            var name = new TextBlock
            {
                Text = key == "custom" ? Loc.T("自定义") : Loc.T(BacklightModes.Label(key)) + Loc.T("模式"),
                Style = (Style)FindResource("KbModeText"),
            };
            var state = new TextBlock
            {
                Text = " ",
                Style = (Style)FindResource("KbModeState"),
            };

            FrameworkElement content = name;
            {
                name.Margin = new Thickness(2,0,2,0);
                name.FontSize = 14;
            }

            var chip = new CardButton
            {
                Content = content,
                // 与灯效按钮同一套外观（选中 = 渐变底 + OnAcc 字），只是被 UniformGrid 拉成等分格。
                Style = (Style)FindResource("KbEff"),
                Padding = new Thickness(9,5,9,5),
                Margin = new Thickness(0, 0, 8, 0),
                Tag = key,
            };
            {
                chip.HorizontalContentAlignment = HorizontalAlignment.Center;
                chip.Height = 36;
                chip.MinWidth = 76;
                chip.Style = (Style)FindResource("KbTab");
                chip.Margin = new Thickness(0,0,7,0);
            }
            chip.Click += ModeChip_Click;
            _modeChips[key] = new ModeChip(chip, name, state);
            ModeHost.Children.Add(chip);
        }

        if (ModeHost.Children.Count > 0)
            ((FrameworkElement)ModeHost.Children[^1]).Margin = new Thickness(0);
        ModeHost.Visibility = Visibility.Visible;
    }
}
