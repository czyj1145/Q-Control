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

/// <summary>
/// 背光页：分区 tab + 键盘示意图 / 灯光开关 / 灯效 / 色盘 / 亮度。
///
/// **分区数不是固定的三区**：以 `caps.kb_zones`（来自机型档案）+ `presets.backlight.zones`
/// 为准，1/2/3/4… 都要能画。三区是本机 NL5 的标定结果，别的数量按色彩数均分示意。
///
/// 数据来源分两半，别混：
///   · **颜色与灯效** EC 读不回来（写进去就没人记得），所以真源是 `presets.backlight`
///     —— 首次进页从 <see cref="LocalApi.SavedBacklight"/> 取一次，之后以界面内存为准；
///   · **亮度档位**是真状态，走每秒快照的 `ec.backlight_level`。
///
/// 别"简化"的几条：
///   · 档位下发有 <see cref="SettleMs"/> 的待确认窗口：快照有 1.5~2.8s 采样延迟，
///     点完「50%」立刻点颜色，请求里的 level 会被旧快照回写 —— 背光被以 100% 重新点亮；
///   · **三区必须一起下发**（后端拿 zones 重建 presets，只发一区会把另两区丢掉）；
///   · 色盘拖动中只改本地预览，**松手才写 EC**（一次下发是 3 条命令，靠 EC 层的写批
///     连发压到 ~140ms，见 `EcHal.SetBacklightZones`；拖一格写一次会把这个预算吃光）；
///   · **分区联动**（原厂"神光同步"）是状态不是按钮：开着时调任一区全体一起变，
///     真源 `presets.backlight.sync`，开关在 tab 行右侧（见 <see cref="RenderSync"/>）；
///   · **按模式**：办公/游戏/狂暴加原厂第四套「自定义」各有档案（`perf.modes[档].light`），
///     切系统模式由后端重放该档配色 —— 常驻行为，不再有"按模式记忆"开关（它与「自定义」作用冲突）。
///     那四颗 chip 是"编辑哪一档"，**点前三颗 chip 不写 EC**，真调色才写；
///     没接管时 chip 会自动跟着系统档走（用户手动点别的档只是临时查看，下次切档自动回到当前档）；
///     点第四颗「自定义」= 接管，重放的是**自定义档案本身**。原厂点 Custom 就是加载 Custom 存档
///     （出厂默认白/常亮/50%），绝不拿当前灯色覆盖它 —— 别再把当前配色播种进 custom（见 <see cref="ModeChip_Click"/>）；
///   · 写失败一律回到真值（开关拨回去、档位重读），绝不停在用户点出来的样子。
/// </summary>
public partial class LightView : UserControl
{
    /// <summary>灯效码 → 名字。码来自原厂抓包（DT3D 高半字节），不要列 0~15。</summary>
    private static (long Code, string Name, Geometry Icon)[] AllEffects =>
    [
        (1, Loc.T("常亮"), Icons.EffSteady),
        (3, Loc.T("呼吸"), Icons.EffBreath),
        (6, Loc.T("多彩循环"), Icons.EffCycle),
        (7, Loc.T("流光溢彩"), Icons.EffWave),
    ];

    /// <summary>
    /// 这台机器允许的灯效（机型档案 `ec.kb_effects`，缺省 = 上面四种）。
    ///
    /// 有的 SKU 原厂就没有「流光溢彩」（雷神 ZERO NLZE 只有常亮 / 呼吸 / 多彩循环），
    /// 摆一颗点了没反应的按钮比不摆更糟 —— 所以清单跟着机型走，构造时定一次。
    /// </summary>
    private readonly (long Code, string Name, Geometry Icon)[] _effects;

    /// <summary>亮度档位 → 卡头/提示文案（与后端 server.BRI_SUBTITLE 一致）。</summary>
    private static string[] LevelNames => [Loc.T("关闭"), Loc.T("低亮"), Loc.T("高亮")];

    /// <summary>
    /// 自动熄灭的特殊码：只锁屏/睡眠熄，闲置不熄（<see cref="AutoOffChoices"/> 用一个下拉表达，
    /// 因为「闲置 X 分钟」与「锁屏就熄」对用户是**互斥的选择**而不是叠加）。
    /// </summary>
    private const int LockCode = -1;

    private static (int Code, string Label)[] AutoOffChoices =>
    [
        (0, Loc.T("不自动熄灭")),
        (1, Loc.T("闲置 1 分钟")),
        (3, Loc.T("闲置 3 分钟")),
        (5, Loc.T("闲置 5 分钟")),
        (10, Loc.T("闲置 10 分钟")),
        (LockCode, Loc.T("锁屏 / 睡眠时")),
    ];

    /// <summary>下发的档位在这段时间内不被旧快照覆盖（5000ms）。</summary>
    private const int SettleMs = 5000;

    private readonly LocalApi _api;

    /// <summary>最近一份快照 —— 刷新时用它重推档位，不必等下一次 tick。</summary>
    private StatusDto? _status;

    private readonly List<CardButton> _tabs = [];
    private readonly Dictionary<long, CardButton> _effButtons = [];
    private readonly List<(CardButton Button, int[] Rgb)> _pures = [];

    private int[][] _zones = [];
    private int _active;
    private long _effect = 1;
    private int _level = 2;
    private int _lastLevel = 2;          // 关灯前记住的档位，重新打开时恢复
    private bool _suppress;              // 渲染回写控件时不要触发写入
    private bool _busy;
    private bool _autoOffSyncing;        // 下拉回写时不要触发写入（与 _suppress 分开：它只管 EC 那一组）
    private bool _autoOffBusy;

    /// <summary>
    /// 分区联动（原厂的「神光同步」）：开启后调任意一个区的颜色，其余分区跟着变。
    /// 真源是 `presets.backlight.sync`，缺省 false（= 各区独立，老行为）。
    /// </summary>
    private bool _sync;
    private bool _syncBusy;

    /// <summary>
    /// 神光同步（全同步总开关，`presets.backlight.sync_all`）：开启后调任意一路颜色，
    /// 键盘分区、Logo 灯与尾灯全部同色。与分区联动 / 灯珠联动并存，开启时覆盖它们。
    /// </summary>
    private bool _syncAll;

    /// <summary>灯光总开关（`presets.backlight.enabled`，缺键视为开；关闭时写灯效码 0 锁定）。</summary>
    private bool _power = true;

    /// <summary>
    /// 灯珠联动（Logo / 尾灯同色，`presets.backlight.sync_lights`）—— **和键盘的分区联动分开**。
    /// 键盘有流光溢彩、灯珠没有，一个开关管两边迟早出现"键盘转彩、灯珠被写成单色"的怪状态。
    /// 缺省 false（各自独立）。
    /// </summary>
    private bool _syncLights;

    /// <summary>
    /// 键盘之外的独立灯珠颜色（Logo / 尾灯）。**只有机型档案声明了才有条目**；
    /// 和键盘分区表完全分开，避免再次出现"探针把 7/8 当分区、页面冒出五个 tab"。
    /// </summary>
    private readonly Dictionary<string, int[]> _extraColors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _extraButtons = new(StringComparer.Ordinal);

    /// <summary>
    /// 每颗独立灯珠**自己**的灯效（`presets.backlight.logo_effect / tail_effect`）。
    /// 没记过 = 跟键盘那一档（老配置行为不变）。
    ///
    /// 为什么要分开记：`0x0100` 每条命令自带 `dt3d`（灯效&lt;&lt;4|亮度），EC 本来就按地址记灯效。
    /// 共用键盘一份的后果就是"改 Logo 的灯效，尾灯跟着一起变"（2026-12-04 报的 bug）。
    /// </summary>
    private readonly Dictionary<string, long> _extraEffects = new(StringComparer.Ordinal);

    /// <summary>
    /// 无分区机型（只有亮度）把 Logo / 尾灯摆成左上方那排 tab —— 与三区机型的 A/B/C 同一个位置、
    /// 同一种样式（原厂界面也是这么排的，2026-12-02 用户给的原厂截图）。
    /// </summary>
    private readonly Dictionary<string, CardButton> _extraTabs = new(StringComparer.Ordinal);

    /// <summary>
    /// 哪几路独立灯珠的颜色是**我们记过的**（`presets.backlight.logo / tail` 存在）。
    ///
    /// 为什么需要：EC 读不回灯的颜色。没记过的机型（第一次运行）界面上只能先摆白色做预览，
    /// 但那不是"它现在的颜色"。调亮度 / 换灯效时如果把预览色一起写下去，等于用户只点了亮度、
    /// 灯却被改成了白色。所以**没记过颜色的那一路不跟着这些批量下发**，
    /// 等用户真的在色盘上给它选一次色再开始写。
    /// </summary>
    private readonly HashSet<string> _extraKnown = new(StringComparer.Ordinal);
    private string? _activeExtra;   // null = 色盘正在改键盘分区；否则是 Logo / 尾灯
    /// <summary>上一次摆出来的灯珠集合指纹（见 <see cref="RefreshExtraLights"/>）。</summary>
    private string _extraSig = "";

    /// <summary>原厂第四套的「自定义接管」（`presets.backlight.custom_override`）。</summary>
    private bool _customOverride;
    private bool _customBusy;

    /// <summary>正在编辑哪一档的灯效（null = 首帧还没选，按当前系统档读；可以是第四套 `custom`）。</summary>
    private string? _editMode;

    /// <summary>上一拍的系统模式（用来识别"切档了"，以及编辑目标要不要跟着漂）。</summary>
    private string? _lastCurMode;

    /// <summary>
    /// 键盘上此刻正在显示的是哪一套（与后端 `AppState.LiveBacklightKey` 同口径：
    /// 自定义接管开着时就是 `custom`）。**亮度条只有在这一档才跟着 EC 走** ——
    /// 编辑别的档时，EC 里的亮度是"现在这档的"，拿它显示会骗人。
    /// </summary>
    private string? LiveKey => _customOverride ? "custom" : BacklightModes.Key(_lastCurMode);

    /// <summary>正在编辑的这一档是不是键盘上正在显示的那一套（null = 还不知道，按当前档算）。</summary>
    private bool EditingLive => _editMode is null || _editMode == LiveKey;

    /// <summary>左栏底部四颗模式按钮：芯片本体 + 名字 + 状态行（● 当前 / ◆ 接管中）。</summary>
    private sealed record ModeChip(CardButton Chip, TextBlock Name, TextBlock State);

    private readonly Dictionary<string, ModeChip> _modeChips = [];

    private DispatcherTimer? _brightTimer;
    private long? _levelWant;
    private long _levelWantAt;

    internal LightView(LocalApi api)
    {
        _api = api;
        InitializeComponent();

        // 本机没有的灯效一颗都不摆（清单来自机型档案）
        var allowed = api.EffectCodes;
        _effects = AllEffects.Where(e => allowed.Contains((int)e.Code)).ToArray();

        BuildTabs();
        BuildEffects();
        BuildPures();
        BuildAutoOff();
        BuildModes();
        BuildExtraLights();
        // 联动开关的初始形态（它要看"默认选中的是谁"：无分区机型默认落在第一颗灯珠上）
        RenderSyncLayout();
        ApplyBrightnessOnlyLayout();

        Wheel.Picked += OnWheelPicked;
        BrightSlider.ValueChanged += Bright_ValueChanged;
        BrightSlider.IsMoveToPointEnabled = true;   // 点轨道直接跳

        // 点键盘示意图上的分区 = 点上方那颗同名 tab（同一件事，见 SelectZone）
        Keyboard.ZoneClicked += (_, index) => SelectZone(index);

        UiKit.FillViewport(Scroll, Root);
        // 右栏是"从上到下固定分组"的面板（照原厂排法），不做 space-evenly：
        // 均分会把「开关 / 灯效 / 色盘 / 亮度」拆得看不出分组。

        // 色盘跟着右栏宽度长：窗口拉宽/全屏时，色盘固定 264 会在一列里留出两大条空边。
        Body.SizeChanged += (_, _) => FitWheel();
        Panel.SizeChanged += (_, _) => FitWheel();

        // 主题变化由 MainWindow 统一转发（ApplyTheme）—— 页面自己不订全局事件，
        // 原因见 DashView.ApplyTheme 的注释（关窗 Unloaded 不触发 ⇒ 订阅泄漏 ⇒
        // 下一个窗口切主题时调到死线程上的控件 ⇒ 闪退）。

        // 颜色/灯效是**配置**（presets.backlight，纯内存读，不碰 EC），构造时就能取；
        // 档位是真状态，得等快照 —— 那个在 Update 里。先读配置也是为了别让首帧
        // 显示白色的假数据（用户在这 1 秒内点颜色会拿白色覆盖自己的配置）。
        LoadFromPresets();

        // 截图专用：读完配置（`_extraColors` 这时才有内容）再落到指定那颗灯珠上
        // （`--ui-shot-target logo|tail`）。只改渲染状态，截图实例的写入口本来就是关的。
        if (ShotTarget is { } shot && _extraColors.ContainsKey(shot))
        {
            _activeExtra = shot;
            RenderZones();
            // 灯效按钮/标签也是按当前编辑目标算的：这段跑在 LoadFromPresets 之后，
            // 不补这两句就会把键盘那一档的选中态画到灯珠页上（键盘流光溢彩时一颗都不亮）。
            RenderEffectTag();
            RenderEffectSelection();
            RenderExtras();
            // 只服务这一张截图；同进程再开一页不该继续停在这颗灯珠上。
            ShotTarget = null;
        }

        // 构造函数可能跑在 Dispatcher 消息循环起来之前（--page light 截图路径），
        // 首帧快照放 Loaded 之后再取。
        // ⚠️ 只在**还没吃到过任何快照**时补这一帧：页面每次被切回可见（PageHost.Content
        //    换回来）都会再触发一次 Loaded，无条件 Update(null) 会把档位打回「读取中…」
        //    再等下一拍才恢复 —— 和散热页风扇圈那个问题是同一处（见 CoolView 构造里的注释）。
        Loaded += (_, _) =>
        {
            if (_status is null) Update(null);
        };
    }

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

    // ================================================================ 每秒刷新

    /// <summary>
    /// 重新加载（重复点击侧栏「背光」时由 MainWindow 调）：颜色 / 灯效是**配置**，
    /// 可能被另一处改过 —— 光靠每秒快照是刷不回来的（EC 读不回颜色）。
    /// 档位来自快照，用最近一份重推；还没有快照时 <see cref="Update"/> 会显示"读取中…"。
    /// </summary>
    public void Refresh()
    {
        if (_syncBusy) return;
        // 灯珠集合只随「识别结果 / 换机」变（没有用户开关），
        // 指纹变了就重建控件，再把颜色补上 —— 顺序不能反。
        RefreshExtraLights();
        LoadFromPresets();
        Update(_status);
    }

    /// <summary>主窗口每秒推一份快照进来。只取「亮度档位」这一项（颜色/灯效 EC 读不回来）。</summary>
    public void Update(StatusDto? status)
    {
        _status = status;
        if (_syncBusy) return;

        // 原厂占用 EC：背光所有写入都是 0x0100，右栏控制面板与四颗灯效按钮整块置灰；
        // 分区 tab 是纯选择（不写 EC），留着让用户还能翻着看。
        // 背光不接管的机型（`ec.backlight_mode: none`，例：隐星 G15）走同一套让位，但整页收掉：
        // 那台机器连"翻着看"都不成立（我们一个字节都读不回颜色），留着三区 tab 就是画错。
        var locked = !_api.BacklightWritable;
        EcBlockUi.Apply(status?.Ec?.Contended == true || locked, EcBlockNote,
                        locked ? EcBlockUi.BacklightNote : EcBlockUi.Note, Ctl, ModeHost);
        Body.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        if (locked) return;

        // ---- 系统模式：可能是我们在性能页切的，也可能是 Fn 键 / 原厂软件改的 ----
        // 只要它变了，**非自定义接管状态下**就把档案选中态自动带回当前系统档
        // （2026-11-18 用户要求：没有自定义接管时，"当前编辑哪一档"就该等于系统在哪一档；
        //  用户之前手动点过别的档也不钉住 —— 那是临时查看，不是要跟系统脱钩）。
        // 只有自定义接管开着时保持 custom：那是显式接管，切系统档不该把它顶掉。
        if (status?.Perf?.Mode is { } cur && BacklightModes.Key(cur) is { } key && key != _lastCurMode)
        {
            _lastCurMode = key;
            if (!_customOverride && key != _editMode)
            {
                _editMode = key;
                LoadFromPresets();          // 载入新档的配色（后端重放的是同一份，页面不再等快照）
                RenderZones();
            }
            RenderModes();
        }

        if (status is null)
        {
            LevelTag.Text = Loc.T("读取中…");
            return;
        }

        // 编辑的不是键盘上这一套 ⇒ 亮度条摆**这一档档案里记的值**（LoadFromPresets 已设好），
        // 不拿 EC 覆盖：EC 反映的是键盘现在那一档，照抄过去会让四个档永远看着同一个亮度，
        // 用户也就永远看不到"这一档记的是 50%"（2026-11-19 报的"亮度还是统一的"）。
        if (!EditingLive)
        {
            RenderLevel(_level);
            LevelTag.Text = _level switch
            {
                0 => Loc.T("这一档：关闭 · 切过去才生效"),
                1 => Loc.T("这一档：50% · 切过去才生效"),
                _ => Loc.T("这一档：100% · 切过去才生效"),
            };
            return;
        }

        // 灯光总开关关着：EC 亮度被锁成 0 是总开关的结果，不能拿它覆盖记忆档位。
        if (!_power)
        {
            RenderLevel(_level);
            LevelTag.Text = Loc.T("灯光总开关已关闭，背光已锁定");
            return;
        }

        var level = status.Ec?.BacklightLevel is { } v ? (int)v : (int?)null;
        if (level is { } now)
        {
            // 待确认窗口：刚下发的档位在快照追上之前不采纳（见类注释）
            if (_levelWant is { } want && now != want
                && Environment.TickCount64 - _levelWantAt < SettleMs)
            {
                level = (int)want;
            }
            else
            {
                _levelWant = null;
                _level = now;
                if (now > 0) _lastLevel = now;     // 关灯后要恢复回来的那个档位
            }
        }

        RenderLevel(level);
        LevelTag.Text = level is { } lv ? Loc.T("档位 ") + lv : Loc.T("档位读不到");
    }

    /// <summary>首帧：颜色 / 灯效 / 分区 / 联动开关从 presets 恢复一次（之后不覆盖用户正在调的值）。</summary>
    /// <remarks>
    /// 真源是**某一档的档案**（`perf.modes[档].light`，共四套含 custom）：
    ///   · 那一档有档案 ⇒ 读它；
    ///   · 还没有（只调过别的档）⇒ 退回当前生效的那套，不自己编一套。
    /// </remarks>
    private void LoadFromPresets()
    {
        _customOverride = _api.BacklightCustomOverride;
        _lastCurMode = _api.PerfModeKey ?? _lastCurMode;

        // 编辑目标必须落在四套档案之一；没选过就跟着系统走（接管开着则先给你看自定义）
        if (BacklightModes.Key(_editMode) is null)
            _editMode = _customOverride
                ? "custom"
                : (BacklightModes.Key(_lastCurMode) ?? BacklightModes.Keys[0]);

        var saved = _api.SavedModeProfile(_editMode) ?? _api.SavedBacklight();

        _zones = saved.Zones.Select(x => x.ToArray()).ToArray();
        if (saved.Effect is { } eff && _effects.Any(e => e.Code == eff)) _effect = eff;
        _sync = saved.Sync;
        _syncLights = saved.SyncLights;
        _syncAll = saved.SyncAll;
        _power = saved.Power;

        // 模式按钮由 AppState 就绪时机决定：构造时读不到就等首帧配置加载后再补建一次。
        if (_modeChips.Count == 0 && _api.HasPerfModes) BuildModes();

        // 神光同步要求键盘与两颗灯珠同色；流光溢彩只走键盘（原厂边界），
        // 从配置恢复时若仍是 7，界面先切到常亮，避免显示"同步中"却只有键盘在变。
        if (_syncAll && _effect == BacklightModes.EffectAmbilight) _effect = 1;

        // 亮度：**这一档档案里记住的那一档**。
        //   · 编辑的就是键盘上这一套 ⇒ 亮度该跟 EC 走（真状态），交给 Update；
        //   · 编辑的是别的档 ⇒ EC 里的值属于"现在这档"，拿它显示会让四个档看着一模一样
        //     （用户 2026-11-19 报"亮度还是统一的"，根因就在这）。这里直接摆该档记忆值。
        if (!EditingLive && saved.Level is { } savedLevel)
        {
            _level = Math.Clamp((int)savedLevel, 0, 2);
            _levelWant = null;
            RenderLevel(_level);
        }

        // 独立灯珠：档案里没记过就摆白色**占位** —— EC 读不回它现在的颜色。
        // ⚠️ 不能借键盘当前色：那样预览会把键盘的青色画到 Logo 灯上，
        //    和下面那句"软件读不到这盏灯当前的颜色"自相矛盾（2026-12-03 截图发现）。
        foreach (var name in _api.ExtraLightAddrs.Keys)
        {
            var rgb = name == "logo" ? saved.Logo : saved.Tail;
            _extraColors[name] = rgb?.ToArray() ?? [255, 255, 255];
            // 只有配置里真记过的才算"知道现在的颜色"（见 _extraKnown 的说明）
            if (rgb is not null) _extraKnown.Add(name); else _extraKnown.Remove(name);

            // 这一路自己的灯效（没记过 ⇒ 移除条目，表示"跟键盘那一档"）
            if ((name == "logo" ? saved.LogoEffect : saved.TailEffect) is { } ownEff) _extraEffects[name] = ownEff;
            else _extraEffects.Remove(name);
        }

        _suppress = true;
        RenderEffectSelection();
        _suppress = false;

        RenderEffectTag();
        RenderZones();
        RenderSync();
        RenderPower();
        RenderExtras();
        RenderModes();
        SyncAutoOff();
    }

    // ================================================================ 渲染

    private void RenderZones()
    {
        // 顶栏那颗联动开关跟着当前编辑目标换。放在两个提前返回之前：
        // 识别变化把 _activeExtra 清空 / 当前目标还没色值时，布局也必须跟着换，
        // 不能停留在上一次的目标上（挂在 RenderMainView 里会被那两个 return 跳过）。
        RenderSyncLayout();

        // 有分区才画分区；没有分区（只有亮度的机型）时只要有一个独立灯珠就继续往下画色值
        if (_zones.Length == 0 && _activeExtra is null) return;

        if (_zones.Length > 0)
        {
            _active = Math.Clamp(_active, 0, _zones.Length - 1);
            Keyboard.SetZones(_zones, _active);
            for (var i = 0; i < _tabs.Count; i++)
                _tabs[i].IsOn = _activeExtra is null && i == _active;
        }
        foreach (var (name, tab) in _extraTabs) tab.IsOn = _activeExtra == name;

        // 色盘/色值跟着"当前在编辑谁"走：键盘分区，或者独立灯珠（Logo / 尾灯）
        int[]? rgb = _activeExtra is not null && _extraColors.TryGetValue(_activeExtra, out var extra)
            ? extra
            : _zones.Length > 0 ? _zones[_active] : null;
        if (rgb is null) return;

        RenderMainView();
        RenderPreview(rgb);

        HexText.Text = "#" + rgb[0].ToString("X2") + rgb[1].ToString("X2") + rgb[2].ToString("X2");
        Wheel.SetColor(Color.FromRgb((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]));

        // 预设纯色：与当前区颜色相同的那颗标出来
        foreach (var (button, pures) in _pures)
            button.IsOn = pures[0] == rgb[0] && pures[1] == rgb[1] && pures[2] == rgb[2];
    }

    private void RenderLevel(int? level)
    {
        _suppress = true;
        try
        {
            if (level is { } lv)
            {
                BrightValue.Text = lv switch { 0 => Loc.T("关闭"), 1 => "50%", 2 => "100%", _ => lv + "/2" };
                // 手指还按在滑块上时别回写（否则拖到一半被拽回去）
                if (!BrightSlider.IsMouseCaptureWithin) BrightSlider.Value = Math.Clamp(lv, 0, 2);
            }
            else
            {
                BrightValue.Text = Loc.T("读取中…");
            }
            LightSwitch.IsOn = _power;
            RenderPower();
        }
        finally
        {
            _suppress = false;
        }
    }

    private void RenderEffectTag()
    {
        var on = ActiveEffect;
        var name = _effects.FirstOrDefault(e => e.Code == on).Name;
        EffectTag.Text = name is null ? Loc.T("无灯效") : Loc.T("灯效 ") + name;
    }

    /// <summary>
    /// 某颗独立灯珠此刻的灯效：自己设过就用自己那份；没设过跟键盘那一档 ——
    /// 但键盘是「流光溢彩」时不能跟（这一档 EC 不对灯珠实现），退回常亮。
    /// </summary>
    private long EffectForLight(string name) => BacklightLink.ActiveEffect(name, _effect, _extraEffects);

    /// <summary>色盘现在改的那个目标用哪个灯效（键盘分区 tab = 键盘那一档的灯效）。</summary>
    private long ActiveEffect => BacklightLink.ActiveEffect(_activeExtra, _effect, _extraEffects);

    /// <summary>
    /// 截图专用：`--ui-shot-target logo|tail` 让背光页开局就停在某颗独立灯珠上。
    ///
    /// 为什么需要：顶栏那颗联动开关是"选键盘 → 分区联动 / 选灯珠 → 灯珠联动"二选一的，
    /// 只拍键盘 tab 永远看不到灯珠那一格。截图实例本来就把写入口关着（`--device` 预览），
    /// 这里只改渲染状态，不写 EC。
    /// </summary>
    internal static string? ShotTarget;

    /// <summary>
    /// 三颗/四颗灯效按钮的选中态：跟着**当前编辑目标**走。
    /// 选 Logo 时显示 Logo 自己的那档，选尾灯显示尾灯的，回键盘再显示键盘的 ——
    /// 共用一份选中态的话，用户会以为"改了灯珠就是改了键盘"。
    /// </summary>
    private void RenderEffectSelection()
    {
        var on = ActiveEffect;
        foreach (var (code, button) in _effButtons) button.IsOn = code == on;
    }

    /// <summary>联动开关的显示。真值只来自 `presets.backlight.sync` / `sync_lights` / `sync_all`（写失败会拨回去）。</summary>
    private void RenderSync()
    {
        SyncSwitch.IsOn = _sync;
        LightSyncSwitch.IsOn = _syncLights;
        FullSyncSwitch.IsOn = _syncAll;
        // 全同步开启时两路联动也保持开启；仍允许单独关掉其中一路（会连带关闭全同步）
        SyncSwitch.IsEnabled = LightSyncSwitch.IsEnabled = !_syncBusy && _power;
        FullSyncSwitch.IsEnabled = !_syncBusy && _power;
    }

    /// <summary>
    /// 灯光总开关关闭时右栏可编辑部分置灰（原厂行为）：灯效、色盘、纯色、亮度滑块、
    /// 独立灯珠与联动开关全部禁用；只有灯光总开关本身可操作。
    /// </summary>
    private void RenderPower()
    {
        var on = _power;
        foreach (var el in new UIElement[]
                 {
                     EffHost, Wheel, PuresHost, BrightSlider, SecExtraLights,
                     ResetButton, SecSync, SecLightSync, SecAllSync,
                 })
        {
            el.IsEnabled = on;
            el.Opacity = on ? 1 : 0.45;
        }
        RenderSync();
    }

    /// <summary>独立灯珠色块：颜色是真值，边框表示色盘当前在改哪一路。</summary>
    /// <remarks>
    /// ⚠️ 不再因为"键盘选了流光溢彩"而把灯珠置灰：每颗灯有**自己的灯效**
    /// （`logo_effect` / `tail_effect`），键盘那一档是什么都不影响这两颗能不能调。
    /// 只有这一路自己的灯效恰好是 7（老配置直接跟键盘）时 EC 才收不到命令，
    /// 那种情况由 <see cref="ApplyExtraLights"/> 那边跳过并记日志，不在界面上假装不能点。
    /// </remarks>
    private void RenderExtras()
    {
        foreach (var (name, tab) in _extraTabs)
        {
            tab.IsEnabled = true;
            tab.Opacity = 1;
        }
        foreach (var (name, button) in _extraButtons)
        {
            button.IsEnabled = true;
            button.Opacity = 1;
            if (!_extraColors.TryGetValue(name, out var rgb) || rgb.Length < 3) continue;
            button.Background = Frozen(Color.FromRgb((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]));
            button.BorderBrush = (Brush)FindResource(name == _activeExtra ? "AccBrush" : "LineBrush");
            var effectName = _effects.FirstOrDefault(e => e.Code == EffectForLight(name)).Name;
            button.ToolTip = $"{(name == "logo" ? "Logo 灯" : "尾灯")} #{rgb[0]:X2}{rgb[1]:X2}{rgb[2]:X2}"
                             + (effectName is null ? "" : Loc.T(" · 灯效 ") + effectName)
                             + Loc.T(" · 点这里再用下方色盘改色");
        }
    }

    /// <summary>
    /// 底部那四颗模式按钮的显示（常驻，没有开关）：
    /// <b>● 当前</b> 只标系统现在所在的三档之一；<b>◆ 接管中</b> 表示"三个系统档都用这一套"。
    /// 选中态标出正在编辑的档案 —— 和系统当前档可以不同（给没在用的那档调色就是这种场景）。
    /// </summary>
    private void RenderModes()
    {
        foreach (var (key, chip) in _modeChips)
        {
            var isCurrent = key != "custom" && key == _lastCurMode;
            chip.State.Text = key == "custom"
                ? (_customOverride ? Loc.T("◆ 接管中") : " ")
                : (isCurrent ? Loc.T("● 当前") : " ");
            chip.Chip.IsOn = key == _editMode;
            chip.Chip.ToolTip = key == "custom"
                ? (_customOverride
                    ? Loc.T("正在接管：办公 / 游戏 / 狂暴三个系统档都用这一套（点任一系统档退出）")
                    : Loc.T("点它 = 三个系统档都用这一套灯效（等同原厂 CustomOverride）"))
                : isCurrent
                    ? Loc.T($"系统现在就在「{BacklightModes.Label(key)}」档 —— 点它编辑这一档的灯效")
                    : Loc.T($"编辑「{BacklightModes.Label(key)}」档的灯效（切到该档时才会用上）");
        }
    }

    /// <summary>
    /// 把**当前编辑这一档**的自动熄灭策略画到下拉上（`perf.modes[档].light`）。
    /// 这一档还没单独设过时显示「不自动熄灭」—— 默认就不该自己灭灯
    /// （2026-11-19 用户定），也不拿任何别的档 / 全局配置顶替。
    /// 配置里出现下拉没有的组合（手改 model.json，比如"闲置 7 分钟"）时**不硬塞一个最接近的档**：
    /// 清空选中并给 tooltip 让用户自己重选 —— 显示成"闲置 5 分钟"而实际跑 7 分钟，
    /// 是这一页最不该有的假信息。
    /// </summary>
    private void SyncAutoOff()
    {
        if (!_api.HasState) return;

        var (own, minutes, onLock) = _api.ModeAutoOff(_editMode);
        var want = onLock ? LockCode : minutes;
        var scope = own
            ? Loc.T($"「{BacklightModes.Label(_editMode)}」档自己的设置")
            : Loc.T($"「{BacklightModes.Label(_editMode)}」档还没设过：默认不自动熄灭");

        _autoOffSyncing = true;
        try
        {
            ComboBoxItem? match = null;
            foreach (var item in AutoOffCombo.Items.OfType<ComboBoxItem>())
                if (item.Tag is int code && code == want) { match = item; break; }

            if (match is not null)
            {
                AutoOffCombo.SelectedItem = match;
                AutoOffCombo.ToolTip = Loc.T("不动键鼠就关掉背光，一有输入立刻恢复（不改亮度档位与配色）\n") + scope;
            }
            else
            {
                AutoOffCombo.SelectedIndex = -1;
                AutoOffCombo.ToolTip =
                    Loc.T($"配置里是「闲置 {minutes} 分钟」+ 锁屏{(onLock ? "熄" : "不熄")}（不在选项里），从上面选一个即可覆盖\n") + scope;
            }
        }
        finally
        {
            _autoOffSyncing = false;
        }
    }

    /// <summary>
    /// 主题变了（由 <see cref="MainWindow"/> 统一转发，页面自己不订 <see cref="UiTheme.Changed"/>，
    /// 原因见 <see cref="DashView.ApplyTheme"/> 的注释）。
    /// </summary>
    public void ApplyTheme()
    {
        Keyboard.RefreshTheme();
        RenderZones();
    }

    // ================================================================ 交互

    private void Tab_Click(object sender, RoutedEventArgs e)
    {
        // 无分区机型：tab 的 Tag 是灯珠名字（logo / tail）
        if (sender is CardButton { Tag: string name } && _extraColors.ContainsKey(name))
        {
            _activeExtra = name;
            // 灯效行跟着这颗灯**自己**的灯效走（流光溢彩对灯珠不生效，这里只摆三颗）
            RenderZones();
            RenderEffectTag();
            RenderEffectSelection();
            RenderExtras();
            return;
        }
        if (sender is not CardButton { Tag: int index }) return;
        SelectZone(index);
    }

    /// <summary>
    /// 切"色盘接下来改哪一区"。**只改界面状态，不写 EC** —— 真正调色才写（见 <see cref="SetZoneColor"/>）。
    /// 两个入口共用：上方分区 tab、键盘示意图上点击分区（<see cref="KeyboardView.ZoneClicked"/>）。
    /// 顺带把色盘从独立灯珠（Logo / 尾灯）切回键盘分区 —— 用户点了键盘，意图已经很明显了。
    /// </summary>
    private void SelectZone(int index)
    {
        if (_zones.Length == 0) return;
        index = Math.Clamp(index, 0, _zones.Length - 1);
        if (_activeExtra is null && index == _active) return;

        _active = index;
        _activeExtra = null;
        RenderZones();
        RenderEffectTag();
        RenderEffectSelection();
        RenderExtras();
    }

    /// <summary>点 Logo / 尾灯色块：色盘接下来改这一路，不写 EC（真正调色才写）。</summary>
    private void Extra_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || !_extraColors.ContainsKey(name)) return;
        _activeExtra = name;
        RenderZones();
        RenderEffectTag();
        RenderEffectSelection();
        RenderExtras();
    }

    private void Effect_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _syncBusy) return;
        if (sender is not CardButton { Tag: long code }) return;

        // 色盘指着某颗独立灯珠 ⇒ 这次只改**那一颗**的灯效：
        // 键盘三区与另一颗灯一个字节都不碰（共用一份灯效就是"改 Logo 带动尾灯"）。
        if (_activeExtra is { } extra)
        {
            _extraEffects[extra] = code;
            RenderEffectTag();
            RenderEffectSelection();
            RenderExtras();
            var label = extra == "logo" ? Loc.T("Logo 灯") : Loc.T("尾灯");
            var name = _effects.FirstOrDefault(x => x.Code == code).Name ?? code.ToString();
            _ = ApplyLightsAsync(Loc.T($"{label}灯效「{name}」已下发"), extra);
            return;
        }

        _effect = code;
        RenderEffectTag();
        RenderEffectSelection();
        _ = ApplyAsync(Loc.T($"灯效「{_effects.FirstOrDefault(x => x.Code == code).Name}」已下发"), force: true);
    }

    private void Pure_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var match = _pures.FirstOrDefault(p => ReferenceEquals(p.Button, sender));
        if (match.Rgb is null) return;
        SetZoneColor(match.Rgb, commit: true);
    }

    private void OnWheelPicked(int r, int g, int b, bool commit)
        => SetZoneColor([r, g, b], commit);

    /// <summary>改「当前区」的颜色。commit=false 只改本地预览（拖动中），true 才写 EC。</summary>
    private void SetZoneColor(int[] rgb, bool commit)
    {
        if (_syncBusy) return;
        // 没有分区、也没有独立灯珠 ⇒ 这台机器根本没有可调的颜色
        if (_zones.Length == 0 && _activeExtra is null) return;

        // 色盘正在改独立灯珠：神光同步关着时只动这一路（或灯珠联动两颗），键盘表不碰；
        // 神光同步开着时键盘分区、Logo 与尾灯全部同色并一起下发。
        if (_activeExtra is { } extra)
        {
            _extraColors[extra] = [rgb[0], rgb[1], rgb[2]];
            // 灯珠联动：两颗灯同色（**不是**键盘的「分区联动」：键盘那一档可能是流光溢彩，
            // 灯珠没有这档灯效，混用一个开关会把键盘色硬塞给不可彩的那两颗）
            if (_syncLights || _syncAll)
                foreach (var name in _extraColors.Keys.ToList())
                {
                    _extraColors[name] = [rgb[0], rgb[1], rgb[2]];
                    _extraKnown.Add(name);
                }
            if (_syncAll)
                for (var i = 0; i < _zones.Length; i++) _zones[i] = [rgb[0], rgb[1], rgb[2]];
            RenderZones();
            RenderExtras();
            if (!commit || _busy) return;
            // 用户亲手给这一路选过色 ⇒ 从此它就是"我们知道的那个颜色"，
            // 后面的亮度 / 灯效批量下发可以带着它一起走（见 _extraKnown）。
            _extraKnown.Add(extra);
            if (_syncAll)
            {
                _ = ApplyAsync(Loc.T($"神光同步为 {HexText.Text}"));
                return;
            }
            // ⚠️ 联动关着时只写这一颗（连它自己的灯效一起带下去）：走键盘那条下发会把
            //    三区 + 另一颗灯重新写一遍，而 `effect` 又是键盘那一档的 —— 那正是
            //    "改 Logo 带动尾灯"的来源。联动开着则两颗都要发：上面已把两颗都预览成新色，
            //    后端"点哪颗只写哪颗"，漏发一颗就是"开关说同色、灯却不同色"。
            var targets = BacklightLink.WriteTargets(_syncLights, extra, _extraColors.Keys);
            _ = ApplyLightsAsync(Loc.T($"{(extra == "logo" ? "Logo 灯" : "尾灯")}颜色 {HexText.Text}"), targets);
            return;
        }

        if (_sync || _syncAll)
        {
            // 联动：拖色盘时**所有分区一起预览**（松手才写 EC），松手后一次三区连发。
            // 预览不同步的话，用户会以为只有当前区在变，直到松手才"跳"成全色。
            for (var i = 0; i < _zones.Length; i++) _zones[i] = [rgb[0], rgb[1], rgb[2]];
            if (_syncAll)
                foreach (var name in _extraColors.Keys.ToList())
                {
                    _extraColors[name] = [rgb[0], rgb[1], rgb[2]];
                    _extraKnown.Add(name);
                }
        }
        else
        {
            _zones[_active] = [rgb[0], rgb[1], rgb[2]];
        }

        RenderZones();
        RenderExtras();
        if (!commit || _busy) return;
        // 联动关着时这是"只改一个区"—— EC 层会按颜色 diff 只发那一条，原厂就是这样直接变；
        // 联动开着时三个区都变了，一次三区连发。
        _ = ApplyAsync(_syncAll
            ? Loc.T($"神光同步为 {HexText.Text}")
            : _sync
                ? Loc.T($"{_zones.Length} 个分区联动为 {HexText.Text}")
                : Loc.T($"背光颜色 {HexText.Text}"));
    }

    /// <summary>
    /// 切"编辑哪一套"：前三颗系统档**只载入配色，不写 EC**；
    /// 第四颗「自定义」就是接管开关 —— 点它 = 三个系统档都用这一套（原厂 CustomOverride）。
    /// ⚠️ 接管时重放的是 **custom 档案本身**，不拿当前灯色覆盖它（原厂点 Custom 的语义，见 SetCustomAsync）。
    /// 反过来点任一系统档 = 退出接管，后端立刻把当前系统档自己的灯效写回来。
    ///
    /// 与 CCLite 的差别：它点哪个档案按钮就当场写键盘；我们给前三档留了"只换编辑目标"，
    /// 没人要求的写一条都不发。
    /// </summary>
    private void ModeChip_Click(object sender, RoutedEventArgs e)
    {
        if (_customBusy || _busy || _syncBusy) return;
        if (sender is not CardButton { Tag: string key }) return;

        if (key == "custom")
        {
            if (_customOverride && _editMode == "custom") return;
            _ = SetCustomAsync(true);
            return;
        }

        if (_customOverride)
        {
            // 退出接管是**业务动作**（要重放当前系统档），不能只改本地编辑目标
            _ = SetCustomAsync(false, editAfter: key);
            return;
        }

        if (key == _editMode) return;

        _editMode = key;
        LoadFromPresets();
        RenderZones();
        RenderModes();

        Toast(key == _lastCurMode
                ? Loc.T($"正在编辑「{BacklightModes.Label(key)}」档（当前档）：改动会直接下发到键盘")
                : Loc.T($"正在编辑「{BacklightModes.Label(key)}」档：改动会记进这一档，切到该档时才用上"), true);
    }

    /// <summary>
    /// 接管开关的后端动作（由「自定义」按钮 / 点回系统档触发；写路径与按模式重放同源）。
    /// ⚠️ 原厂行为：点 Custom = 加载 Custom 自己的档案（出厂默认白/常亮/50%），
    /// **不是**把当前键盘灯色存进 Custom。后端只在 Custom 档案从来没建过时补一份原厂默认值，
    /// 绝不读当前配色播种。关闭时立刻回到当前系统档。
    /// </summary>
    /// <param name="want">true=接管（三档同一套）/ false=退出接管。</param>
    /// <param name="editAfter">退出接管后要把编辑目标放在哪一档；null=跟随当前系统档。</param>
    private async Task SetCustomAsync(bool want, string? editAfter = null)
    {
        _customBusy = true;
        _customOverride = want;              // 先按用户意图显示，失败再拨回去
        RenderModes();
        try
        {
            var result = await Task.Run(() => _api.Post("/api/backlight/custom-override",
                new JsonObject { ["on"] = want }));
            // ⚠️ 两种失败要分开（2026-11-26 审查）：
            //   · `ok:false`   = 配置没保存（model.json 写不进去）⇒ 开关拨回去；
            //   · `applied:false` = 配置**已保存**，只是这次没下发（EC 写总闸关着 /
            //     这一档还没有档案）⇒ 开关必须留在用户选的位置，把原因说清就行。
            //   以前一律按失败拨回去，于是配置 true、界面 false，下次读配置又变 true。
            var saved = result.Raw?["ok"] is not JsonValue ov || !ov.TryGetValue<bool>(out var b) || b;
            var note = result.Raw?["note"] is JsonValue nv && nv.TryGetValue<string>(out var s) ? s : null;
            if (!result.Ok || !saved)
            {
                _customOverride = !want;
                RenderModes();
                Toast(!result.Ok ? result.Why(Loc.T("自定义接管没保存")) : note ?? Loc.T("「自定义」这一档没能切换"), false);
                return;
            }
            var applied = result.Raw?["applied"] is not JsonValue av
                          || !av.TryGetValue<bool>(out var ap) || ap;

            _customOverride = want;
            _editMode = want
                ? "custom"
                : (editAfter ?? BacklightModes.Key(_api.PerfModeKey) ?? _editMode);
            LoadFromPresets();
            RenderZones();
            RenderModes();

            if (!applied)
            {
                // 开关照留（配置已经是用户要的值），但别装作键盘已经变了
                Toast((note ?? Loc.T("已保存，但这次没能下发到键盘"))
                      + Loc.T("；重开「EC 控制」总闸时会补一次"), false);
                return;
            }

            Toast(want
                ? Loc.T("已接管：办公 / 游戏 / 狂暴三个系统档都用「自定义」档案这一套")
                : editAfter is not null
                    ? Loc.T($"已退出接管：三档恢复各自灯效，正在编辑「{BacklightModes.Label(editAfter)}」档案")
                    : Loc.T("已退出接管：切系统档恢复各档自己的灯效"), true);
        }
        finally
        {
            _customBusy = false;
        }
    }

    /// <summary>
    /// 灯光总开关（原厂「灯光」）：不是把亮度档位设成 0，而是写灯效码 0 锁定整条灯路。
    /// 关闭后 Fn+2 亮度键也点不亮；再打开时恢复关灯前记住的亮度档位与配色。
    /// 关闭期间右栏其它控件置灰（原厂行为）。
    /// </summary>
    private void Light_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _syncBusy || _suppress) return;
        var want = !_power;

        if (want)
        {
            // 非当前档时 _level 是这一档的记忆值，亮着就直接用它；关着才退回"关灯前那档"
            _level = _level > 0 ? _level : (_lastLevel > 0 ? _lastLevel : 2);
        }
        else if (EditingLive)
        {
            // 「关灯前记住的档位」只属于键盘上这一套：给别的档设开关不该污染它
            _lastLevel = _level > 0 ? _level : 2;
        }

        _power = want;
        _suppress = true;
        LightSwitch.IsOn = want;
        _suppress = false;
        RenderLevel(_level);
        _ = TogglePowerAsync(want);
    }

    private async Task TogglePowerAsync(bool want)
    {
        _busy = true;
        try
        {
            var body = new JsonObject { ["enabled"] = want };
            if (want) body["level"] = _level;
            var res = await Task.Run(() => _api.Post("/api/ec/backlight", body));
            if (!res.Ok)
            {
                _power = !want;
                _suppress = true;
                LightSwitch.IsOn = _power;
                _suppress = false;
                RenderLevel(_level);
                Toast(res.Why(Loc.T("背光写入失败")), false);
                return;
            }
            if (want)
            {
                _levelWant = _level;
                _levelWantAt = Environment.TickCount64;
            }
            RenderLevel(_level);
            Toast(want ? Loc.T("灯光总开关已打开") : Loc.T("灯光总开关已关闭，背光已锁定"), true);
        }
        finally
        {
            _busy = false;
        }
    }

    private void Bright_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_suppress) return;
        _level = (int)Math.Round(BrightSlider.Value);
        BrightValue.Text = _level switch { 0 => Loc.T("关闭"), 1 => "50%", _ => "100%" };
        if (EditingLive && _level > 0) _lastLevel = _level;

        // ⚠️ **立刻**占住"待确认"窗口，不能等 ApplyAsync（它 180ms 后才跑）。
        //    这 180ms 里只要来一拍快照（500ms 一拍），Update() 就会把 _level 改回 EC 里的旧档位，
        //    滑块自己跳回 100%，随后那次写又用被改过的 _level 发出去 —— 实测就是
        //    「拨到 50% 会回弹成 100%」，而且还是**有时候**（看快照是否正好落在窗口里）。
        //    占住之后 Update() 会拿 _levelWant 覆盖显示，且**不会**改 _level。
        _levelWant = _level;
        _levelWantAt = Environment.TickCount64;

        ScheduleBrightWrite();
    }

    /// <summary>
    /// 拖滑块时不要每一格都下发（一条背光命令 ~46ms 且 0.2s 节流），
    /// 停手 180ms 再写一次。用 DispatcherTimer 而不是 Task.Delay：它在 UI 线程上跑，
    /// 页面关掉后自然不再触发。
    /// </summary>
    private void ScheduleBrightWrite()
    {
        _brightTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _brightTimer.Stop();
        _brightTimer.Tick -= BrightTimer_Tick;
        _brightTimer.Tick += BrightTimer_Tick;
        _brightTimer.Start();
    }

    private void BrightTimer_Tick(object? sender, EventArgs e)
    {
        _brightTimer?.Stop();
        if (_busy || _syncBusy)
        {
            // 上一次写还没回来：别把这一格的拖动丢掉，忙完再提交一次
            //（与关于页触发温度滑块的 debounce 同一个处理）。
            _brightTimer?.Start();
            return;
        }
        _ = ApplyAsync(Loc.T($"背光档位 {_level}"), force: true);
    }

    /// <summary>
    /// **键盘分区联动**（原厂「神光同步」）。只管键盘三区 —— Logo / 尾灯是另一颗开关
    /// （<see cref="LightSync_Click"/>）：键盘有流光溢彩、灯珠没有，两条灯路的语义不一样。
    ///
    /// 打开 = 立刻把当前区的颜色铺到所有分区并下发一次，然后才把 `sync` 落盘 ——
    /// 顺序不能反：先落盘的话，EC 写失败会留下"配置说联动、灯还是各是各的"，
    /// 下次进页面开关是亮的、灯却不同色。写失败就拨回去并说明。
    /// 关闭 = 只落盘（灯保持现状，各区从这里开始各自独立）。
    /// </summary>
    private void Sync_Click(object sender, RoutedEventArgs e)
    {
        if (_syncBusy || _busy || _customBusy || _zones.Length < 2 || _activeExtra is not null) return;
        var want = !_sync;
        if (!want)
        {
            // 全同步时两路联动都会打开；关掉任一路时全同步不再成立，一并关掉。
            _ = ChangeSyncAsync("sync", false,
                extraFlags: _syncAll ? new Dictionary<string, bool> { ["sync_all"] = false } : null);
            return;
        }

        // 写失败要把本地铺色退回去，否则开关关着、色盘却显示全体同色。
        var before = _zones.Select(z => (int[])z.Clone()).ToArray();
        var rgb = _zones[_active];
        for (var i = 0; i < _zones.Length; i++) _zones[i] = [rgb[0], rgb[1], rgb[2]];
        RenderZones();
        _ = ChangeSyncAsync("sync", true, () => ApplyAsync(null, force: true, zonesOnly: true),
            () => _zones = before);
    }

    /// <summary>
    /// **灯珠联动**（`presets.backlight.sync_lights`）：Logo 与尾灯同色。
    ///
    /// 与键盘那条完全独立：键盘在流光溢彩时它的颜色本来就不该被拖到灯珠上
    /// （那颗灯效灯珠不支持，写下去只会"点了没反应"）；反过来灯珠同色也不该改键盘。
    /// 打开时以**当前正在编辑的那颗灯**为准（没选就取第一颗）铺给两颗。
    /// </summary>
    private void LightSync_Click(object sender, RoutedEventArgs e)
    {
        if (_syncBusy || _busy || _customBusy || _extraColors.Count < 2 || _activeExtra is null) return;
        var want = !_syncLights;
        if (!want)
        {
            _ = ChangeSyncAsync("sync_lights", false,
                extraFlags: _syncAll ? new Dictionary<string, bool> { ["sync_all"] = false } : null);
            return;
        }

        // 同上：写失败时颜色 / "已知颜色"标记都要退回，不能只拨回开关。
        var before = _extraColors.ToDictionary(kv => kv.Key, kv => (int[])kv.Value.Clone(), StringComparer.Ordinal);
        var beforeKnown = new HashSet<string>(_extraKnown, StringComparer.Ordinal);
        var beforeEffects = new Dictionary<string, long>(_extraEffects, StringComparer.Ordinal);
        var rgb = _activeExtra is { } cur && _extraColors.TryGetValue(cur, out var pick)
            ? pick
            : _extraColors.Values.First();
        foreach (var name in _extraColors.Keys.ToList())
        {
            _extraColors[name] = rgb.ToArray();
            _extraKnown.Add(name);       // 用户按了联动 ⇒ 两路都按这个颜色写
        }
        RenderZones();
        RenderExtras();
        _ = ChangeSyncAsync("sync_lights", true, () => ApplyLightsAsync(null, _extraColors.Keys.ToArray()),
            () =>
            {
                foreach (var (name, color) in before) _extraColors[name] = color;
                _extraKnown.Clear();
                foreach (var name in beforeKnown) _extraKnown.Add(name);
                _extraEffects.Clear();
                foreach (var (name, effect) in beforeEffects) _extraEffects[name] = effect;
            });
    }

    /// <summary>
    /// **神光同步**（全同步总开关，`presets.backlight.sync_all`）：在原有分区联动 / 灯珠联动之外，
    /// 再提供一颗统一开关 —— 开启后调任意一路颜色，键盘分区、Logo 灯与尾灯全部同色。
    /// 开启时以当前正在编辑那一路的颜色铺满全部目标并一次下发，然后才落盘；失败退回预览。
    /// 关闭只落盘（灯保持现状，回到各分区 / 灯珠联动各自的开关状态）。
    /// </summary>
    private void FullSync_Click(object sender, RoutedEventArgs e)
    {
        if (_syncBusy || _busy || _customBusy) return;
        if (_zones.Length + _extraColors.Count < 2) return;
        var want = !_syncAll;
        if (!want)
        {
            // 关闭全同步只关总开关：两路联动保持开启，仍是各自范围内的持续联动。
            _ = ChangeSyncAsync("sync_all", false,
                extraFlags: new Dictionary<string, bool> { ["sync"] = true, ["sync_lights"] = true });
            return;
        }

        // 原厂对流光溢彩只写键盘三区，对 Logo / 尾灯一个字节都不发；
        // 全同步期间把它换成灯珠也能用的常亮，关闭后用户可再选回流光溢彩。
        var effectBefore = _effect;
        if (effectBefore == BacklightModes.EffectAmbilight) _effect = 1;

        var rgb = _activeExtra is { } cur && _extraColors.TryGetValue(cur, out var picked)
            ? picked
            : _zones.Length > 0 ? _zones[_active] : _extraColors.Values.FirstOrDefault();
        if (rgb is null) return;

        var beforeZones = _zones.Select(z => (int[])z.Clone()).ToArray();
        var beforeExtras = _extraColors.ToDictionary(kv => kv.Key, kv => (int[])kv.Value.Clone(), StringComparer.Ordinal);
        var beforeKnown = new HashSet<string>(_extraKnown, StringComparer.Ordinal);

        for (var i = 0; i < _zones.Length; i++) _zones[i] = [rgb[0], rgb[1], rgb[2]];
        foreach (var name in _extraColors.Keys.ToList())
        {
            _extraColors[name] = [rgb[0], rgb[1], rgb[2]];
            _extraKnown.Add(name);
        }
        RenderZones();
        RenderExtras();
        _ = ChangeSyncAsync("sync_all", true, () => ApplyAsync(null, force: true, syncAll: true),
            extraFlags: new Dictionary<string, bool> { ["sync"] = true, ["sync_lights"] = true },
            restorePreview: () =>
            {
                _zones = beforeZones;
                foreach (var (name, color) in beforeExtras) _extraColors[name] = color;
                _extraKnown.Clear();
                foreach (var name in beforeKnown) _extraKnown.Add(name);
                _effect = effectBefore;
            });
    }

    /// <summary>
    /// 只把联动开关落盘（`presets.backlight.&lt;key&gt;`，按节合并写，不碰 zones / effect）。
    /// 失败一律把开关拨回真值 —— 停在用户点出来的样子等于告诉他"设置成功了"。
    /// </summary>
    private async Task ChangeSyncAsync(string key, bool on, Func<Task<bool>>? applyColor = null,
        Action? restorePreview = null, IReadOnlyDictionary<string, bool>? extraFlags = null)
    {
        var label = key switch
        {
            "sync_all" => Loc.T("神光同步"),
            "sync_lights" => Loc.T("灯珠联动"),
            _ => Loc.T("分区联动"),
        };
        // 一次落盘整节：全同步开启时把两路联动一起打开；关掉任一路时把全同步一起关掉。
        var patch = new JsonObject { [key] = on };
        if (extraFlags is not null)
            foreach (var (flag, value) in extraFlags) patch[flag] = value;
        var body = new JsonObject
        {
            ["path"] = new JsonArray("backlight"),
            ["value"] = patch,
        };

        _syncBusy = true;
        RenderSync();
        try
        {
            ActResult saved = default;
            var outcome = await BacklightLink.ChangeAsync(applyColor, async () =>
            {
                saved = await Task.Run(() => _api.Post("/api/model/preset", body));
                return saved.Ok;
            });
            switch (outcome)
            {
                case LinkOutcome.Saved:
                    foreach (var (flag, value) in patch)
                    {
                        if (value is not JsonValue jv || !jv.TryGetValue<bool>(out var enabled)) continue;
                        switch (flag)
                        {
                            case "sync_all": _syncAll = enabled; break;
                            case "sync_lights": _syncLights = enabled; break;
                            case "sync": _sync = enabled; break;
                        }
                    }
                    Toast(label + (on ? Loc.T("已开启") : Loc.T("已关闭")), true);
                    break;
                case LinkOutcome.ColorFailed:
                    restorePreview?.Invoke(); // 下发函数已经说明错误
                    break;
                case LinkOutcome.SettingFailed:
                    var reason = saved.Why(Loc.T("联动开关保存失败"));
                    Toast(applyColor is null ? Loc.T($"{label}设置未更改：{reason}")
                        : Loc.T($"本次配色已应用到所选档位，{label}未开启：{reason}"), false);
                    break;
            }
        }
        finally
        {
            _syncBusy = false;
            Update(_status);
            RenderZones();
            RenderExtras();
            RenderEffectSelection();
            RenderEffectTag();
            LayoutEffects();
            RenderSync();
            RenderPower();
        }
    }

    /// <summary>
    /// 自动熄灭下拉改了：写进**当前编辑这一档**的灯效档案（`perf.modes[档].light` 的两个键，
    /// 一次落盘）。四个 chip 各有自己的一份策略 —— 切到哪一档就按哪一档的来，
    /// 与配色档案完全同一套口径（2026-11-19 用户要求）。
    /// </summary>
    private void AutoOff_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_autoOffSyncing || _autoOffBusy) return;
        if (AutoOffCombo.SelectedItem is not ComboBoxItem item || item.Tag is not int code) return;

        var onLock = code == LockCode;
        var minutes = code > 0 ? code : 0;

        var body = new JsonObject
        {
            ["mode"] = _editMode,
            ["minutes"] = minutes,
            ["on_lock"] = onLock,
        };

        var label = BacklightModes.Label(_editMode);
        var message = code switch
        {
            0 => Loc.T($"已关闭「{label}」档的背光自动熄灭"),
            LockCode => Loc.T($"「{label}」档：锁屏 / 睡眠时熄背光，解锁后恢复"),
            _ => Loc.T($"「{label}」档：键鼠闲置 {minutes} 分钟后熄背光，一动就恢复"),
        };
        _ = SaveAutoOffAsync(body, message);
    }

    /// <summary>
    /// 写某一档的自动熄灭策略（`/api/backlight/auto-off`）。
    /// 失败必须把下拉拨回真值 —— 停在用户点出来的样子等于告诉他"设置成功了"。
    /// </summary>
    private async Task SaveAutoOffAsync(JsonObject body, string okMessage)
    {
        _autoOffBusy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/backlight/auto-off", body));
            if (!result.Ok)
            {
                Toast(result.Why(Loc.T("自动熄灭没保存")), false);
                return;
            }

            // 改的是别的档 ⇒ 说明这次只记进那一档，现在的行为不变（免得用户以为立刻就生效了）
            var live = result.Raw?["live"] is JsonValue lv && lv.TryGetValue<bool>(out var b) && b;
            Toast(live ? okMessage : okMessage + Loc.T("（切到该档才生效）"), true);
        }
        finally
        {
            _autoOffBusy = false;
            SyncAutoOff();
        }
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _syncBusy) return;
        // 没有分区的机型（只有亮度）别凭空造一条分区出来
        if (_zones.Length > 0)
            _zones = Enumerable.Repeat(new[] { 255, 255, 255 }, _zones.Length).ToArray();
        foreach (var name in _extraColors.Keys.ToList()) _extraColors[name] = [255, 255, 255];
        // 「恢复默认」= 用户明确要求把这盏灯变白 ⇒ 从此算"知道颜色"，可以跟着批量下发
        foreach (var name in _extraColors.Keys.ToList()) _extraKnown.Add(name);
        // 灯效也回常亮（每颗灯自己的那份一起清成 1，别留下别的档的呼吸/循环）
        foreach (var name in _extraColors.Keys.ToList()) _extraEffects[name] = 1;
        _effect = 1;
        _level = 2;
        _lastLevel = 2;
        foreach (var (code, button) in _effButtons) button.IsOn = code == _effect;
        RenderZones();
        RenderExtras();
        RenderLevel(_level);
        RenderEffectTag();
        _ = ApplyAsync(Loc.T($"已恢复默认（{_zones.Length} 个分区白色")
                       + (_extraColors.Count > 0 ? Loc.T(" + 独立灯珠白") : "") + Loc.T(" · 常亮 · 100%）"), force: true);
    }

    // ================================================================ 写入

    /// <summary>
    /// 下发一次背光。**所有分区必须一起发**（后端据此重建 `presets.backlight.zones`）。
    /// 走 <see cref="LocalApi.Post"/> → `UiActions` → `PostHandlers`：守卫、副作用（落 presets）、
    /// 403 与 200+ok:false 的语义全都只有一份。
    ///
    /// <paramref name="force"/> = 让 EC 层**全写**（不按颜色 diff 跳过）。用在档位/灯效变化、
    /// 恢复默认、全部同色、开启联动这些"要绝对对齐"的动作上；日常调色保持 false，
    /// 那时只发真正变了的区 —— 单区调色就一条命令，灯直接变，不会闪。
    ///
    /// 返回是否写成功；开启分区联动要等配色提交后才保存开关。
    /// </summary>
    private async Task<bool> ApplyAsync(string? okMessage, bool force = false, bool zonesOnly = false,
                                        bool syncAll = false)
    {
        _busy = true;
        ResetButton.IsEnabled = false;
        try
        {
            // 记下这次下发的档位：快照在 SettleMs 内不拿旧值盖它。
            // 只有编辑当前档才真写 EC；别的档走 deferred，根本没有"待确认"可言。
            if (EditingLive)
            {
                _levelWant = _level;
                _levelWantAt = Environment.TickCount64;
            }

            // 有几个分区就发几个：后端按这份 zones 重建 presets，少发一个就会把那个区的
            // 颜色丢掉（以前固定发三个，1/2 区机型的地址会越界）。
            // 没有分区的机型（只有亮度 + Logo/尾灯）一个都不发 —— 后端按"无 zones"走独立灯珠支路。
            var zones = new JsonArray();
            if (_zones.Length > 0)
            {
                var addrs = _api.KbZoneAddrs;
                for (var i = 0; i < _zones.Length; i++)
                {
                    var rgb = _zones[i];
                    zones.Add(new JsonObject
                    {
                        ["addr"] = i < addrs.Length ? addrs[i] : addrs[^1],
                        ["rgb"] = new JsonArray(rgb[0], rgb[1], rgb[2]),
                    });
                }
            }

            var body = new JsonObject
            {
                ["level"] = _level,
                ["effect"] = _effect,
            };
            if (zones.Count > 0) body["zones"] = zones;
            if (zonesOnly) body["zones_only"] = true;
            // 独立灯珠：改它自己时必带；灯效/亮度/恢复默认这类 force 操作也要带上，
            // 否则键盘换灯效了、独立灯珠还停在旧灯效上。
            // ⚠️ 但**没记过颜色的那一路不带**：色块上那个白色只是预览，不是它现在的颜色，
            //    跟着亮度一起写下去等于"只点了亮度，灯却变白"（EC 读不回颜色，见 _extraKnown）。
            if (!zonesOnly && _extraColors.Count > 0)
                foreach (var (name, rgb) in _extraColors)
                {
                    if (_activeExtra != name && !_extraKnown.Contains(name)) continue;
                    body[name] = new JsonArray(rgb[0], rgb[1], rgb[2]);
                    // 这一路自己设过灯效才带（没设过由后端沿用配置里的，仍是最初那份"跟键盘"）；
                    // 神光同步下发时若键盘当前是流光溢彩（7），必须显式给灯珠它能用的灯效，
                    // 否则后端拿 7 下发会按原厂边界整颗跳过，灯珠颜色就留在旧值上。
                    if (_extraEffects.TryGetValue(name, out var eff)) body[name + "_effect"] = eff;
                    else if (_syncAll || syncAll) body[name + "_effect"] = EffectForLight(name);
                }
            // 告诉后端这一笔算**哪一档**的改动：
            // 用户在办公档页面里调色、而系统正跑游戏档时，这笔要记进办公档的档案。
            if (_editMode is not null) body["mode"] = _editMode;
            // 非当前档：滑块摆的是这一档档案里记的亮度，用户拖它就是对这一档的明确设定。
            // 后端 deferred 路径默认忽略 level（防"用当前档亮度覆盖别的档"），这里必须显式声明。
            if (!EditingLive) body["level_explicit"] = true;
            if (force) body["force"] = true;

            var result = await Task.Run(() => _api.Post("/api/ec/backlight", body));

            // 下发回到界面线程收尾（Toast / 重画标签 / 复位按钮）：卡在这里同样会冻住整个界面
            UiHeartbeat.Step(Loc.T("背光:下发收尾"));

            if (result.Ok)
            {
                // 编辑的不是「键盘上现在这一档」⇒ 后端只落了档案、没写 EC（见 PostHandlers）。
                // 文案必须说清楚，否则用户会以为"点了没反应"（2026-11-19 报的正是"应该不变"）。
                if (result.Raw?["deferred"] is JsonValue dfv && dfv.TryGetValue<bool>(out var deferred) && deferred)
                {
                    _levelWant = null;               // 没写 EC，别再护着这个档位
                    var stored = result.Raw?["stored"] is JsonValue sv && sv.TryGetValue<string>(out var sk)
                        ? sk : _editMode;
                    if (okMessage is not null) Toast(Loc.T($"{okMessage} · 已记进「{BacklightModes.Label(stored)}」档")
                          + Loc.T("（切到该档才生效，键盘现在不变）"), true);
                    RenderEffectTag();
                    return true;
                }

                // 回包里确实有 dt3d，但那是 EC 那一字节的原始十六进制（effect<<4|level），
                // 拖一次亮度就弹一次机器码不是回执；要看它去 --probe-backlight（EcProbe 会打）。
                if (okMessage is not null) Toast(okMessage, true);
                RenderEffectTag();
                return true;
            }

            _levelWant = null;                       // 没写成功就别再护着这个值
            Toast(result.Why(Loc.T("背光写入失败")), false);
            return false;
        }
        finally
        {
            _busy = false;
            ResetButton.IsEnabled = _power;
        }
    }

    /// <summary>
    /// 只下发**独立灯珠**（颜色 + 每一颗自己的灯效），不动键盘三区。
    ///
    /// 为什么单开一条路：走 <see cref="ApplyAsync"/> 会连键盘三区一起发，而且带的是键盘那一档的
    /// `effect` —— 用户只改了 Logo，尾灯和键盘却被重写一遍，这就是"改 Logo 带动尾灯"。
    /// 后端对"没有 zones、点名了灯珠"的请求只写点名的那几颗（`PostHandlers.EcBacklightLightsOnly`）。
    /// </summary>
    /// <param name="names">要写哪几颗；灯珠联动开灯时一次给两颗。</param>
    private async Task<bool> ApplyLightsAsync(string? okMessage, params string[] names)
    {
        var body = new JsonObject { ["level"] = _level };
        var count = 0;
        foreach (var name in names)
        {
            if (!_extraColors.TryGetValue(name, out var rgb)) continue;
            // 第一次改这颗灯时就把它的灯效定下来：此后切键盘的灯效不再带着它一起漂
            var eff = EffectForLight(name);
            _extraEffects[name] = eff;
            body[name] = new JsonArray(rgb[0], rgb[1], rgb[2]);
            body[name + "_effect"] = eff;
            count++;
        }
        if (count == 0) return false;

        _busy = true;
        ResetButton.IsEnabled = false;
        try
        {
            if (_editMode is not null) body["mode"] = _editMode;
            if (!EditingLive) body["level_explicit"] = true;

            var result = await Task.Run(() => _api.Post("/api/ec/backlight", body));
            if (result.Ok)
            {
                // 编辑的不是键盘上这一档 ⇒ 后端只记档案（`deferred`），别装作灯已经变了
                if (result.Raw?["deferred"] is JsonValue dfv && dfv.TryGetValue<bool>(out var deferred) && deferred)
                {
                    var stored = result.Raw?["stored"] is JsonValue sv && sv.TryGetValue<string>(out var sk)
                        ? sk : _editMode;
                    if (okMessage is not null) Toast(Loc.T($"{okMessage} · 已记进「{BacklightModes.Label(stored)}」档（切到该档才生效）"), true);
                    return true;
                }

                if (okMessage is not null) Toast(okMessage, true);
                return true;
            }

            Toast(result.Why(Loc.T("灯珠写入失败")), false);
            return false;
        }
        finally
        {
            _busy = false;
            ResetButton.IsEnabled = _power;
        }
    }

    private void Toast(string text, bool ok) => (Window.GetWindow(this) as MainWindow)?.Toast(text, ok);

    // ================================================================ 颜色换算

    // HSV→RGB 已收进 Core（ColorMath）：「背景色块」与「调色盘」共用同一套数学，
    // 别再在这里写第二份 —— 两份实现一旦分叉，同一色相会显示成两个颜色。

    private static SolidColorBrush Frozen(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }
}
