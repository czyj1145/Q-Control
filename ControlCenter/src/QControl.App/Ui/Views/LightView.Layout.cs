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

    /// <summary>
    /// 色盘边长跟着右栏可用宽度走（8px 一档的离散步进）。
    ///
    /// 为什么不是连续值：<see cref="ColorWheel"/> 的位图按像素尺寸重建，拖窗口时每变一像素
    /// 都要重算一次整张 HSV 位图；8px 一档既能把右栏填满，又只在跨档时重建。
    /// 为什么还要看高度：窄窗口（980×640）只按宽度算会得到一个 296 的色盘，
    /// 整页立刻多滚 132px；<see cref="RestHeight"/> 是色盘以外那几段的近似总高，
    /// 让色盘只吃"剩下的高度"。
    /// </summary>
    private void FitWheel()
    {
        var availW = Panel.ActualWidth - Panel.Padding.Left - Panel.Padding.Right - 10;
        if (availW <= 0) return;

        var availH = Panel.ActualHeight - Panel.Padding.Top - Panel.Padding.Bottom - RestHeight;
        var side = Math.Floor(Math.Clamp(Math.Min(availW, Math.Max(availH, 0)), 180, 400) / 8) * 8;
        if (Math.Abs(Wheel.Width - side) < 0.5) return;

        Wheel.Width = side;
        Wheel.Height = side;
    }

    /// <summary>
    /// 右栏里"除了色盘以外"那几段的近似总高：三格 56 + 灯效 80 + 纯色 38 + 亮度 76 + 底行 36 +
    /// 段间距 ~50。只用于给色盘留出空间，**估大一点**没关系（顶多色盘小一档），
    /// 估小了色盘会顶破面板、整页多出一条滚动条。
    ///
    /// 注：无分区机型（只有亮度 + Logo/尾灯 tab）的右栏与三区机型**行数一样**
    /// （灯珠改用 tab 选、不再占两行色块），所以这里不用分档。
    /// </summary>
    private const double RestHeight = 340;

    private void BuildTabs()
    {
        // 键盘没有分区的机型：tab 就是那两颗灯（选谁左边看谁 —— 见 LightPreview）
        if (_api.BacklightBrightnessOnly)
        {
            AddExtraLightTabs();
            return;
        }

        var addrs = _api.KbZoneAddrs;
        var names = ZoneNames(addrs.Length);
        for (var i = 0; i < addrs.Length; i++)
        {
            var tab = new CardButton
            {
                Content = names[i],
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
        foreach (var (name, addr) in _api.ExtraLightAddrs.OrderBy(kv => kv.Key == "logo" ? 0 : 1))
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
        for (var i = 0; i < 24; i++)
            EffHost.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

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

            var button = new CardButton
            {
                Content = stack,
                Style = (Style)FindResource("KbEff"),
                ToolTip = $"{name}（EC {code}）",
                Tag = code,
            };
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
    private void LayoutEffects()
    {
        var showFlow = _activeExtra is null && !_syncAll;
        var visible = _effects.Where(e => showFlow || e.Code != BacklightModes.EffectAmbilight).ToArray();

        foreach (var (code, _, _) in _effects)
        {
            var button = _effButtons[code];
            var slot = Array.FindIndex(visible, v => v.Code == code);
            button.Visibility = slot < 0 ? Visibility.Collapsed : Visibility.Visible;
            if (slot < 0) continue;

            // 24 列：按钮固定占 6 列（整行 1/4，宽度不随数量变）。
            // 三颗各占一个等分（中心 1/6、1/2、5/6）：起点 1 / 9 / 17 列；
            // 四颗放 0 / 6 / 12 / 18（中心 1/8、3/8、5/8、7/8），和老版 UniformGrid 一样。
            var starts = (int[])[0, 6, 12, 18];
            var at = visible.Length == 3 ? (int[])[1, 9, 17] : starts;
            Grid.SetColumn(button, at[Math.Min(slot, at.Length - 1)]);
            Grid.SetColumnSpan(button, 6);
            // 左右各留 4px（而不是只有右边留 8px）⇒ 按钮在格子里居中，中心线才真的对齐
            button.Margin = new Thickness(4, 0, 4, 0);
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
                Style = (Style)FindResource("KbPure"),
                Background = Frozen(Color.FromRgb((byte)rgb[0], (byte)rgb[1], (byte)rgb[2])),
                ToolTip = name,
            };
            button.Click += Pure_Click;
            _pures.Add((button, rgb));
            PuresHost.Children.Add(button);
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
        var zones = _api.KbZoneAddrs.Length;
        var lights = _api.ExtraLightAddrs.Count;
        var target = BacklightLink.VisibleSwitch(_activeExtra, zones, lights);
        var showKb = target == LinkTarget.Keyboard;
        var showLight = target == LinkTarget.ExtraLights;
        // 全同步只在同时声明且可调色的 Logo 灯 + 尾灯都在时提供（缺一颗不摆）
        var showAll = BacklightLink.ShowSyncAll(_api.ExtraLightAddrs.ContainsKey("logo"),
                                                _api.ExtraLightAddrs.ContainsKey("tail"));

        SecSync.Visibility = showKb ? Visibility.Visible : Visibility.Collapsed;
        SecLightSync.Visibility = showLight ? Visibility.Visible : Visibility.Collapsed;
        SecAllSync.Visibility = showAll ? Visibility.Visible : Visibility.Collapsed;
        // UniformGrid 会留空位 ⇒ 列数必须跟着实际摆出来的格子数改（灯光 + 恢复默认 + 两路联动）
        TopGrid.Columns = 2 + (showKb || showLight ? 1 : 0) + (showAll ? 1 : 0);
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
        var addrs = _api.ExtraLightAddrs;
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
        if (_api.BacklightBrightnessOnly && _zones.Length == 0 && _activeExtra is null && addrs.Count > 0)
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
        if (!_api.BacklightBrightnessOnly) return;

        Keyboard.Visibility = Visibility.Collapsed;

        if (_api.ExtraLightAddrs.Count == 0)
        {
            // 连独立灯珠都没有的机器就只剩亮度：没有可选的灯 ⇒ tab / 示意图一起收掉，
            // 只留一句话（否则左边空着一大片，像页面加载失败）。
            TabsHost.Visibility = Visibility.Collapsed;
            Preview.Visibility = Visibility.Collapsed;
            Wheel.Visibility = Visibility.Collapsed;
            PuresHost.Visibility = Visibility.Collapsed;
            if (_effects.Length > 0) EffHost.Visibility = Visibility.Collapsed;
            return;
        }

        Preview.Visibility = Visibility.Visible;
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

        // 只有亮度的机型没有键盘分区，左栏固定是灯珠示意图（ApplyBrightnessOnlyLayout 定的）
        if (_api.BacklightBrightnessOnly) return;

        var light = _activeExtra is not null;
        Keyboard.Visibility = light ? Visibility.Collapsed : Visibility.Visible;
        Preview.Visibility = light ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RenderPreview(int[] rgb)
    {
        if (_activeExtra is null) return;

        var kind = _activeExtra == "tail" ? LightPreview.Kind.Tail : LightPreview.Kind.Logo;
        Preview.Show(kind, rgb);

    }

    /// <summary>灯珠集合的指纹：只用来判断"要不要重建"，顺序无关。</summary>
    private static string SigOfExtraLights(IReadOnlyDictionary<string, int> addrs)
        => string.Join("|", addrs.Keys.OrderBy(k => k, StringComparer.Ordinal));

    /// <summary>
    /// 灯珠集合只在换机 / 识别结果变化时才会变（没有用户开关）。
    /// 每次刷新比一次指纹，变了才重建 —— 无条件重建会丢当前选中的那一路。
    /// </summary>
    private void RefreshExtraLights()
    {
        if (SigOfExtraLights(_api.ExtraLightAddrs) == _extraSig) return;
        BuildExtraLights();
    }

    /// <summary>
    /// 左栏底部那四颗模式按钮（办公 / 游戏 / 狂暴 / 自定义）：图标在上、名字在下，
    /// 名字下面一行标状态（● 当前 / ◆ 接管中）—— 原厂背光页就是这一排，2026-11-28 用户指定照排。
    ///
    /// 前三颗点谁编辑谁；第四颗是接管开关（三档同一套）。
    /// 为什么不写成"切模式时自动把本页切过去"：那样用户没法给"现在没用到的档"调色
    /// （比如想在插电时先配好办公档的配色）。chip 把"编辑目标"和"系统当前档"分开了，
    /// 前者是用户的选择，后者用 ● 标出来，两个都不会骗人。
    /// </summary>
    private void BuildModes()
    {
        // 本机连系统性能档都没有（ZERO NLZE 那种原厂只给背光的机器）⇒ 整排收掉。
        // 那四颗是"每档各一套配色"的编辑目标，机器没有档位时它们纯属虚构。
        if (!_api.HasPerfModes)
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

            var stack = new StackPanel { Orientation = Orientation.Vertical };
            stack.Children.Add(new ShapePath
            {
                Data = key switch
                {
                    "office" => Icons.ModeOffice,
                    "game" => Icons.ModeGame,
                    "beast" => Icons.ModeBeast,
                    _ => Icons.Gear,
                },
                Style = (Style)FindResource("KbEffIcon"),
                Width = 26,
                Height = 26,
            });
            stack.Children.Add(name);
            stack.Children.Add(state);

            var chip = new CardButton
            {
                Content = stack,
                // 与灯效按钮同一套外观（选中 = 渐变底 + OnAcc 字），只是被 UniformGrid 拉成等分格。
                Style = (Style)FindResource("KbEff"),
                Padding = new Thickness(6, 10, 6, 8),
                Margin = new Thickness(0, 0, 8, 0),
                Tag = key,
            };
            chip.Click += ModeChip_Click;
            _modeChips[key] = new ModeChip(chip, name, state);
            ModeHost.Children.Add(chip);
        }

        if (ModeHost.Children.Count > 0)
            ((FrameworkElement)ModeHost.Children[^1]).Margin = new Thickness(0);
        ModeHost.Visibility = Visibility.Visible;
    }
}
