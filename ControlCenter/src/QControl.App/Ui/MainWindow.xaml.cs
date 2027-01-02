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
using System.Windows.Threading;
using QControl.App.Http.Contract;
using QControl.App.Ui.Views;
using QControl.Core.Sensors;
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
    /// <summary>界面心跳（见 <see cref="UiHeartbeat"/>）：1 秒一跳，给看门狗一条时间戳。</summary>
    private readonly DispatcherTimer _beat;
    /// <summary>「上次崩溃已自动关闭超频 / 降压」的提示只弹一次（每个界面会话）。</summary>
    private bool _crashNoteShown;

    /// <summary>「上一次运行卡到停止自救」这条进场提示已经弹过（见 AppState.SelfHealNote）。</summary>
    private bool _selfHealNoteShown;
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

    /// <summary>
    /// 整机 CPU / GPU 持续高占用时的刷新间隔（见 <see cref="LoadCadencePolicy"/>）。
    ///
    /// 满载时（游戏 / 渲染）把 0.5 秒一刷放到 1 秒：每次刷新都要走管道取帧、更新整页控件、
    /// 让 WPF 重绘，满载时这些工作既和别的程序抢 CPU，也会和 GPU 满载的渲染抢时间片。
    /// 1 秒一刷读数依然跟手，占用直接减半；负载回落后自动回到 0.5 秒。
    /// </summary>
    private static readonly TimeSpan HighLoadTick = TimeSpan.FromMilliseconds(1000);

    /// <summary>高负载节拍判定（喂的是快照里的整机 CPU / GPU 占用）。</summary>
    private readonly LoadCadencePolicy _cadence = new();

    /// <summary>上一次读系统主题（注册表）的时刻（`TickCount64`）。自动跟随模式每拍都读一次太频繁，3 秒一次足够。</summary>
    private long _lastThemePollAt = Environment.TickCount64 - 3000;

    /// <summary>本窗口句柄（判遮挡用；首次需要时取）。</summary>
    private IntPtr _hwnd;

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
    /// 当前**正在显示**的页。刷新只认这一个 —— 见 <see cref="ApplyFrame"/> 的注释。
    /// </summary>
    private string? _current;

    /// <summary>当前显示的页键。UiHost 用它判断"启动页是不是已经落好了"，避免重复 ShowPage。</summary>
    internal string? CurrentPageKey => _current;

    private readonly PageMemoryPolicy _pageMemory = new();
    private LocalApi.WindowFrame? _initialDashboard;

    private PerfView? _perf;
    private CoolView? _cool;
    private LightView? _light;
    private HardwareView? _hw;
    private AboutView? _about;
    private SettingsView? _set;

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
        // 首轮检查计入窗口、主题和导航的启动分配，仍按原策略合并连续建页。
        _pageMemory.Building(Environment.TickCount64, GC.GetTotalAllocatedBytes(false));

        // 主题必须在 InitializeComponent 之前定下来：XAML 里的 DynamicResource 会在加载时
        // 先解析一遍，字典里还没有键就会一路空着（不报错，但首帧是白的）。
        var preferences = api.WindowPreferences(themeOverride);
        UiTheme.Load(preferences.Theme, api.SavedRounded, api.SavedAccent);

        InitializeComponent();
        // ⚠️ 调色板不是"灌进窗口"就完事：页面（SysView / HardwareView …）里 cs 现建的
        //    控件在挂进窗口逻辑树之前就会 FindResource 画笔，只灌窗口会查不到（抛
        //    ResourceReferenceKeyNotFoundException + NamedObject→Brush 强转失败）。
        //    所以挂的是 UiTheme 那份**共享字典**（Resolve 里已经灌好），窗口和每个
        //    页面都合并它 —— 谁查都查得到，换主题也只要重灌那一份。
        UiTheme.AttachPalette(this);

        FitToScreen();
        InitializeLayout();
        // 启动落点：--page（含 --ui-shot 的指定页）> presets.ui.start_page > 总览。
        // ⚠️ 只在这里读，不要挪到 Program 的 OpenUi：那条路同时负责"叫醒已有窗口"，
        //    把默认页传下去会让用户每次点托盘都被拽回启动页。
        ShowPage(startPage is not null && Meta.ContainsKey(startPage)
            ? startPage
            : preferences.Page is { } saved && Meta.ContainsKey(saved) ? saved : "dash");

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
        _beat.Tick += (_, _) =>
        {
            if (_pageMemory.Take(Environment.TickCount64, GC.GetTotalAllocatedBytes(false),
                PageHost.Parent is ResizeViewport { Previewing: true }))
                Mem.GcWatchdog.AfterPageBuild();
        };
        _beat.Start();

        // 独立前台不运行 AppState 的内存巡检。等待交互结束，在空闲优先级检查堆增长。
        if (UiBridge.Connected)
        {
            long lastInput = 0;
            void Active(object? sender, InputEventArgs e) => lastInput = _openClock.ElapsedMilliseconds;
            PreviewMouseMove += Active;
            PreviewMouseDown += Active;
            PreviewMouseWheel += Active;
            PreviewKeyDown += Active;
            var review = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromSeconds(5) };
            bool Interacting() => Mouse.Captured != null || PageHost.Parent is ResizeViewport { Previewing: true };
            review.Tick += async (_, _) =>
            {
                long elapsed = _openClock.ElapsedMilliseconds;
                long idle = elapsed - lastInput;
                bool busy = Interacting() || !IsVisible || WindowState == WindowState.Minimized;
                if (_pageMemory.TakeStartupReview(elapsed, busy || idle < 5000 || _readingFrame) &&
                    AppState.PrivateWorkingSetMb() > 30)
                {
                    if (!await Mem.MemTrim.ReleaseStartupPagesAsync()) return;
                    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                    if (lastInput <= elapsed && IsVisible && WindowState != WindowState.Minimized && !Interacting())
                        UiTheme.PreparePageStyles();
                }
                // 工作集回填到常用规模后继续检查堆增长，否则即使提交量上涨也会一直跳过。
                else if (_pageMemory.ReviewDue(elapsed, busy || idle < 3000) && AppState.PrivateWorkingSetMb() > 20)
                    Mem.GcWatchdog.Check(checkFull: true, lean: false, idleWindow: true);
            };
            review.Start();
            Closed += (_, _) => review.Stop();
        }

        UiTheme.Changed += OnThemeChanged;
        // 主窗口关掉时把引导小窗一并收掉（不设 Owner，最小化 Q-Control 时它要继续浮着）
        Closed += (_, _) =>
        {
            _beat.Stop();
            _toastTimer?.Stop();
            CloseGuideWindow();
            UiHeartbeat.Reset();
        };
        _ctorMs = _openClock.ElapsedMilliseconds;
        Loaded += (_, _) =>
        {
            _loadedMs = _openClock.ElapsedMilliseconds;
            _timer.Start();
            OnTick(null, EventArgs.Empty);          // 立刻出一帧，别让用户先看一秒"读取中…"
            ApplyWallpaper();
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
        // 首次激活时由 Loaded 填充首帧，避免重复请求和绘制。
        Activated += (_, _) => { if (_timer.IsEnabled) OnTick(null, EventArgs.Empty); };
    }

    /// <summary>防新旧两份解码交错：连续换图 / 换默认时只认最后一次申请（见 ApplyWallpaper）。</summary>
    private int _wallpaperSeq;

    /// <summary>
    /// 应用自定义背景图（<c>presets.ui.wallpaper</c>）：开窗时一次，设置页导入 / 恢复默认后
    /// 各调一次。解码放后台线程（一张高像素照片现解要几百毫秒），按最长边压到 2560 ——
    /// 界面每 0.5 秒刷一拍读数，底图不需要原始分辨率，十几 MB 与两百多 MB 的显存差
    /// 就是有没有这一行。
    /// </summary>
    public void ApplyWallpaper()
    {
        var seq = ++_wallpaperSeq;
        var path = _api.WallpaperFile;
        // 有图且已经铺上 = 大面积表面压半透明（照片透出来），否则恢复完全不透明；
        // 只在解码成功后才开半透明，坏图不会把卡片压成半透明而底下没照片。
        UiTheme.SetWallpaperMode(path is not null && WallpaperHost.Visibility == Visibility.Visible);
        if (path is null)
        {
            WallpaperHost.Visibility = Visibility.Collapsed;
            WallpaperVeil.Visibility = Visibility.Collapsed;
            WallpaperTint.Visibility = Visibility.Collapsed;
            WallpaperBrush.ImageSource = null;
            // 点阵装饰的可见性本来挂在 Decoration 资源上（圆角风格隐藏），还回去
            DotField.SetResourceReference(VisibilityProperty, "Decoration");
            return;
        }

        // 解码走 WallpaperStore.Decode（StreamSource）：文件名固定、内容会换，
        // UriSource 会命中 WPF 按 URI 的解码缓存，同后缀换图永远显示上一张。
        Task.Run(() => WallpaperStore.Decode(path)).ContinueWith(t =>
        {
            if (seq != _wallpaperSeq) return;
            if (t.Status != TaskStatus.RanToCompletion || t.Result is null)
            {
                // 新图坏了：旧图还在就继续压半透明，没图就恢复不透明
                UiTheme.SetWallpaperMode(path is not null && WallpaperHost.Visibility == Visibility.Visible);
                return;
            }
            try
            {
                WallpaperBrush.ImageSource = t.Result;
                WallpaperHost.Visibility = Visibility.Visible;
                WallpaperVeil.Visibility = Visibility.Visible;
                WallpaperTint.Visibility = Visibility.Visible;
                DotField.Visibility = Visibility.Collapsed;   // 点阵叠在照片上是噪点
                UiTheme.SetWallpaperMode(true);
            }
            catch { /* 窗口正在关，无处可画 */ }
        }, TaskScheduler.FromCurrentSynchronizationContext());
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
        InstallResizePreview();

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
            var round = UiTheme.Rounded ? 2 : 1; // DWMWCP_ROUND / DWMWCP_DONOTROUND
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
        Width = Math.Clamp(area.Width - 32, MinWidth, 1320);
        Height = Math.Clamp(area.Height - 32, MinHeight, 880);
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
    internal Rect WorkAreaDip(Point devicePoint)
    {
        if (!WorkAreaUnder(devicePoint, out var dev)) return SystemParameters.WorkArea;
        var toDip = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice
                    ?? Matrix.Identity;
        var tl = toDip.Transform(dev.TopLeft);
        var br = toDip.Transform(dev.BottomRight);
        return new Rect(tl, br);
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

        // 重复点当前这一项（侧栏已选中）不算翻页：刷新照做，但**不要再播一次转场** ——
        // 那看起来像"闪了一下"，而不是"切过去了"。
        var changed = _current != key;
        _current = key;
        SetPageHeader(key);

        var cached = _views.ContainsKey(key);
        var view = GetPage(key);
        SelectPageInstance(view);
        if (cached && changed)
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
        // 先填充总览，避免首次布局时空数据导致的二次排版。Loaded 仍检查最新版本。
        if (IsLoaded || !UiBridge.Connected || key == "dash") RefreshCurrent();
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
            case "sys": break;
            case "hw": _hw?.Refresh(); break;
            case "about": _about?.Refresh(); break;
            case "set": _set?.Refresh(); break;
            default: break;      // dash：RefreshCurrent 已经是它的刷新
        }
    }

    // ---------------------------------------------------------------- 每秒刷新

    private bool _readingFrame;
    private bool _pageRefreshPending;

    private async void OnTick(object? sender, EventArgs e)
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
            if (++_skippedTicks == 60 && Environment.TickCount64 - _skipLoggedAt >= 300_000)
            {
                _skipLoggedAt = Environment.TickCount64;
                Console.WriteLine(Loc.T($"[ui] 窗口被判为最小化已 60 拍，暂停刷新")
                                  + $"（WindowState={WindowState} / IsActive={IsActive} / IsVisible={IsVisible}）");
            }
            return;
        }
        _skippedTicks = 0;

        // Status 已在后台续订全量快照，每次刷新只需一次请求。
        // 下面每一段都打一个步骤标记：界面线程卡死之后，只有这些标记能说明"停在哪一段之后"
        //（见 UiHeartbeat；一个 Phase 分不清"卡在这一段里"与"下一段根本没开始"）。
        UiHeartbeat.Step(Loc.T("刷新:读快照"));
        // ⚠️ 只有总览页允许拿"精简帧"当首帧（见 LocalApi.Status）：它要的字段精简帧里全有。
        //    别的页不许 —— 系统页会先闪一下"只读 / 未读到"（缺 device / disk_info），
        //    宁可多等半秒，也不能让界面说一句假话。
        if (_readingFrame) return;
        var page = _current;
        LocalApi.WindowFrame frame;
        FanCurveStateDto? fan = null;
        _readingFrame = true;
        try
        {
            // 管道往返和反序列化不占用输入线程。增量历史每次只允许一个读取者。
            (frame, fan) = UiBridge.Connected ? await Task.Run(() => ReadFrame(page)) : ReadFrame(page);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[ui] 刷新失败 " + ex.Message);
            return;
        }
        finally { _readingFrame = false; }

        if (_pageRefreshPending || page != _current)
        {
            _pageRefreshPending = false;
            if (IsLoaded) OnTick(null,EventArgs.Empty);
            return;
        }
        if (UiBridge.Connected && !IsLoaded) return;
        UpdateDot.Visibility = frame.HasUpdate ? Visibility.Visible : Visibility.Collapsed;
        var status = frame.Status;
        // 拿不到数据（采样这一拍失败 / 全量帧还没到）时也要把 150 ms 的探针收住：
        // 空转 6.7 次/秒只会白烧 CPU，而且这一拍本来就没有新东西可画。
        // 收住不影响恢复 —— 数据一到就是下一拍的事（500 ms）。
        if (status is null && Environment.TickCount64 > _warmupDeadline && _timer.Interval != IdleTick)
            _timer.Interval = IdleTick;
        UiHeartbeat.Step(Loc.T("刷新:页面"));
        var initial = _initialDashboard;
        _initialDashboard = null;
        if (_current != "dash" || initial is not { } first ||
            !ReferenceEquals(first.Status, status) || !ReferenceEquals(first.History, frame.History) ||
            first.Seconds != frame.Seconds || first.Fans != frame.Fans)
            ApplyFrame(status, frame.History, fan);

        // 拿到第一帧真数据 ⇒ 回到 1 秒一拍（之前是 150ms 的"等首帧"节奏，见 WarmUp）
        // ⚠️ 没有数据源（截图 / 自检 / 初始化失败）时也要收住节奏，否则它一直 150ms 空转。
        // ⚠️ 2026-12-11：首帧可能是精简帧（见 LocalApi.Status）。那时只是"先有数可看"，
        //    节奏继续留在 150ms 等全量帧 —— 否则补全要多等半秒到一秒。
        UiHeartbeat.Step(Loc.T("刷新:首帧"));
        if (status is not null) MarkFirstData(partial: _api.LastWasPartial);
        else if (!_api.HasState) MarkFirstData(hasData: false);

        // 高负载自适应节拍：整机 CPU / GPU 持续吃满时把刷新放到 1 秒，回落后收回 0.5 秒。
        // 只在首帧已出之后接管定时器间隔 —— 预热期的 150 ms 探针由 MarkFirstData 管。
        if (status is not null)
        {
            _cadence.Observe(status.Cpu?.Usage, status.Gpu?.Usage);
            if (_firstData)
            {
                var want = _cadence.HighLoad ? HighLoadTick : IdleTick;
                if (_timer.Interval != want) _timer.Interval = want;
            }
        }

        // auto 模式下才真的读注册表；其它模式这行什么都不做。
        // 注册表轮询按 3 秒节流：跟随系统主题的变化晚两秒感知没有体感差异，不必每拍都读。
        UiHeartbeat.Step(Loc.T("刷新:主题"));
        if (Environment.TickCount64 - _lastThemePollAt >= 3000)
        {
            _lastThemePollAt = Environment.TickCount64;
            UiTheme.PollSystem();
        }
        UiHeartbeat.Step(Loc.T("刷新:引导窗"));
        SyncGuideWindow(frame.ShowGuide);

        // 上次崩溃（蓝屏 / 显卡驱动反复重置）导致超频 / 降压被自动关闭：进场弹一次。
        // ⚠️ 不弹的话用户只会看到开关自己变灰 —— 会以为"设置丢了"，而告警躺在关于页没人翻。
        // 只弹一次：这是"解释一件事"，不是持续告警（持续的那条在关于页「硬件防护」里）。
        if (!_crashNoteShown && frame.CrashNote is { Length: > 0 } crashNote)
        {
            _crashNoteShown = true;
            UiHeartbeat.Step(Loc.T("刷新:崩溃提示"));
            Toast(crashNote, ok: false, ms: 8000);
        }

        // 上一次运行卡到"停止自救"了（见 AppState.SelfHealNote）：同样进场弹一次。
        // 这条比"崩没崩"更重要 —— 停手意味着自动重启已经不再兜底，用户必须知道要反馈。
        if (!_selfHealNoteShown && frame.HealNote is { Length: > 0 } healNote)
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
    private bool Watched()
    {
        // 正在前台 = 一定有人看（哪怕窗口状态还写着最小化）。
        if (IsActive) return true;
        if (WindowState == WindowState.Minimized) return false;
        // 被全屏游戏 / 最大化窗口整块盖住 = 看不见：与最小化走同一条暂停路径，
        // 别让看不见的页面继续拉全量快照、更新控件、让 WPF 重绘去抢满载时的 CPU / GPU。
        if (_hwnd == IntPtr.Zero) _hwnd = new WindowInteropHelper(this).Handle;
        return _hwnd == IntPtr.Zero || !WindowOcclusion.IsCovered(_hwnd);
    }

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
    /// 引导弹窗的开关：**轮到用户操作时**才浮出来（观察真开始），观察一结束收掉。
    /// 采集前那 30 多秒（读机型 / 采样 / 读显卡）不弹 —— 那时用户没东西可点，
    /// 一个置顶空窗只会压在原厂窗口上面；那段进度由关于页的四段进度条交代。
    /// 不设 Owner（最小化主窗口时小窗要留在原厂窗口上面），所以关窗时显式收一次。
    /// </summary>
    private void SyncGuideWindow(bool? visible = null)
    {
        if (!(visible ?? _api.GuideVisible()))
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
    {
        if (IsLoaded && UiBridge.Connected)
        {
            if (_readingFrame) _pageRefreshPending = true;
            else OnTick(null,EventArgs.Empty);
            return;
        }
        var (frame, fan) = ReadFrame(_current);
        if (!IsLoaded && _current == "dash" && UiBridge.Connected)
        {
            // 让顶栏与总览一起参与首次布局。Loaded 仍读取最新快照，未变化时复用已填充的页面。
            _initialDashboard = frame;
        }
        ApplyFrame(frame.Status, frame.History, fan);
    }

    private (LocalApi.WindowFrame, FanCurveStateDto?) ReadFrame(string? page)
    {
        var frame = _api.RefreshWindow(page);
        return (frame, page == "cool" ? _api.FanState() : frame.DisplayFans());
    }

    private (bool Trusted,bool Writable)? _headerColors;

    /// <summary>
    /// 把这一秒的快照交给**当前页**，其它页一律不碰。
    ///
    /// 为什么这条很重要：早先这里是"所有已构造的页挨个 Update"，而 Update 不是纯赋值 ——
    /// 性能页会顺手起后台任务查 NVML（每 5 拍一次）、设置页会枚举进程查原厂软件、
    /// 散热页会重算曲线画布。于是**翻过的页越多，当前页越卡**：点满 6 页之后，每秒
    /// tick 里要做 6 份完整的渲染工作，而屏幕上只显示其中一份。
    /// 界面只显示一页，那就只刷一页；切回来时 <see cref="RefreshCurrent"/> 会给它
    /// 补一帧新的，显示效果完全一样。
    /// </summary>
    private void ApplyFrame(StatusDto? status, HistoryDto? history, FanCurveStateDto? fan)
    {
        MachineLabel.Text = Loc.T(status?.Device?.Name);
        TrustLabel.Text = status?.Device is { } device
            ? (device.MachineTrusted == true ? Loc.T("已验证") : Loc.T("未适配")) : "";
        var writable = status is { EcWrites:true, Device.MachineTrusted:true, Device.WritesAllowed:true }
            && status.Ec?.Contended != true;
        WriteLabel.Text = status == null ? "" : writable ? Loc.T("允许") : Loc.T("受限");
        var trusted = status?.Device?.MachineTrusted == true;
        if (_headerColors != (trusted,writable))
        {
            _headerColors = (trusted,writable);
            TrustLabel.SetResourceReference(TextBlock.ForegroundProperty,trusted ? "OkBrush" : "HotBrush");
            WriteLabel.SetResourceReference(TextBlock.ForegroundProperty,writable ? "OkBrush" : "HotBrush");
        }
        StatusProfile.Text = status?.Perf?.Mode switch
        {
            "office" => "   /   " + Loc.T("办公模式"),
            "game" => "   /   " + Loc.T("游戏模式"),
            "beast" => "   /   " + Loc.T("狂暴模式"),
            _ => ""
        };
        switch (_current)
        {
            case "dash": _overview?.Update(status, history, fan); break;
            case "sys": _systemBoard?.Update(status, fan); break;
            case "hw": _hw?.UpdateEcState(status); break;
            case "perf": _perf?.Update(status); break;
            case "cool": _cool?.UpdateFrame(status,fan); _cool?.UpdatePolicy(status); break;
            case "light": _light?.Update(status); break;
            case "about": _about?.UpdateProfile(status); break;
            case "set": _set?.Update(status); break;
            default: break;      // hw / 还没翻页
        }
    }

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
        ApplyRoundedCorners();
        // 共享调色板已在 UiTheme.Resolve 里重灌（比 Changed 早一步），这里只是
        // 兜底确认窗口合并了它 —— 幂等，重复调用不会叠字典。
        UiTheme.AttachPalette(this);
        UpdateThemeIcon();
        // 各页自己那部分要跟着主题重画的，由窗口统一转发。
        // ⚠️ 页面**不许**自己订 UiTheme.Changed：WPF 关窗时 content 的 Unloaded
        //    不触发，页面在构造里订阅、只在 Unloaded 里退订 = 必漏
        //    （第二个窗口一切主题就调到第一个窗口死线程上的 CurveEditor.InvalidateVisual，
        //    当场闪退）。
        //    窗口这条订阅跟着 Closed / DetachTheme 走，生命周期与窗口一致。
        // 页面按需缓存，未挂载的页面也要更新画笔。
        foreach (var page in _views.Values)
        {
            switch (page)
            {
                case ConsoleOverview overview: overview.ApplyTheme(); break;
                case ConsoleSystem system: system.ApplyTheme(); break;
                case CoolView cool: cool.ApplyTheme(); break;
                case LightView light: light.ApplyTheme(); break;
                case HardwareView hardware: hardware.ApplyTheme(); break;
                case PerfView perf: perf.ApplyTheme(); break;
                case SettingsView settings: settings.ApplyTheme(); break;
            }
        }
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
        foreach (var page in _views.Values.OfType<PerfView>()) page.ApplyModelReset();
        _cool?.ApplyModelReset();
        _light?.Refresh();
        _hw?.Refresh();
        _set?.Refresh();
    }

    private void UpdateThemeIcon()
    {
        AppearanceSwitch.Content = UiKit.Icon(UiTheme.Palette == UiPalette.Light ? Icons.Sun : Icons.Moon,20);
        AppearanceSwitch.ToolTip = Loc.T("切换夜间 / 日间");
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
