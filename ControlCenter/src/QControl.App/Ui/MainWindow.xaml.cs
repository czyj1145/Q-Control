using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using ShapePath = System.Windows.Shapes.Path;
using System.Windows.Threading;
using QControl.App.Http.Contract;
using QControl.App.Ui.Views;
using QControl.Core.Window;
using QControl.Shared;

namespace QControl.App.Ui;

/// <summary>
/// 主窗口：侧栏导航 + 顶栏（标题/状态胶囊/窗口按钮）+ 页面宿主。
///
/// 页面按需 new、按需缓存：只有**打开过**的页才存在，关窗口整个 Window 就被扔掉
/// （UiHost 负责收线程），所以 WPF 那部分内存跟着窗口走 —— 关掉即释放。
///
/// ⚠️ 关闭按钮 = <see cref="Window.Close"/>，**不是** Hide：后端进程要继续跑（托盘还在），
///    但 WPF 这块要真正还回去。别改成 Hide —— 那样窗口对象和数据绑定全都常驻。
/// ⚠️ 每秒 tick 里只读 LocalApi 的**缓存快照**（CachedStatus），绝不在 UI 线程现算 ——
///    现算会读 EC/PDH，非管理员还会抛，表现是界面一秒一卡。
/// </summary>
public partial class MainWindow : Window
{
    private sealed record NavSpec(string Key, string Label, Geometry Icon);

    private sealed record PageMeta(string Title, string Desc);

    // 业务页（中间那组，等分剩余高度）；顺序 = 侧栏顺序
    //
    // ⚠️ 「背光」是**按机器**出现的：档案没有声明 `0x0100` 的机型（例：隐星 G15 —— 键盘
    //    只有一条白光灯带、亮度只跟 Fn 键走，原厂控制中心里也没有这一页）整页不摆。
    //    摆一个点进去只有一句说明的页面，比不摆更糟（见 <see cref="VisibleMainNav"/>）。
    private static NavSpec[] MainNav =>
    [
        new("dash", Loc.T("总览"), Icons.Dash),
        new("perf", Loc.T("性能"), Icons.Perf),
        new("cool", Loc.T("散热"), Icons.Fan),
        new("light", Loc.T("背光"), Icons.Sun),
        new("sys", Loc.T("系统"), Icons.Sys),
        new("hw", Loc.T("硬件"), Icons.Hardware),
    ];

    /// <summary>
    /// 这台机器上真正要摆出来的业务页（顺序不变）。判据只有一条：
    /// 背光页只在 <see cref="LocalApi.BacklightWritable"/> 为真时出现 ——
    /// 也就是"档案里声明了 `0x0100`"。没声明的机器我们一个字节都不写，页面留着没有意义。
    /// </summary>
    private IEnumerable<NavSpec> VisibleMainNav
        => MainNav.Where(n => n.Key != "light" || _api.BacklightWritable);

    // 底部固定区（顺序是用户定的：关于在设置上面）
    private static NavSpec[] FootNav =>
    [
        new("about", Loc.T("关于"), Icons.User),
        new("set", Loc.T("设置"), Icons.Gear),
    ];

    // 页面标题 + 副标题
    private static Dictionary<string, PageMeta> Meta => new()
    {
        ["dash"] = new(Loc.T("总览"), Loc.T("处理器 / 显卡 / 温度趋势")),
        ["perf"] = new(Loc.T("性能"), Loc.T("性能模式 · 显卡模式 · 电源计划 · 超频")),
        ["cool"] = new(Loc.T("散热"), Loc.T("风扇 · 自动风扇曲线")),
        ["light"] = new(Loc.T("背光"), Loc.T("键盘背光 · 分区配色 · 灯效 · 亮度")),
        ["sys"] = new(Loc.T("系统"), Loc.T("存储 · 电池 · 运行状态 · 机型配置")),
        ["hw"] = new(Loc.T("硬件"), Loc.T("处理器 · 显卡 · 主板 · 内存 · 存储 · 屏幕 · 网络 · EC 实测")),
        ["about"] = new(Loc.T("关于"), Loc.T("作者主页 · 应用信息 · 硬件防护 · 日志")),
        ["set"] = new(Loc.T("设置"), Loc.T("启动与窗口 · 界面与提示 · 原厂软件")),
    };

    private readonly LocalApi _api;
    private readonly DispatcherTimer _timer;
    /// <summary>背光页预热的一次性定时器；窗口在 1.2 秒内关掉时必须跟着停。</summary>
    private DispatcherTimer? _prewarmTimer;
    /// <summary>界面心跳（见 <see cref="UiHeartbeat"/>）：1 秒一跳，给看门狗一条时间戳。</summary>
    private readonly DispatcherTimer _beat;
    /// <summary>「上次崩溃已自动关闭超频 / 降压」的提示只弹一次（每个界面会话）。</summary>
    private bool _crashNoteShown;

    /// <summary>「上一次运行卡到停止自救」这条进场提示已经弹过（见 AppState.SelfHealNote）。</summary>
    private bool _selfHealNoteShown;
    private readonly Dictionary<string, ToggleButton> _nav = new();

    /// <summary>
    /// 侧栏「关于」右上角那颗「有新版本」的点（<see cref="SyncUpdateBadge"/> 维护）。
    /// 只有「关于」那一项挂点，其余项是 null。
    /// </summary>
    private System.Windows.Shapes.Ellipse? _navBadge;

    /// <summary>本次会话里「新版本提示」是不是已经被看见过（进过关于页就算）。</summary>
    private bool _updateSeen;

    /// <summary>更新状态的抽样计数：每 4 拍（约 2 秒）看一眼就够，见 <see cref="SyncUpdateBadge"/>。</summary>
    private int _badgeTicks;

    /// <summary>
    /// 「引导适配」的置顶小窗。生命周期挂在**主窗口**而不是关于页：采集那 1 分钟里
    /// 用户可能翻去别的页看温度，页面卸载会停掉自己的轮询 —— 那时弹窗就不能浮出来了。
    /// </summary>
    private GuideWindow? _guideWindow;

    /// <summary>
    /// 稳定态刷新间隔（插电 0.5 秒一拍、电池 2 秒一拍，见 `SampleIntervalAcMs`）。
    ///
    /// 2026-11-15 从 1 秒提到 500 ms：后端采样本身已经是半秒一档，界面还按整秒刷的话，
    /// 新帧最多要等满一秒才上屏 —— 那半秒是纯延迟，而这一层每拍只是取一次缓存引用
    /// （`LocalApi.Status` 命中缓存时按引用判等，见它的注释），成本可以忽略。
    /// </summary>
    private static readonly TimeSpan IdleTick = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// **首帧**用的快节奏（见 <see cref="MarkFirstData"/>）。
    ///
    /// 为什么需要：开窗那一瞬间缓存里还是托盘态的精简帧，真正能画的全量帧要等采样
    /// 线程下一拍（一拍 ≈ 0.9 秒，全花在 EC 往返的人为节流上）。按 1 秒一刷的话，
    /// 就算数据 0.3 秒就到了，界面也要干等到下一个整秒 —— 那就是用户看到的"打开界面
    /// 半天不出数"。首帧前用 150 ms 探，数据一到手立刻切回 1 秒。
    /// 成本可忽略：<see cref="LocalApi.Status"/> 命中缓存时只是按引用判等（见它的注释），
    /// 真正反序列化只在新帧落地的那一下发生。
    /// </summary>
    private static readonly TimeSpan WarmupTick = TimeSpan.FromMilliseconds(150);

    /// <summary>从窗口对象开始构造起的计时（开窗耗时日志用）。</summary>
    private readonly System.Diagnostics.Stopwatch _openClock = System.Diagnostics.Stopwatch.StartNew();
    private long _ctorMs;
    private long _loadedMs;
    private bool _firstData;

    /// <summary>
    /// 精简帧已经上屏过（首帧兜底，见 <see cref="LocalApi.Status"/>）。
    /// 与 <see cref="_firstData"/> 分开：那个是"真数据到了、节奏可以回到 1 秒"，
    /// 这个是"温度/转速已经能看见了、只是展示段还没到"。
    /// </summary>
    private bool _firstPaint;

    /// <summary>精简帧上屏的那一刻（毫秒，自窗口构造起算）。用来记"展示段补齐花了多久"。</summary>
    private long _firstPaintMs;

    /// <summary>
    /// 等全量帧的截止时刻（`TickCount64`）。过了它就强制把节奏收回 1 秒。
    ///
    /// 为什么要有：精简帧上屏之后仍按 150 ms 探，是为了全量帧一到立刻补全；
    /// 但万一采样线程长时间出不了全量帧（EC 卡住 / 让位给原厂），
    /// 150 ms 就等于每秒 6.7 次整页刷新 —— 白烧 CPU，还看不出任何变化。
    /// 3 秒够覆盖"首帧那一拍 + 一次抖动"，之后按 1 秒走（数据仍是精简帧，只是补得慢）。
    /// </summary>
    private long _warmupDeadline;

    /// <summary>上一次刷新走完的时刻（`TickCount64`）。自救巡查用它判"刷新停了多久"，见 <see cref="SelfHealTick"/>。</summary>
    private long _lastTickAt = Environment.TickCount64;

    /// <summary>连续跳过了多少拍刷新（窗口被判为没人看），见 <see cref="OnTick"/> 的早退分支。</summary>
    private int _skippedTicks;

    /// <summary>上一次为"暂停刷新"记日志的时刻（`TickCount64`）。</summary>
    private long _skipLoggedAt;

    /// <summary>上一次为"强制补一帧"记日志的时刻（`TickCount64`），见 <see cref="SelfHealTick"/>。</summary>
    private long _healLoggedAt;

    /// <summary>
    /// 首帧到手：切回 1 秒节奏，并打一行开窗耗时。
    ///
    /// 这一行是"打开界面多久出数"的**唯一**判据（构造 / Show / 首帧三段分开记），
    /// 以后有人问"能不能再快点"，先看这三个数再动手。
    ///
    /// ⚠️ 2026-12-11 起首帧可能是**精简帧**（<paramref name="partial"/>，见
    ///    <see cref="LocalApi.Status"/>）：那时**不切**回 1 秒 —— 全量帧还在路上，
    ///    150 ms 的探针留着，补全才能在到达的那一下立刻上屏，而不是等到下一个整秒。
    /// </summary>
    private void MarkFirstData(bool hasData = true, bool partial = false)
    {
        if (_firstData) return;

        if (partial)
        {
            if (!_firstPaint)
            {
                _firstPaint = true;
                _firstPaintMs = _openClock.ElapsedMilliseconds;
                Console.WriteLine(Loc.T($"[ui] 首帧(精简) {_firstPaintMs} ms")
                                  + Loc.T(" —— 温度/转速/占用先上屏，展示段随全量帧补全"));
            }
            // 兜底：全量帧迟迟不来时别让 150 ms 空转（见 _warmupDeadline）。
            if (Environment.TickCount64 > _warmupDeadline)
            {
                _firstData = true;
                _timer.Interval = IdleTick;
                Console.WriteLine(Loc.T("[ui] 全量帧 3 秒内没到，刷新节奏先收回 1 秒（展示段暂缺）"));
            }
            return;
        }

        _firstData = true;
        _timer.Interval = IdleTick;
        Console.WriteLine(hasData
            ? Loc.T($"[ui] 开窗耗时：构造 {_ctorMs} ms / 首帧起画 {_loadedMs} ms / 出数 {_openClock.ElapsedMilliseconds} ms")
              + (_firstPaint
                  ? Loc.T($"（精简帧 {_firstPaintMs} ms 先上屏，展示段 +{_openClock.ElapsedMilliseconds - _firstPaintMs} ms 补齐）")
                  : "")
            : Loc.T($"[ui] 开窗耗时：构造 {_ctorMs} ms / 首帧起画 {_loadedMs} ms（没有数据源，按读不到渲染）"));
    }

    /// <summary>
    /// 当前**正在显示**的页。刷新只认这一个 —— 见 <see cref="Push"/> 的注释。
    /// </summary>
    private string? _current;

    /// <summary>当前显示的页键。UiHost 用它判断"启动页是不是已经落好了"，避免重复 ShowPage。</summary>
    internal string? CurrentPageKey => _current;

    /// <summary>导航图标单独留一份引用：选中态要给它挂发光（.nav-i.on svg 的 drop-shadow 等价物）。</summary>
    private readonly Dictionary<string, ShapePath> _navIcons = new();

    /// <summary>
    /// 选中图标的淡光（CSS: filter: drop-shadow(0 0 6px rgba(77,214,255,.55))）。
    /// 只在 1 颗图标上，成本可以忽略；换成 Effect 批量上就会掉帧。
    /// ⚠️ 颜色要跟着主题重建：浅色主题的 Acc 是深蓝 #0f86cc，套暗色那支荧光青会发脏。
    /// </summary>
    private System.Windows.Media.Effects.DropShadowEffect? _navGlow;

    private void RebuildNavGlow()
    {
        var glow = new System.Windows.Media.Effects.DropShadowEffect
        {
            Color = UiTheme.Palette.Acc,
            BlurRadius = 10,
            ShadowDepth = 0,
            Opacity = 0.55,
        };
        glow.Freeze();
        _navGlow = glow;
    }
    private readonly Dictionary<string, FrameworkElement> _pages = new();

    private DashView? _dash;
    private PerfView? _perf;
    private CoolView? _cool;
    private LightView? _light;
    private SysView? _sys;
    private HardwareView? _hw;
    private AboutView? _about;
    private SettingsView? _set;
    private TextBlock? _chipCpu;
    private TextBlock? _chipGpu;
    private TextBlock? _chipFan;
    private TextBlock? _chipEc;
    /// <summary>胶囊外框 —— 没数据时整颗收起来（不留「风扇 --」这种空壳）。</summary>
    private Border? _chipGpuHost;
    private Border? _chipFanHost;
    private Border? _warnAdmin;
    private Border? _warnDevice;

    /// <summary>
    /// 「采样停止」胶囊：后端采样线程卡住时，界面上的温度/转速会停在最后一帧 ——
    /// 那串数字看着完全正常，实际已经不动了。没有这颗胶囊，用户会拿旧数据判断机器状态。
    /// </summary>
    private Border? _warnStale;

    /// <summary>
    /// 「原厂占用 EC」胶囊：原厂控制中心（含后台 daemon）在跑时，它和我们共用
    /// 同一条 `RW_GMWMI` 单槽缓冲区 —— 两边同时发命令会互相顶掉，严重时 EC 卡死、
    /// 关机要长按电源键。后端此刻**一条 EC 命令都不发**（读也不发），这颗胶囊
    /// 就是告诉用户"为什么风扇/温度不动了"，并且本身就是"退出原厂软件"的入口。
    /// </summary>
    private Border? _warnEcShare;
    private bool _vendorStopBusy;
    private Button? _themeButton;

    // 提示条（toast）：整窗只有一个，新的覆盖旧的
    private Border? _toast;
    private TextBlock? _toastText;
    private DispatcherTimer? _toastTimer;

    /// <param name="themeOverride">只给 <c>--ui-shot</c> 用：截图要固定暗/亮，不能受用户偏好影响。</param>
    public MainWindow(AppState? state, string? startPage = null, string? themeOverride = null)
        : this(new LocalApi(state), startPage, themeOverride)
    {
    }

    internal MainWindow(LocalApi api, string? startPage = null, string? themeOverride = null)
    {
        _api = api;

        // 主题必须在 InitializeComponent 之前定下来：XAML 里的 DynamicResource 会在加载时
        // 先解析一遍，字典里还没有键就会一路空着（不报错，但首帧是白的）。
        UiTheme.Load(themeOverride ?? api.SavedTheme);

        InitializeComponent();
        // ⚠️ 调色板不是"灌进窗口"就完事：页面（SysView / HardwareView …）里 cs 现建的
        //    控件在挂进窗口逻辑树之前就会 FindResource 画笔，只灌窗口会查不到（抛
        //    ResourceReferenceKeyNotFoundException + NamedObject→Brush 强转失败）。
        //    所以挂的是 UiTheme 那份**共享字典**（Resolve 里已经灌好），窗口和每个
        //    页面都合并它 —— 谁查都查得到，换主题也只要重灌那一份。
        UiTheme.AttachPalette(this);

        FitToScreen();
        RebuildNavGlow();
        BuildNav();
        BuildFooter();
        BuildChips();
        // 启动落点：--page（含 --ui-shot 的指定页）> presets.ui.start_page > 总览。
        // ⚠️ 只在这里读，不要挪到 Program 的 OpenUi：那条路同时负责"叫醒已有窗口"，
        //    把默认页传下去会让用户每次点托盘都被拽回启动页。
        ShowPage(startPage is not null && Meta.ContainsKey(startPage)
            ? startPage
            : _api.SavedStartPage is { } saved && Meta.ContainsKey(saved) ? saved : "dash");

        // ⚠️ 优先级必须是 Normal，**不能是 Background**（2026-12-13 改）：
        //    `Background` 的语义是"等所有更高优先级的工作都清空了再跑"，而 WPF 的
        //    合成 / 动画 / 布局每帧都在投 Normal 以上的工作 ⇒ 只要界面里有一处持续动画
        //    （叶轮、脉动、滚动），这条刷新时钟就会被**无限期饿着**。
        //    表现不是"卡死"（界面线程的心跳在 Send 优先级上照跳、窗口照拖），而是
        //    **页面永远停在打开那一刻的样子**：数字「读取中…」、按钮全是初始态、
        //    点下去什么都不会发生，日志里一个字都没有，只有重启进程才恢复。
        //    刷新是界面的唯一数据源，它该比渲染更早拿到机会。
        _timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = WarmupTick };
        _timer.Tick += OnTick;
        // 等全量帧的截止时刻从这里起算（见 _warmupDeadline 的注释）。
        _warmupDeadline = Environment.TickCount64 + 3000;

        // 界面心跳（见 UiHeartbeat）：1 秒一跳，卡住时后台那条线程会留下"卡了多久 + 卡在哪一步"。
        // ⚠️ 用 Send 优先级、独立于刷新定时器：刷新那套在忙的时候本来就会拖慢，
        //    拿它当心跳会把"页面在渲染"误报成"界面线程死了"。
        UiHeartbeat.Start();
        _beat = new DispatcherTimer(DispatcherPriority.Send) { Interval = TimeSpan.FromSeconds(1) };
        _beat.Tick += (_, _) => UiHeartbeat.Beat();
        // 同一条心跳节拍上再挂一个"刷新有没有跑"的巡查（见 SelfHealTick）：
        // 它在 Send 优先级、与刷新那条定时器互不相干，是刷新停摆时唯一还能自救的东西。
        _beat.Tick += (_, _) => SelfHealTick();
        _beat.Start();

        UiTheme.Changed += OnThemeChanged;
        // 主窗口关掉时把引导小窗一并收掉（不设 Owner，最小化 Q-Control 时它要继续浮着）
        Closed += (_, _) => { CloseGuideWindow(); UiHeartbeat.Reset(); };
        _ctorMs = _openClock.ElapsedMilliseconds;
        Loaded += (_, _) =>
        {
            _loadedMs = _openClock.ElapsedMilliseconds;
            _timer.Start();
            OnTick(null, EventArgs.Empty);          // 立刻出一帧，别让用户先看一秒"读取中…"
            PrewarmBacklight();
            if (themeOverride is null) ShowSilentUpdateResult();
        };
        // 上屏后按真实工作区夹一次：窗口要是比屏幕还大、顶边跑到屏幕上方，
        // 顶栏就点不到了 —— 而拖动只认顶栏，用户等于被锁死在坏状态里。
        // ⚠️ 必须等 ContentRendered：Loaded 那一刻窗口还没被系统定位（坐标是 -20000 哨兵），
        //    在那之前夹一次会把居中显示的窗口直接推到左上角。
        ContentRendered += (_, _) => ClampToWorkArea();
        // 缩放比例一改（100% ↔ 150%），WPF 会按新比例重排窗口，很容易整窗越界。
        // 等它排完再夹（Loaded 优先级），当场改会在这一步被它覆盖回去。
        DpiChanged += (_, _) =>
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ClampToWorkArea));
        Closed += (_, _) =>
        {
            _timer.Stop();
            _prewarmTimer?.Stop();      // 预热还没触发就关窗：别把一个定时器留在已关窗口上
            _prewarmTimer = null;
            DetachTheme();
        };
        StateChanged += (_, _) =>
        {
            SyncMaximizeGlyph();
            // 还原 / 最小化两个方向都立刻对齐一次：还原时页面要马上有数（不等下一整拍），
            // 最小化时 `Watched()` 一判就走早退分支（不续全量需求，采样回精简档）。
            // ⚠️ 不能只靠刷新定时器：它最坏要等一整拍，而"点了还原、页面还是读取中"
            //    正是用户看得见的延迟。见 OnTick 的判据注释。
            OnTick(null, EventArgs.Empty);
        };
        // 被点一下 / 从别的窗口切回来 = 一定有人在看：立刻补一帧。
        // 这同时是"窗口状态被判成最小化、其实人正看着"那条误判的自愈入口（见 Watched）。
        Activated += (_, _) => OnTick(null, EventArgs.Empty);
    }

    /// <summary>
    /// 安装器覆盖安装后第一次开窗：把安装器写回的结果说清楚
    /// （软件内静默更新与手动跑安装包走同一份交接文件）。
    /// 版本号比不上就如实报"没装成"；装上的是旧版或同版也不叫"更新完成"——
    /// 交接文件里带装前版本，只有真的变新才弹成功卡。
    ///
    /// ⚠️ 用弹窗而不是 toast：这一条是"你刚才点的安装到底成了没有"的唯一答复，
    ///    而开窗这一下用户往往正在看别处 —— 一行 2.6 秒就消失的提示等于没提示。
    ///    窗口本身由 Program 凭同一份交接结果自动打开（并落在「关于」页），见那边的注释。
    /// </summary>
    private async void ShowSilentUpdateResult()
    {
        var result = UpdateHandoff.ConsumeResult();
        if (result is null) return;

        var current = AppState.AppVersion;
        var target = result.Version.TrimStart('v', 'V');
        var ok = result.Ok && string.Equals(target, current, StringComparison.OrdinalIgnoreCase);
        if (!ok)
        {
            await UiDialog.UpdateResultAsync(this, false, current, result.Error, askStar: false);
            return;
        }

        // 装上了，但不是"更新"：同版重装 / 降级。结果已经消费掉，别再弹一张
        // 标题写着"更新完成"、徽章写着"已是最新版本"的假卡。
        if (!string.IsNullOrWhiteSpace(result.FromVersion)
            && !UpdateHandoff.IsNewer(target, result.FromVersion))
            return;

        var picked = await UiDialog.UpdateResultAsync(this, true, current, null, askStar: true);
        if (picked == "star") OpenStarPage();
    }

    /// <summary>
    /// 从更新完成卡片跳到仓库页点 Star。地址取自 UpdateChecker 那份唯一真源，
    /// 并且只放行 https —— 更新源被劫持时不能靠一张卡片把人送到别处。
    /// </summary>
    private void OpenStarPage()
    {
        var url = Updates.UpdateChecker.GitHubRepo;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https") return;
        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
            Toast(Loc.T("已在浏览器打开仓库页，Star 一下就收工"), true);
        }
        catch (Exception ex)
        {
            Toast(Loc.T("打不开浏览器：") + ex.Message, false);
        }
    }

    // ---------------------------------------------------------------- 窗口外观

    /// <summary>
    /// 空闲预热背光页的柔光遮罩。
    ///
    /// 为什么：本程序是**软件渲染**（见 <see cref="UiHost"/>），背光页键盘图的三区柔光
    /// 要靠一次高斯模糊（6 张遮罩，实测约 50ms）—— 那是一次性成本，但付在"点击侧栏
    /// 背光"的那一帧上就是肉眼可见的卡。挪到窗口显示后 1.2 秒（此时用户正在看总览页的
    /// 数字，不会注意），点进去就只剩构建页面本身。
    /// ⚠️ 只在**还没建过背光页**时预热：建过了说明遮罩早缓存好了，再算一遍纯浪费。
    /// </summary>
    private void PrewarmBacklight()
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(1200),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (ReferenceEquals(_prewarmTimer, timer)) _prewarmTimer = null;
            if (_pages.ContainsKey("light")) return;
            try { Controls.KeyboardView.Prewarm(); }
            catch { /* 预热失败不影响功能：真进页面时会再算一次 */ }
        };
        _prewarmTimer = timer;
        timer.Start();
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyRoundedCorners();
        // 最大化守卫要在窗口句柄就绪后装：否则最大化会连任务栏一起盖住，
        // 侧栏最底那颗「设置」被任务栏吃掉（见 MainWindow.Maximize.cs）。
        InstallMaximizeGuard();
        // 补回 WS_CAPTION：没有它 DWM 不播收栏动画（见 MainWindow.Caption.cs）。
        // 必须在安装最大化守卫之后 —— 那个钩子只关心 WM_GETMINMAXINFO，互不干扰。
        InstallCaptionGuard();

    }

    /// <summary>
    /// Win11 的窗口圆角（14px）。
    ///
    /// WindowStyle=None 的窗口默认是**直角**，不处理一眼就能看出别扭；
    /// DWM 的 DWMWA_WINDOW_CORNER_PREFERENCE(=33) 设成 ROUND(2) 就圆回来了，
    /// 系统阴影也会跟着回来。Win10 上没有这个属性，调用返回失败 —— 忽略，退回直角。
    ///
    /// ⚠️ 只能这样圆：`AllowsTransparency=true` + WPF 自己裁圆角会关掉硬件合成，
    ///    得不偿失（见 WindowChrome 那段注释）。
    /// </summary>
    private void ApplyRoundedCorners()
    {
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero) return;
            var round = 2;                       // DWMWCP_ROUND
            _ = DwmSetWindowAttribute(handle, 33, ref round, sizeof(int));
        }
        catch
        {
            // 圆角是锦上添花，拿不到就算了（Win10 / 被系统策略关掉）
        }
    }

    // ---------------------------------------------------------------- 构造

    /// <summary>
    /// 摆位：按**工作区**（扣掉任务栏）算，高度封顶 880，
    /// 窗口再高也只是多留白，不该把卡片拉成长条。
    /// </summary>
    private void FitToScreen()
    {
        // 窗口尺寸口径：宽的 62%、高的 84%（物理像素算完再按
        // 缩放折回逻辑单位；这里直接用 WorkArea 的逻辑尺寸，比例等价，且天然跟着 DPI 走）。
        // ⚠️ 别按"能放多大放多大"来：窗口一宽，卡片就被摊平、留白变多，
        //    观感反而不如那套比例紧凑。
        var area = SystemParameters.WorkArea;
        Width = Math.Max(MinWidth, Math.Round(area.Width * 0.62));
        Height = Math.Max(MinHeight, Math.Round(area.Height * 0.84));
        Left = area.Left + (area.Width - Width) / 2;
        Top = area.Top + (area.Height - Height) / 2;
        Console.WriteLine($"[win] FitToScreen area=({area.X:0},{area.Y:0},{area.Width:0}x{area.Height:0}) "
                          + $"→ {Width:0}x{Height:0} @({Left:0},{Top:0})");
    }

    /// <summary>
    /// 把窗口夹回它所在那块显示器的工作区：尺寸封顶、左上角夹进来。
    ///
    /// 为什么需要（2026-12-03 现场）：窗口一次变成了 1587×1080（工作区只有 1707×1019），
    /// 顶边还跑到了工作区上方 133 —— 顶栏整体在屏幕外。而拖动只认顶栏，抓不到顶栏就
    /// **再也没有任何手段把窗口弄回来**，用户看到的就是"窗口异常变大、顶栏消失、拖不动"。
    /// 来源可能是缩放比例变化、Aero Snap、多屏拔插或拖拽本身，逐条堵不如把结果兜住。
    ///
    /// 只做两件事：比工作区大就收到工作区；越界就夹回来。用户自己拉大的窗口只要不越界
    /// 就原样保留 —— 这不是"重置窗口大小"。
    ///
    /// ⚠️ 必须上屏后调用（Loaded / DpiChanged）：构造期窗口还没绑定 DPI，
    ///    那会儿算出来的工作区口径跟最终显示的不是同一把尺。
    /// ⚠️ 位置一律用**真实矩形**推（PointToScreen 反算），不读 Left/Top 属性：
    ///    WindowStartupLocation=CenterScreen 时，窗口首次显示前这两个属性是 WPF 的
    ///    哨兵值（-20000），拿它去夹会把居中显示的窗口一把推到左上角。
    /// ⚠️ 按"窗口中心落在哪块屏"取工作区，不能用 SystemParameters.WorkArea ——
    ///    后者永远给主屏，副屏上的窗口会被一把拽回主屏（见 WorkAreaUnder）。
    /// </summary>
    private void ClampToWorkArea()
    {
        if (!IsLoaded || ActualWidth <= 0 || ActualHeight <= 0) return;
        // 最大化 / 最小化态没有"自己的矩形"可夹（改 Width 还会把它拽回 Normal），直接放过。
        if (WindowState != WindowState.Normal) return;

        var toDip = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice
                    ?? Matrix.Identity;
        var origin = toDip.Transform(PointToScreen(new Point(0, 0)));          // 窗口左上（DIP，真值）
        // WPF 在窗口显示前把位置记成哨兵值（-20000）：这时还没定位，夹了只会把它推走。
        if (Math.Abs(origin.X) > 10000 || Math.Abs(origin.Y) > 10000) return;
        var work = WorkAreaDip(PointToScreen(new Point(ActualWidth / 2, 20))); // 窗口中心在哪块屏
        if (work.Width < 200 || work.Height < 200) return;                     // 拿不到就什么都不做

        var width = Math.Min(ActualWidth, work.Width);
        var height = Math.Min(ActualHeight, work.Height);
        var left = Math.Clamp(origin.X, work.Left, Math.Max(work.Left, work.Right - width));
        var top = Math.Clamp(origin.Y, work.Top, Math.Max(work.Top, work.Bottom - height));

        // 只在真的越界时才写回：改 Width/Height 会重排整页，没必要每拍都动。
        var moved = false;
        if (Math.Abs(width - ActualWidth) > 0.5) { Width = width; moved = true; }
        if (Math.Abs(height - ActualHeight) > 0.5) { Height = height; moved = true; }
        if (Math.Abs(left - origin.X) > 0.5) { Left = left; moved = true; }
        if (Math.Abs(top - origin.Y) > 0.5) { Top = top; moved = true; }

        // 只有动手了才记一行：正常启动不该在日志里刷噪音。
        if (moved)
            Console.WriteLine(Loc.T($"[win] 窗口越界已夹回：{ActualWidth:0}x{ActualHeight:0} @({origin.X:0},{origin.Y:0})")
                              + $" → work({work.Left:0},{work.Top:0},{work.Width:0}x{work.Height:0})");
    }

    /// <summary>设备像素点落在哪块显示器上，把那块的工作区换算成 DIP（拿不到就退回主屏）。</summary>
    private Rect WorkAreaDip(Point devicePoint)
    {
        if (!WorkAreaUnder(devicePoint, out var dev)) return SystemParameters.WorkArea;
        var toDip = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice
                    ?? Matrix.Identity;
        var tl = toDip.Transform(dev.TopLeft);
        var br = toDip.Transform(dev.BottomRight);
        return new Rect(tl, br);
    }

    private void BuildNav()
    {
        var nav = VisibleMainNav.ToList();
        for (var i = 0; i < nav.Count; i++)
        {
            // 每项占一个等高行 ⇒ 与 CSS 的 justify-content:space-evenly 同一个观感
            NavHost.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var button = MakeNavButton(nav[i]);
            Grid.SetRow(button, i);
            NavHost.Children.Add(button);
        }
    }

    private ToggleButton MakeNavButton(NavSpec spec)
    {
        var icon = UiKit.Icon(spec.Icon, 21);
        _navIcons[spec.Key] = icon;
        var content = new StackPanel { Orientation = Orientation.Vertical };
        content.Children.Add(icon);
        content.Children.Add(new TextBlock
        {
            Text = spec.Label,
            FontSize = 11.5,
            // 7 而不是 5：选中时图标挂着 BlurRadius=10 的发光（见 RebuildNavGlow），
            // 只留 5 的话光晕会压到字上，看着像"字被图标盖住"。7 给光晕留出余量。
            Margin = new Thickness(0, 7, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
        });

        // 「有新版本」的点：挂在「关于」那一项的图标右上角（2026-11-30 用户要求）。
        // ⚠️ 为什么挂在**侧栏**而不是只标关于页里那颗按钮：人平时不看关于页，
        //    只在关于页里标一颗点等于"自己告诉自己"。侧栏是常驻的，跨页看得见。
        // ⚠️ 为什么用 Grid 包一层：ContentPresenter 居中排的是"内容"，
        //    点必须盖在图标角上 —— 直接塞进纵向 StackPanel 会多出一行高度，
        //    侧栏每一项的 62px 节奏就乱了。
        // ⚠️ 颜色用 AccBrush（与关于页「有新版本」那一行同一支强调色），
        //    **不是** HotBrush：红/橙在本产品里表示"出事了"，新版本不是故障。
        var host = new Grid();
        host.Children.Add(content);
        if (spec.Key == "about")
        {
            var dot = new System.Windows.Shapes.Ellipse
            {
                Width = 8,
                Height = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                // 负右缩进：点要落在图标右上方**外侧**，压在笔画上会像图标缺了个角。
                // 描一圈侧栏底色，跟图标的描边分开（背景色一变就看不出这是"挂在角上的点"）。
                // 描边只留 1px：1.5px 时深色主题下这一圈会吃掉大半个点，看着像一弯月牙。
                Margin = new Thickness(0, 1, -5, 0),
                StrokeThickness = 1,
                Visibility = Visibility.Collapsed,
                ToolTip = Loc.T("有新版本：点开「关于」看更新说明"),
            };
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccBrush");
            dot.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "RailBrush");
            host.Children.Add(dot);
            _navBadge = dot;
        }

        var button = new ToggleButton
        {
            Content = host,
            Style = (Style)FindResource("NavItem"),
            Focusable = false,
            Tag = spec.Key,
            // 高度**不在这里写**：由 NavItem 里的 MinHeight 定下限（62 = 21 图标 + 7 间距 +
            // 16 文字 + 上下 9 内边距），内容说了算。写死 Height 会比内容还矮，
            // 标签就贴着胶囊下沿。
            // 为什么还要 VerticalAlignment=Center：行是等高的（space-evenly 的等价物），
            // 不居中的话按钮被拉满整行，选中态的淡蓝底就变成一条通高色块。
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) => ShowPage(spec.Key);
        _nav[spec.Key] = button;
        return button;
    }

    private void BuildFooter()
    {
        // 底部区 = 分割线 → 月亮 → 关于 → 设置。上 8 / 条目间 7。
        // （border-top 之后 padding-top:10，条目之间 gap:7）。
        // ⚠️ 别用**零间距**：那样底下三颗紧贴着叠在一起，和上面 6 个业务入口的
        //    舒展节奏对不上，看着像"挤在角落"。
        const double footGap = 7;

        // 分割线用 DynamicResource：侧栏是**常驻**的，抓 PaletteBrush 实例会在切主题后
        // 留下一根深色线（浅色下尤其突兀）。
        // 上 8：分割线跟上面最后一个入口之间要留气口，否则它像被"挤"上去贴着「硬件」；
        //       下 10 = 底部区的上沿内边距。
        var footRule = new Border { Height = 1, Margin = new Thickness(0, 8, 0, 10) };
        footRule.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        FootHost.Children.Add(footRule);

        _themeButton = new Button
        {
            Style = (Style)FindResource("RailButton"),
            ToolTip = Loc.T("切换白天 / 黑夜模式"),
            Margin = new Thickness(0, 0, 0, footGap),
        };
        _themeButton.Click += (_, _) => ToggleTheme();
        FootHost.Children.Add(_themeButton);
        UpdateThemeIcon();

        for (var i = 0; i < FootNav.Length; i++)
        {
            var button = MakeNavButton(FootNav[i]);
            // 最后一颗不留底边距：多出来的那段会变成侧栏底部的空档
            button.Margin = new Thickness(0, 0, 0, i == FootNav.Length - 1 ? 0 : footGap);
            FootHost.Children.Add(button);
        }
    }

    private void BuildChips()
    {
        BuildLanguageChip();
        // 顺序：CPU / GPU / 风扇 / EC，警告类跟在后面（默认隐藏）
        ChipHost.Children.Add(UiKit.Chip(this, "CPU", out _chipCpu));
        _chipGpuHost = UiKit.Chip(this, "GPU", out _chipGpu);
        ChipHost.Children.Add(_chipGpuHost);
        _chipFanHost = UiKit.Chip(this, Loc.T("风扇"), out _chipFan);
        ChipHost.Children.Add(_chipFanHost);
        ChipHost.Children.Add(UiKit.Chip(this, "EC", out _chipEc));

        _warnAdmin = WarnChip(Loc.T("⚠ 需管理员"),
            Loc.T("非管理员：EC 写入会被接受却不生效，所以写操作一律被拒。\n")
            + Loc.T("点这里可以以管理员身份重启（会弹一次 UAC，同意后窗口自动重开）。"));
        // 徽章本身就是入口：只读实例上唯一该给的动作就是"换成管理员再来一遍"。
        // 实现在 MainWindow.Elevate.cs（partial），这里只接线。
        _warnAdmin.Cursor = Cursors.Hand;
        _warnAdmin.MouseLeftButtonUp += (_, _) => AskElevate();
        _warnDevice = WarnChip(Loc.T("⚠ 写入未验证 · 只读"),
            Loc.T("这台机型的写入没有经过作者复核，或「EC 控制」被关掉：写操作一律 403。")
            + Loc.T("\n文案与提示按 status.device 现算（见 UpdateChips），这里只是初始值。"));
        _warnStale = WarnChip(Loc.T("⚠ 数据未更新"),
            Loc.T("硬件采样暂未更新，显示的读数可能来自上一帧。恢复采样后这条提示会自动消失。"));

        // 顺序放在最后：它比"数据未更新"更具体（不是采样坏了，是我们主动停手）。
        _warnEcShare = WarnChip(Loc.T("⚠ 原厂占用 EC"),
            Loc.T("原厂控制中心正在运行，它和本程序共用同一条 EC 通道（WMI 的单槽缓冲区，没有跨进程锁）：")
            + Loc.T("两边同时发命令会互相顶掉 —— 轻则两边都读不到数，重则 EC 卡在半条命令上，")
            + Loc.T("关机/重启只能长按电源键。\n")
            + Loc.T("所以控制中心已**暂停全部 EC 通信**（读也不发），退出原厂软件后立刻自动恢复。\n")
            + Loc.T("点这里退出原厂软件（只结束它的进程与 OSD 服务，不动它的开机自启设置）。\n")
            + Loc.T("不想每次开机都再退一次：设置 ›「原厂软件」里有「抑制原厂开机自启」和")
            + Loc.T("「启动时自动退出原厂软件」两颗开关。"));
        _warnEcShare.Cursor = Cursors.Hand;
        _warnEcShare.MouseLeftButtonUp += (_, _) => StopVendorFromChip();
    }

    /// <summary>
    /// 顶栏语言切换胶囊：中文界面显示「English」，英文界面显示「中文」。
    /// 语言下拉藏在设置页里，中文界面的外文用户找不到入口，所以顶栏常驻一个一键切换。
    /// </summary>
    private void BuildLanguageChip()
    {
        var label = new TextBlock
        {
            Text = Loc.IsEnglish ? "中文" : "English",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "AccBrush");

        var chip = new Border
        {
            Style = (Style)FindResource("Chip"),
            Child = label,
            Cursor = Cursors.Hand,
            ToolTip = "切换界面语言 / Switch language",
        };
        chip.MouseLeftButtonUp += LanguageChip_Click;
        ChipHost.Children.Insert(0, chip);
    }

    private bool _langBusy;

    private async void LanguageChip_Click(object sender, MouseButtonEventArgs e)
    {
        if (_langBusy) return;
        _langBusy = true;
        try
        {
            var target = Loc.IsEnglish ? "zh" : "en";
            var result = await Task.Run(() => _api.Post("/api/app/settings",
                new JsonObject { ["language"] = target }));
            if (!result.Ok)
            {
                Toast(result.Why("保存失败"), false);
                return;
            }
            // 后端已切好进程内语言；重建窗口并留在当前页。
            _ = Dispatcher.BeginInvoke(new Action(() => UiEntry.Reload(_lastPage)));
        }
        finally { _langBusy = false; }
    }

    private Border WarnChip(string text, string tip)
    {
        var chip = new Border
        {
            Style = (Style)FindResource("ChipWarn"),
            Child = new TextBlock { Text = text, Style = (Style)FindResource("ChipWarnText") },
            ToolTip = tip,
            Visibility = Visibility.Collapsed,
        };
        ChipHost.Children.Add(chip);
        return chip;
    }

    // ---------------------------------------------------------------- 翻页

    /// <summary>切页。internal 是因为 UiHost 要在"窗口已经开着"时把指定页顶上来。</summary>
    internal void ShowPage(string key)
    {
        // 背光页在这台机器上不存在（档案没声明 0x0100，见 VisibleMainNav）⇒ 落到总览。
        // 入口不止侧栏：--page light、上次停留的页、托盘菜单都会点名它。
        if (key == "light" && !_api.BacklightWritable) key = "dash";

        if (!Meta.TryGetValue(key, out var meta)) return;

        // 切页是同步渲染（首次进页还要建整棵可视树）；卡住时这行说明是哪一页（见 UiHeartbeat）
        UiHeartbeat.Phase(Loc.T("切页：") + meta.Title);

        _lastPage = key;          // 提权重启时用，见 MainWindow.Elevate.cs
        // 重复点当前这一项（侧栏已选中）不算翻页：刷新照做，但**不要再播一次转场** ——
        // 那看起来像"闪了一下"，而不是"切过去了"。
        var changed = _current != key;
        _current = key;
        SyncUpdateBadge();       // 人已经站在关于页：这颗点没有意义了，立刻熄

        foreach (var (name, button) in _nav)
        {
            var on = name == key;
            button.IsChecked = on;
            // 选中项图标发光：CSS 那边是 filter: drop-shadow(0 0 6px rgba(77,214,255,.55))
            if (_navIcons.TryGetValue(name, out var icon))
                icon.Effect = on ? _navGlow : null;
        }

        PageTitle.Text = meta.Title;
        PageDesc.Text = meta.Desc;

        if (!_pages.TryGetValue(key, out var view))
        {
            // 首次进入某页要现建整棵可视树（性能页/散热页最重）。超过 60ms 才记一行：
            // 正常情况这条日志是安静的，只有**真的慢**才会冒出来 —— 以后有人说
            // "翻页卡一下"，先看日志里有没有这行，再决定要不要动那一页的构造。
            var started = Environment.TickCount64;
            view = CreatePage(key);
            _pages[key] = view;
            var cost = Environment.TickCount64 - started;
            if (cost >= 60) Console.WriteLine(Loc.T($"[ui] 首次构建 {key} 页 {cost} ms"));
        }
        else if (changed)
        {
            // 再次进入「切页时拉一次」的页 ⇒ 刷新（因为这些内容在变：
            // 日志尾巴在长、后台采集可能已经跑完、区间记录状态可能变了）
            // ⚠️ 只有 about / hw 是"切页拉一次"的页；其它页每秒都在吃快照，
            //    切页时再拉一遍纯属重复请求（电源计划列表、原厂进程要查 COM）。
            if (key == "about") _about?.Refresh();
            else if (key == "hw") _hw?.Refresh();
        }

        // ⚠️ 必须在 Refresh 之前把共享调色板挂到页面上：页面这时的控件还没进窗口
        //    逻辑树，FindResource("TxtBrush"/"DimBrush") 一路查到空会连抛两条异常。
        //    挂上去之后页面自己的字典里就有画笔，与树无关。
        UiTheme.AttachPalette(view);

        PageHost.Content = view;
        // 切进来立刻刷一帧，不等下一次 tick（否则有一秒空白/旧值）
        RefreshCurrent();
        // 翻页**没有转场**（2026-10-28 用户要求删掉全部装饰动效）：点了就到位。
        // 这里以前有一条只动顶栏的淡入+位移，取舍反复过（整页淡入太贵 → 只动顶栏 →
        // 嫌不明显 → 全删），结论是不要。别再加回来。
        // 重复点当前这一项 = 让这一页重新加载一次（用户拿它当 F5：插了 U 盘、
        // 装完驱动、在系统里改过电源计划之后，不用切到别的页再切回来）。
        // 快照上面已经刷过一帧，这里补的是各页自己的"一次性数据"。
        if (!changed)
        {
            RefreshPage(key);
            // 刷新得让人**看得见**：这一页上的数字本来就一秒一变，光重拉数据等于什么都没发生。
            // 没有动画可播了，所以提示条是唯一反馈 —— 别删。
            Toast(meta.Title + Loc.T(" · 已刷新"), ok: true, ms: 1500);
        }
    }

    /// <summary>
    /// 重新加载某一页自己的"一次性数据"（机型档案 / 原厂进程 / 电源计划列表 / 曲线）。
    /// 快照（每秒那一份 `/api/status`）**不在这里刷** —— 由 <see cref="RefreshCurrent"/> 负责。
    ///
    /// 只有「重复点击侧栏当前项」这一条路径会走到这里。切页进入时的加载时机不同
    /// （各页在 Loaded 里做，about / hw 由 <see cref="ShowPage"/> 的 changed 分支触发），
    /// 别把两处合并 —— 那些页的首次加载本来就早于这里。
    /// 总览页不在列：它没有一次性数据，快照与历史图每秒都在重铺。
    /// </summary>
    private void RefreshPage(string key)
    {
        switch (key)
        {
            case "perf": _perf?.Refresh(); break;
            case "cool": _cool?.Refresh(); break;
            case "light": _light?.Refresh(); break;
            case "sys": _sys?.Refresh(); break;
            case "hw": _hw?.Refresh(); break;
            case "about": _about?.Refresh(); break;
            case "set": _set?.Refresh(); break;
            default: break;      // dash：RefreshCurrent 已经是它的刷新
        }
    }

    private FrameworkElement CreatePage(string key)
    {
        if (key == "dash")
        {
            _dash = new DashView(_api);
            return _dash;
        }
        if (key == "perf")
        {
            _perf = new PerfView(_api);
            return _perf;
        }
        if (key == "cool")
        {
            _cool = new CoolView(_api);
            return _cool;
        }
        if (key == "light")
        {
            _light = new LightView(_api);
            return _light;
        }
        if (key == "sys")
        {
            _sys = new SysView(_api);
            return _sys;
        }
        if (key == "hw")
        {
            _hw = new HardwareView(_api);
            return _hw;
        }
        if (key == "about")
        {
            _about = new AboutView(_api);
            return _about;
        }
        if (key == "set")
        {
            _set = new SettingsView(_api);
            return _set;
        }
        // Meta 里有的键上面全覆盖了；走到这里只可能是调用方传了野键
        throw new ArgumentOutOfRangeException(nameof(key), key, Loc.T("MainWindow.Meta 里没有这一页"));
    }

    // ---------------------------------------------------------------- 每秒刷新

    private void OnTick(object? sender, EventArgs e)
    {
        // ⚠️ 最小化 = 没人在看（2026-12-09）：不续全量快照的需求窗口，采样线程回到精简档
        //    （那才是"窗口关着"的本意），顶栏与页面也一并不刷 —— 反正看不见。
        //    只留两件与可见性无关的事：引导弹窗是独立窗口，可能正开着；更新徽章降频对一次。
        //
        // ⚠️ 判据是 `Watched()` 而不是单看 WindowState（2026-12-13）：窗口状态在某些
        //    窗口时序下会与"实际看不看得见"不一致，而这条早退是**静默**的 ——
        //    一旦误判，页面就永远停在打开那一刻（数字「读取中…」、点什么都没反应），
        //    日志里连一行都没有。所以：被点过/切到前台（IsActive）一律照刷，
        //    并且连续跳过够久要留一行证据（见下面的 _skippedTicks）。
        if (!Watched())
        {
            SyncGuideWindow();
            if (++_badgeTicks % 8 == 0) SyncUpdateBadge();
            if (++_skippedTicks == 60 && Environment.TickCount64 - _skipLoggedAt >= 300_000)
            {
                _skipLoggedAt = Environment.TickCount64;
                Console.WriteLine(Loc.T($"[ui] 窗口被判为最小化已 60 拍，暂停刷新")
                                  + $"（WindowState={WindowState} / IsActive={IsActive} / IsVisible={IsVisible}）");
            }
            return;
        }
        _skippedTicks = 0;

        // 窗口开着还在看 = 采样线程要继续出全量快照（关窗后走精简档）
        _api.KeepUiAlive();

        // 下面每一段都打一个步骤标记：界面线程卡死之后，只有这些标记能说明"停在哪一段之后"
        //（见 UiHeartbeat；一个 Phase 分不清"卡在这一段里"与"下一段根本没开始"）。
        UiHeartbeat.Step(Loc.T("刷新:读快照"));
        // ⚠️ 只有总览页允许拿"精简帧"当首帧（见 LocalApi.Status）：它要的字段精简帧里全有。
        //    别的页不许 —— 系统页会先闪一下"只读 / 未读到"（缺 device / disk_info），
        //    宁可多等半秒，也不能让界面说一句假话。
        var status = _api.HasState ? _api.Status(allowPartial: _current == "dash") : null;
        // 拿不到数据（采样这一拍失败 / 全量帧还没到）时也要把 150 ms 的探针收住：
        // 空转 6.7 次/秒只会白烧 CPU，而且这一拍本来就没有新东西可画。
        // 收住不影响恢复 —— 数据一到就是下一拍的事（500 ms）。
        if (status is null && Environment.TickCount64 > _warmupDeadline && _timer.Interval != IdleTick)
            _timer.Interval = IdleTick;
        UiHeartbeat.Step(Loc.T("刷新:顶栏"));
        UpdateChips(status);
        UiHeartbeat.Step(Loc.T("刷新:页面"));
        Push(status);

        // 拿到第一帧真数据 ⇒ 回到 1 秒一拍（之前是 150ms 的"等首帧"节奏，见 WarmUp）
        // ⚠️ 没有数据源（截图 / 自检 / 初始化失败）时也要收住节奏，否则它一直 150ms 空转。
        // ⚠️ 2026-12-11：首帧可能是精简帧（见 LocalApi.Status）。那时只是"先有数可看"，
        //    节奏继续留在 150ms 等全量帧 —— 否则补全要多等半秒到一秒。
        UiHeartbeat.Step(Loc.T("刷新:首帧"));
        if (status is not null) MarkFirstData(partial: _api.LastWasPartial);
        else if (!_api.HasState) MarkFirstData(hasData: false);

        // auto 模式下才真的读注册表；其它模式这行什么都不做
        UiHeartbeat.Step(Loc.T("刷新:主题"));
        UiTheme.PollSystem();
        UiHeartbeat.Step(Loc.T("刷新:引导窗"));
        SyncGuideWindow();

        // 「有新版本」的点：每 4 拍（约 2 秒）对一次。
        // 后端那份快照是内存拼的、不发请求，但也没必要半秒解析一次 JSON ——
        // 自动检查一天一次，手动检查几秒出结果，2 秒的滞后用户看不出来。
        UiHeartbeat.Step(Loc.T("刷新:更新徽章"));
        if (++_badgeTicks % 4 == 0) SyncUpdateBadge();

        // 上次崩溃（蓝屏 / 显卡驱动反复重置）导致超频 / 降压被自动关闭：进场弹一次。
        // ⚠️ 不弹的话用户只会看到开关自己变灰 —— 会以为"设置丢了"，而告警躺在关于页没人翻。
        // 只弹一次：这是"解释一件事"，不是持续告警（持续的那条在关于页「硬件防护」里）。
        if (!_crashNoteShown && _api.CrashDemoteNote is { Length: > 0 } crashNote)
        {
            _crashNoteShown = true;
            UiHeartbeat.Step(Loc.T("刷新:崩溃提示"));
            Toast(crashNote, ok: false, ms: 8000);
        }

        // 上一次运行卡到"停止自救"了（见 AppState.SelfHealNote）：同样进场弹一次。
        // 这条比"崩没崩"更重要 —— 停手意味着自动重启已经不再兜底，用户必须知道要反馈。
        if (!_selfHealNoteShown && _api.SelfHealNote is { Length: > 0 } healNote)
        {
            _selfHealNoteShown = true;
            UiHeartbeat.Step(Loc.T("刷新:自救提示"));
            Toast(healNote, ok: false, ms: 12_000);
        }
        UiHeartbeat.Step(Loc.T("刷新:空闲"));
        _lastTickAt = Environment.TickCount64;
    }

    /// <summary>
    /// 「有人在看吗」—— 这一拍该不该刷新的唯一判据。
    ///
    /// 最小化 = 没人看（采样线程据此回到精简档，见 `AppState.DemandFullSnapshot`）；
    /// 但**被点过 / 刚被切到前台**（<see cref="UIElement.IsActive"/>) 时一定有人看，
    /// 这时即使窗口状态还写着最小化也照刷 —— 那正是 2026-12-13 用户报的那个形态：
    /// 「窗口能拖能最小化、标题正常，页面却永远停在读取中…、点什么都没反应」。
    /// </summary>
    private bool Watched() => WindowState != WindowState.Minimized || IsActive;

    /// <summary>
    /// 刷新时钟的**自救巡查**（挂在 1 秒心跳节拍上，Send 优先级）。
    ///
    /// 为什么需要（2026-12-13）：界面的全部数据都从 <see cref="OnTick"/> 进来，而它只由
    /// 一条 DispatcherTimer 驱动。那条时钟一旦被饿住（Background 优先级 + 持续动画）、
    /// 或者被"最小化"早退误判，页面就**永久**停在打开那一刻：数字「读取中…」、
    /// 按钮全是初始态、点下去连命令都不会发出去，而界面线程本身是活的（心跳照跳、
    /// 窗口照拖），日志里也一个字都没有 —— 用户唯一的出路是退出重开。
    /// 这条巡查只看一件事：**窗口有人看着，却已经 3 秒没刷新** ⇒ 强制补一帧并留一行日志。
    /// </summary>
    private void SelfHealTick()
    {
        if (!Watched()) return;

        var gap = Environment.TickCount64 - _lastTickAt;
        if (gap < 3000) return;

        if (Environment.TickCount64 - _healLoggedAt >= 60_000)
        {
            _healLoggedAt = Environment.TickCount64;
            Console.Error.WriteLine(Loc.T($"[ui] 刷新已停 {gap / 1000} 秒（窗口可见）⇒ 强制补一帧")
                                    + $"（WindowState={WindowState} / IsActive={IsActive}）");
        }
        OnTick(null, EventArgs.Empty);
    }

    /// <summary>
    /// 侧栏「关于」那颗「有新版本」的点：
    /// **后端说 newer 且这次会话还没看过** 才亮。
    ///
    /// 「看过」= 进过关于页（那一行的圆点、强调色和「有新版本 x.y.z」都在，
    /// 人到了就算通知到了）或者点开过更新说明 —— 两者都发生在关于页，所以这里
    /// 只用判断当前页是不是 about，不必再单独记"弹窗看过"。
    ///
    /// ⚠️ 状态一旦不再是 newer（已是最新 / 检查失败 / 还没查）就把「看过」清零：
    ///    否则装完这一版之后，同一个进程里再真的出新版就不提示了。
    /// ⚠️ 只读 <see cref="LocalApi.Update"/> 这份内存快照 —— 别在这里发起检查，
    ///    侧栏常驻，网络请求必须由「开窗自动查一次」或用户点按钮触发。
    /// </summary>
    private void SyncUpdateBadge()
    {
        if (_navBadge is null) return;      // 截图 / 纯桩模式没有关于页

        var state = _api.Update()?.State;
        if (state != "newer")
        {
            _updateSeen = false;
            ShowNavBadge(false);
            return;
        }

        if (_current == "about") _updateSeen = true;
        ShowNavBadge(!_updateSeen);
    }

    private void ShowNavBadge(bool on)
        => _navBadge!.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// 引导弹窗的开关：**轮到用户操作时**才浮出来（观察真开始），观察一结束收掉。
    /// 采集前那 30 多秒（读机型 / 采样 / 读显卡）不弹 —— 那时用户没东西可点，
    /// 一个置顶空窗只会压在原厂窗口上面；那段进度由关于页的四段进度条交代。
    /// 不设 Owner（最小化主窗口时小窗要留在原厂窗口上面），所以关窗时显式收一次。
    /// </summary>
    private void SyncGuideWindow()
    {
        var g = _api.GuideView;
        var active = g?["active"] is JsonValue av && av.TryGetValue<bool>(out var a) && a;
        var observing = g?["phase"] is JsonValue pv && pv.TryGetValue<string>(out var phase)
                        && phase == "observe";
        if (!active || !observing)
        {
            CloseGuideWindow();
            return;
        }
        if (_guideWindow is not null) return;

        try
        {
            _guideWindow = new GuideWindow(_api);
            _guideWindow.Show();     // ShowActivated=False：不抢原厂窗口的焦点
        }
        catch (Exception ex)
        {
            _guideWindow = null;
            Console.Error.WriteLine(Loc.T($"[WARN] 引导弹窗没打开：{ex}"));
        }
    }

    private void CloseGuideWindow()
    {
        var w = _guideWindow;
        _guideWindow = null;
        if (w is null) return;
        try { w.Close(); } catch { /* 会话结束时可能已经跟着 Dispatcher 收掉了 */ }
    }

    /// <summary>刚切进来的页立刻刷一帧（各页自己决定要不要这份快照）。</summary>
    private void RefreshCurrent()
        => Push(_api.HasState ? _api.Status(allowPartial: _current == "dash") : null);

    /// <summary>
    /// 把这一秒的快照交给**当前页**，其它页一律不碰。
    ///
    /// 为什么这条很重要：早先这里是"所有已构造的页挨个 Update"，而 Update 不是纯赋值 ——
    /// 性能页会顺手起后台任务查 NVML（每 5 拍一次）、设置页会枚举进程查原厂软件、
    /// 散热页会重算曲线画布。于是**翻过的页越多，当前页越卡**：点满 6 页之后，每秒
    /// tick 里要做 6 份完整的渲染工作，而屏幕上只显示其中一份。
    /// 界面只显示一页，那就只刷一页；切回来时 <see cref="RefreshCurrent"/> 会给它
    /// 补一帧新的，显示效果完全一样。
    ///
    /// ⚠️ 「系统」「硬件」「关于」三页不在 switch 里：它们不吃每秒快照
    ///    （硬件/关于是切进来时自己拉一次的，见 <see cref="SysView"/> 那两页的 Refresh）。
    /// </summary>
    private void Push(StatusDto? status)
    {
        switch (_current)
        {
            case "dash": _dash?.Update(status, _api.HasState ? _api.History() : null); break;
            case "perf": _perf?.Update(status); break;
            case "cool": _cool?.Update(status); break;
            case "light": _light?.Update(status); break;
            case "sys": _sys?.Update(status); break;
            case "set": _set?.Update(status); break;
            default: break;      // hw / about / 还没翻页
        }
    }

    /// <summary>顶栏胶囊与警告。</summary>
    private void UpdateChips(StatusDto? status)
    {
        if (_chipCpu is null || _chipGpu is null || _chipFan is null || _chipEc is null) return;
        UpdateStaleChip();

        if (status is null)
        {
            // 还没出第一帧/快照读不到：整排胶囊先摆出来但写「--」（这是"读取中"，
            // 不是"这台机器没有"—— 有数据和没数据必须能分清，见下面的收起逻辑）
            _chipCpu.Text = "--";
            _chipGpu.Text = "--";
            _chipFan.Text = "--";
            _chipEc.Text = Loc.T("不可用");
            ShowChip(_chipGpuHost, true);
            ShowChip(_chipFanHost, true);
            if (_warnAdmin is not null) _warnAdmin.Visibility = Visibility.Collapsed;
            if (_warnDevice is not null) _warnDevice.Visibility = Visibility.Collapsed;
            if (_warnEcShare is not null) _warnEcShare.Visibility = Visibility.Collapsed;
            return;
        }

        var ec = status.Ec;
        var cpu = status.Cpu;
        var gpu = status.Gpu;

        _chipCpu.Text = ec?.CpuTemp is long temp
            ? temp.ToString(CultureInfo.InvariantCulture) + "°C · " + Fmt(cpu?.Usage) + "%"
            : Fmt(cpu?.Usage) + "%";

        // ⚠️ 没数就**整颗收起来**，不留「GPU --」「风扇 --」（用户定的规矩：
        //    数据不可用整行隐藏）。这两颗最容易被未适配机型 / 集显直连触发；
        //    2026-11-02 用 `--device quanta-gmwmi-generic` 预览时第一次看见空壳。
        // ⚠️ 2026-11-07：核显回退只给占用率、没有温度 ⇒ 不能再用「--°C · 13%」，
        //    有哪项写哪项，两项都没有才收起（见 GpuChipText）。
        var gpuChip = gpu?.Available == true ? GpuChipText(gpu) : "";
        _chipGpu.Text = gpuChip;
        ShowChip(_chipGpuHost, gpuChip.Length > 0);

        var fanOk = ec?.Fan1Rpm is not null || ec?.Fan2Rpm is not null;
        _chipFan.Text = fanOk ? FanText(ec) : "";
        ShowChip(_chipFanHost, fanOk);

        // 「已连接 / 不可用」之外还要有第三种：**通道让给原厂了**。
        // 写成"不可用"会让人以为 EC 坏了（那是要报障的事），实际是我们主动停手。
        var contended = ec?.Contended == true;
        _chipEc.Text = contended
            ? Loc.T("原厂占用")
            : status.EcAvailable == true ? Loc.T("已连接") : Loc.T("不可用");

        if (_warnEcShare is not null)
            _warnEcShare.Visibility = contended ? Visibility.Visible : Visibility.Collapsed;

        if (_warnAdmin is not null)
            _warnAdmin.Visibility = status.Env?.Admin == false ? Visibility.Visible : Visibility.Collapsed;
        if (_warnDevice is not null)
        {
            var dev = status.Device;
            // ⚠️ 几种"写不了"必须分开说（2026-11-12 修）：以前这颗胶囊的文案是写死的
            //    「机型未适配 · 只读」，而它的显示条件只是 `writes_allowed == false` ——
            //    用户在设置页把「EC 控制」关掉一次，一台**已适配**的机器就会被挂上
            //    "机型未适配"，看着像识别失败了。
            //
            // ⚠️ 2026-12-08 加一层：`machine_trusted == false` 时 EC 是**一个字节都不发**的
            //    （读也不发）。这类机器可能显示 verified=true（档案按模具家族认领，隐星 G15
            //    就是这种情况），但写入口和读数其实都没开 —— 必须单独说，别混成"EC 控制已关闭"。
            var show = dev is not null
                       && (dev.WritesAllowed == false || dev.MachineTrusted == false);
            if (show)
            {
                var (text, tip) = dev!.EcCapable != true
                    ? (Loc.T("⚠ 无 EC 命令表 · 只读"),
                       Loc.T("本机识别到的机型没有 EC 命令表，控制中心不会向 EC 写入任何东西。"))
                    : dev.MachineTrusted == false
                        ? (Loc.T("⚠ 未适配机型 · EC 已停用"),
                           Loc.T("此机型尚未完成适配（机型档案未在本机标定）。为避免与固件争用 EC 通道，")
                           + Loc.T("控制中心已停用全部 EC 读写（含读取）：风扇转速、键盘背光与性能模式暂不可用。\n")
                           + Loc.T("请在「关于 › 机型适配」中执行「一键采集」，完成后重启本程序即可启用。"))
                        : dev.Verified == true
                            ? (Loc.T("⚠ EC 控制已关闭 · 只读"),
                               Loc.T("设置页「EC 控制」这颗开关被关掉了：风扇 / 背光 / 性能档都不会下发。\n")
                               + Loc.T("重新打开后会立刻恢复接管，不必重启程序。"))
                            // ⚠️ 不能写「机型未适配」（2026-11-13 改）：做完「关于 › 机型适配」的
                            //    引导适配之后，本机档案是真的适配过了，只是没有作者的 verified 标定。
                            //    写「未适配」会让用户以为采集白做了 —— 他要做的只是去那一页点「启用本机」。
                            : (Loc.T("⚠ 写入未验证 · 只读"),
                               Loc.T("这台机器用的是本机采集出来的档案（未复核）：EC 写入默认关闭。\n")
                               + Loc.T("去「关于 › 机型适配」点「启用本机」即可全功能，")
                               + Loc.T("也可以在设置页「EC 控制」里手动打开。"));

                if (_warnDevice.Child is TextBlock tb) tb.Text = text;
                _warnDevice.ToolTip = tip;
            }
            _warnDevice.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }

    }

    /// <summary>
    /// 顶栏「⚠ 原厂占用 EC」点一下 = 退出原厂软件（走 <c>POST /api/vendor/stop</c>）。
    ///
    /// 与设置页那颗按钮**同一条后端路径**（同一份顺序：先停服务再收进程、再把 OSD 服务
    /// 按当前提示条模式拉回来），这里只是把入口摆到用户眼前 —— 他正看着风扇/温度不动，
    /// 不该还要去设置页找原因。
    ///
    /// ⚠️ 放后台线程：`VendorControl.Stop()` 里有 1 秒等待 + 逐个 Kill，在 UI 线程上跑
    ///    会把窗口冻住。回来之后闸门由后端立刻抬起（见 `AppState.StopVendor`），
    ///    下一帧胶囊自己就消失了。
    /// </summary>
    private async void StopVendorFromChip()
    {
        if (_vendorStopBusy) return;
        _vendorStopBusy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/vendor/stop", new JsonObject()));
            Toast(result.Ok
                    ? Loc.T("已退出原厂软件，EC 通信恢复")
                    : result.Why(Loc.T("退出原厂软件失败")),
                result.Ok, ms: result.Ok ? 2600 : 7000);
        }
        finally
        {
            _vendorStopBusy = false;
        }
    }

    /// <summary>采样新鲜度用单调时钟，系统对时不影响告警。</summary>
    private void UpdateStaleChip()
    {
        if (_warnStale is null) return;

        if (_api.SnapshotFreshness is not { } freshness
            || (!freshness.Failed && freshness.AgeMs < 6000))
        {
            _warnStale.Visibility = Visibility.Collapsed;
            return;
        }

        _warnStale.Visibility = Visibility.Visible;
        if (_warnStale.Child is TextBlock tb)
            tb.Text = freshness.Failed ? Loc.T("⚠ 采样失败") : Loc.T($"⚠ 数据未更新 {freshness.AgeMs / 1000} 秒");
    }

    private static void ShowChip(FrameworkElement? chip, bool show)
    {
        if (chip is not null) chip.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 顶栏 GPU 胶囊的文本：`温度 · 占用`，**缺哪项就少哪项**（两项都没有 = 空串，调用方收起）。
    /// 核显回退只有占用率、没有温度，写成「--°C · 13%」就是假占位。
    /// </summary>
    private static string GpuChipText(StatusGpuDto gpu)
    {
        var temp = gpu.Temp is double t ? Fmt(t) + "°C" : "";
        var usage = gpu.Usage is double u ? Fmt(u) + "%" : "";
        if (temp.Length == 0) return usage;
        return usage.Length == 0 ? temp : temp + " · " + usage;
    }

    private static string FanText(StatusEcDto? ec)
    {
        if (ec is null) return "--";
        var first = ec.Fan1Rpm;
        var second = ec.Fan2Rpm;
        if (first is null && second is null) return "--";

        // 三风扇机型（layout 认到 fan3_rpm）才有第三个数；两风扇机型保持原样，
        // 不要写成「3054 / 2103 / --」——那看着像有个风扇读不到。
        // 契约里 fan3_rpm 采样时是 null ⇒ 生成器给的是 JsonElement?，这里按数字解
        var third = ec.Fan3Rpm is { } je
                    && je.ValueKind == System.Text.Json.JsonValueKind.Number
                    && je.TryGetInt64(out var n) ? n : (long?)null;
        return Dump(first) + " / " + Dump(second)
               + (third is null ? "" : " / " + Dump(third)) + " RPM";

        static string Dump(long? v) => v?.ToString(CultureInfo.InvariantCulture) ?? "--";
    }

    private static string Fmt(double? value)
        => value is double v ? v.ToString("F0", CultureInfo.InvariantCulture) : "--";

    // ---------------------------------------------------------------- 主题

    private void ToggleTheme()
    {
        var next = UiTheme.ManualOpposite();
        if (!UiTheme.SetMode(next)) return;
        _api.SaveTheme(UiTheme.Token(next));      // 配置键：presets.ui.theme
    }

    /// <summary>
    /// 退订主题事件。<see cref="UiTheme.Changed"/> 是**进程级静态事件**，而窗口是
    /// "开一个、关一个、再开一个"的：漏退一次订阅，下一个窗口切主题（或 auto
    /// 跟系统）时就会调到这个已死窗口的控件上 —— 跨线程 InvalidOperationException
    /// 把整条 UI 线程连坐，窗口凭空消失（用户眼里的"闪退"）。
    /// 所以除了 Closed，UiHost 起窗口失败/线程提前结束的路径也必须调它（幂等）。
    /// </summary>
    internal void DetachTheme() => UiTheme.Changed -= OnThemeChanged;

    private void OnThemeChanged()
    {
        // 共享调色板已在 UiTheme.Resolve 里重灌（比 Changed 早一步），这里只是
        // 兜底确认窗口合并了它 —— 幂等，重复调用不会叠字典。
        UiTheme.AttachPalette(this);
        RebuildNavGlow();
        foreach (var (name, icon) in _navIcons)
            icon.Effect = _nav[name].IsChecked == true ? _navGlow : null;
        UpdateThemeIcon();
        // 各页自己那部分要跟着主题重画的，由窗口统一转发。
        // ⚠️ 页面**不许**自己订 UiTheme.Changed：WPF 关窗时 content 的 Unloaded
        //    不触发，页面在构造里订阅、只在 Unloaded 里退订 = 必漏
        //    （第二个窗口一切主题就调到第一个窗口死线程上的 CurveEditor.InvalidateVisual，
        //    当场闪退）。
        //    窗口这条订阅跟着 Closed / DetachTheme 走，生命周期与窗口一致。
        _dash?.ApplyTheme();
        _cool?.ApplyTheme();
        _light?.ApplyTheme();
        // ⚠️ 硬件页的分组徽标是**构造时按当时的调色板算死的**（浅色要淡底深图标、
        //    暗色才用实心色块压白图标，见 HardwareView.MakeBadge）—— DynamicResource
        //    救不了它，漏了这一行就是"切到白天模式，徽标还是夜里那套饱和色"。
        _hw?.ApplyTheme();
        // 性能页的电源计划行（「当前」标签 / 亮度 / CPU 区间那几串小字）同理：
        // 它们抓的是 PaletteBrush 的**实例**，换主题不重建就一直是暗色那支中灰。
        _perf?.ApplyTheme();
        // 设置页那颗「浅色 / 深色」标签和「跟随系统外观」开关的当前态。
        _set?.ApplyTheme();
    }

    /// <summary>
    /// 系统页「恢复出厂」成功之后由那一页回调：让性能页把"没点应用的改动"作废、按真值重画。
    /// （配置和 MSR 都由后端复位了，页面上那些拖出来还没提交的值必须跟着失效，
    ///   否则保护逻辑会让滑块永远停在旧位置 —— 2026-11-28 用户报障。）
    ///
    /// ⚠️ 别只重画性能页：恢复出厂把**整棵 presets** 换掉了，其它页缓存着的开关/曲线/灯效
    ///    也全是旧的。这里统一重拉一遍 —— 只改一页、别页留着旧值，就是"另一个同类问题"。
    /// </summary>
    internal void OnModelReset()
    {
        _perf?.ApplyModelReset();   // 这一页除了重拉，还要清"未应用"的记账
        _cool?.Refresh();
        _light?.Refresh();
        _sys?.Refresh();
        _hw?.Refresh();
        _set?.Refresh();
    }

    private void UpdateThemeIcon()
    {
        if (_themeButton is null) return;
        _themeButton.Content = UiKit.Icon(
            UiTheme.Palette == UiPalette.Light ? Icons.Sun : Icons.Moon, 20);
    }

    // ---------------------------------------------------------------- 提示条 / 叠层

    /// <summary>叠层容器（提示条、模态框）。UiDialog 从这里挂界面。</summary>
    internal Grid Overlay => OverlayHost;

    /// <summary>
    /// 弹一条提示：默认 2.6 秒后自己淡出，不打断操作。
    /// ⚠️ 用**淡出**而不是直接消失：写操作的结果常常出现在用户视线之外，
    ///    突然消失会让人怀疑"刚才那句是什么"。
    /// </summary>
    /// <param name="ms">停留时长。反馈类短提示（如"已刷新"）传更小的值，别让一条语气词占着屏幕。</param>
    internal void Toast(string text, bool ok = true, int ms = 2600)
    {
        text = Loc.T(text);
        if (string.IsNullOrWhiteSpace(text)) return;

        if (_toast is null)
        {
            _toastText = new TextBlock
            {
                FontSize = 12.5,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _toast = new Border
            {
                Style = (Style)FindResource("ToastBox"),
                Child = _toastText,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center,
                // ⚠️ 底边距不能再是 26：那正好压在页面最底部那排按钮上（背光页的四颗模式按钮
                //    从卡底往上 28~120px，2026-11-28 用户："底下的按钮会被切换档案的提示遮挡"）。
                //    130 = 让提示条整条浮在那排按钮**上方**；再小 12px 就会压到按钮上沿。
                Margin = new Thickness(0, 0, 0, 130),
                IsHitTestVisible = false,
                Opacity = 0,
            };
            OverlayHost.Children.Add(_toast);

            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2600) };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer!.Stop();
                _toast!.Opacity = 0;      // 瞬时消失（提示条不再淡出，见 Toast 注释）
            };
        }

        _toastText!.Text = text;
        _toastText.Foreground = UiTheme.PaletteBrush(ok ? "TxtBrush" : "HotBrush");
        _toast.BorderBrush = UiTheme.PaletteBrush(ok ? "OkBrush" : "HotBrush");
        // 瞬时出现：2026-10-28 删掉全部装饰动效，提示条不再淡入淡出。
        // ⚠️ 别改成先设 0 再等一拍 —— 那是动画的老写法，没有动画就只剩"闪一下空白"。
        _toast.Opacity = 1;
        _toastTimer!.Stop();
        // 每次按调用方的时长重定：默认 2.6 s，反馈类短提示 1.5 s 左右
        _toastTimer.Interval = TimeSpan.FromMilliseconds(ms);
        _toastTimer.Start();
    }

    // ---------------------------------------------------------------- 窗口按钮

    private void Topbar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        if (e.LeftButton != MouseButtonState.Pressed) return;

        // 最大化态拖动顶栏 = 系统标题栏的手势：先还原到光标下，再跟手走。
        // 不接这个手势的话，最大化窗口除了双击/按钮就没有别的退出方式，
        // 而"拖一下标题栏把它拉下来"是用户最熟的那个（详见 BeginRestoreDrag）。
        if (WindowState == WindowState.Maximized)
        {
            BeginRestoreDrag(e);
            return;
        }
        DragMove();
    }

    /// <summary>
    /// 最大化态下顶栏被按住：**先不还原**。系统标题栏的规矩是"按住不动 = 没事发生，
    /// 拖过系统拖动阈值才还原并跟手" —— 照抄它。否则用户最大化后随手点一下顶栏
    /// （最常见的是点标题栏让窗口获得焦点）窗口就恢复了，纯惊吓。
    /// 阈值内移动：什么都不做；越过阈值：还原到光标下并接上 DragMove。
    /// </summary>
    private void BeginRestoreDrag(MouseButtonEventArgs e)
    {
        var origin = e.GetPosition(this);
        var threshold = SystemParameters.MinimumHorizontalDragDistance;

        void OnMove(object s, MouseEventArgs ev)
        {
            var now = ev.GetPosition(this);
            if (Math.Abs(now.X - origin.X) < threshold && Math.Abs(now.Y - origin.Y) < threshold)
                return;
            Detach();
            RestoreUnderCursorAndDrag(ev);
        }

        void OnUp(object s, MouseButtonEventArgs ev)
        {
            if (ev.LeftButton == MouseButtonState.Released) Detach();
        }

        // 捕获被外部抢走（Alt+Tab 等）也要收场，否则两个处理器一直挂在窗口上
        void OnLost(object s, MouseEventArgs ev) => Detach();

        void Detach()
        {
            MouseMove -= OnMove;
            MouseUp -= OnUp;
            LostMouseCapture -= OnLost;
            ReleaseMouseCapture();
        }

        MouseMove += OnMove;
        MouseUp += OnUp;
        LostMouseCapture += OnLost;
        CaptureMouse();
    }

    /// <summary>
    /// 把最大化的窗口还原到光标下，并让当次拖动继续生效（不续 DragMove 的话
    /// 手势会"断"——窗口还原了，但松开前它不跟手，用户以为拖拽失败）。
    ///
    /// 三个必须这样写的点：
    ///  ① <see cref="Window.ActualWidth"/> 与 <see cref="Window.RestoreBounds"/>
    ///     都要在 WindowState 改回 Normal **之前**读：前者还是最大化宽（比例的分母），
    ///     后者按文档只在最大化/最小化态有意义。
    ///  ② 光标坐标走 PointToScreen 拿到的是**设备像素**，喂给 Win32（MonitorFromPoint）
    ///     正好，但 Left/Top 与 RestoreDrag 要的是 DIP —— 用 CompositionTarget 换算。
    ///     这台机器 150% 缩放，不换算窗口会偏 1.5 倍。
    ///  ③ 还原的 Win32 重排是异步的：同步设一次 Left/Top，再在 Loaded 优先级补一次，
    ///     防止首帧被系统还原矩形盖掉（两设同值，幂等）。
    /// </summary>
    private void RestoreUnderCursorAndDrag(MouseEventArgs e)
    {
        var grabDip = e.GetPosition(this);                 // 抓取点相对窗口（DIP）
        var cursorDev = PointToScreen(grabDip);            // 设备像素
        var maxWidth = ActualWidth;                        // ① 还原前的最大化宽
        var restore = RestoreBounds;                       // ① 还原后的矩形

        WindowState = WindowState.Normal;

        var source = PresentationSource.FromVisual(this);
        // TransformFromDevice 是 Matrix?（可视源没就绪时是 null）：退回单位矩阵 =
        // 假设 96DPI、换算恒等。比"不换算"安全 —— 真出那种场景也只是位置不缩，不会偏 1.5 倍。
        var toDip = source?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        var cursorDip = toDip.Transform(cursorDev);

        // 工作区取光标所在那一块显示器（设备像素问 Win32，再换算成 DIP 供夹取）
        var work = SystemParameters.WorkArea;             // 兜底：主显示器工作区（DIP）
        if (WorkAreaUnder(cursorDev, out var workDev))
        {
            // Matrix 没有 Transform(Rect)：两个角点各换一次，再由两点框出矩形
            var tl = toDip.Transform(workDev.TopLeft);
            var br = toDip.Transform(workDev.BottomRight);
            work = new Rect(tl, br);
        }

        var (left, top) = RestoreDrag.RestoreTopLeft(
            grabDip.X, maxWidth, cursorDip.X, cursorDip.Y,
            restore.Width, restore.Height,
            work.Left, work.Top, work.Right, work.Bottom);

        Left = left;
        Top = top;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
            new Action(() => { Left = left; Top = top; }));

        DragMove();
    }

    /// <summary>
    /// 最小化交给系统。
    ///
    /// 2026-11-06 定论：自绘那一套（逐帧 SetWindowPos + 截图缩放 + 分层窗口渐变）在这台
    /// **软件渲染**的 WPF 上做不到流畅 —— 截图一次性就要 26ms、每帧还要重排重画，
    /// 观感是"点了顿一下、动起来一顿一顿、最后突然变透明"。试了七轮都只能到这。
    /// 系统自带的收栏动画是 DWM 用 GPU 合成的，不占 CPU、不会割裂 ——
    /// Steam / Edge 看到的也是它。别再自绘了。
    /// </summary>
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) => ToggleMaximize();

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void ToggleMaximize()
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    /// <summary>最大化后同一颗按钮变成"还原"（E923），与系统标题栏行为一致。</summary>
    private void SyncMaximizeGlyph()
    {
        if (MaxButton is null) return;
        MaxButton.Content = WindowState == WindowState.Maximized ? "\uE923" : "\uE922";
        MaxButton.ToolTip = WindowState == WindowState.Maximized ? Loc.T("还原") : Loc.T("最大化");
    }
}
