using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using QControl.App.Http.Contract;
using QControl.App.Ui.Controls;
using QControl.Core.Devices;
using QControl.Core.Display;
using QControl.Core.Power;
using QControl.Hal.Sensors;

// ⚠️ 别 `using QControl.Hal.Sys;`：那里的 TaskScheduler 会跟 System.Threading.Tasks.TaskScheduler
//    撞名（Offload 里用的正是后者）。只取需要的类型。
using LidSwitch = QControl.Hal.Sys.LidSwitch;

namespace QControl.App.Ui.Views;

/// <summary>
/// 性能页：系统模式（档位 / 亮度 / CPU 功耗 / 电源计划）/ 显卡（模式 + 超频）。
///
/// 看起来"多余"的分支都是必要的，别因为更简洁删掉：
///   · 切模式的顺序：**点按钮即 arm → 写 EC → 最后切电源计划**。
///     2026-11-18 按用户要求去掉了确认弹窗；电源计划仍必须等 EC 写成功后再切，
///     免得出现「计划变了、EC 还是旧档」的两状态不一致；
///   · **写成功才点亮按钮**。点亮靠 <see cref="CardButton.IsOn"/>（点击本身不改它），
///     所以"失败时界面先亮一下"这种事在结构上就不可能发生；
///   · 写完有 <see cref="PerfSettleMs"/> 的待确认窗口：/api/status 是采样快照，
///     实测落后写入 1.5~6 秒，期间拿真值渲染会让按钮弹回去（就是"乱跳"）；
///   · 显卡模式写完必须问要不要重启（值只是存进 EC，重启才生效）；
///   · 超频那几行的数据源**刻意不统一**：核心频率/温度/功耗走 /api/status 快照
///     （跟顶栏、总览页同源，同屏才不会出现"顶栏 56°C、卡里 57°C"），
///     显存频率/电源状态走 NVML（别处不显示）；显卡电压**不显示**（没有可用的原生来源）。
///
/// ⚠️ 写操作一律走 <see cref="LocalApi.Post"/> → PostHandlers（守卫/副作用只有一份），
///    这里的代码**不直调 EC**。
/// ⚠️ 慢读（powercfg / NVML）都在后台线程，UI 线程上只碰 DTO 与控件。
/// </summary>
public partial class PerfView : UserControl
{
    private sealed record ModeSpec(string Key, int Number, string Name, string Desc, Geometry Icon);

    /// <summary>顺序 = 界面列序（办公 / 游戏 / 狂暴）；data-mode 1/2/3 与 EC 的 APMD 档位对应。</summary>
    private static ModeSpec[] Modes =>
    [
        new("office", 1, Loc.T("办公模式"), Loc.T("安静省电 · 日常办公"), Icons.ModeOffice),
        new("game", 2, Loc.T("游戏模式"), Loc.T("性能与噪音均衡"), Icons.ModeGame),
        new("beast", 3, Loc.T("狂暴模式"), Loc.T("最高性能 · 风扇最激进"), Icons.ModeBeast),
    ];

    private static (long Code, string Name, string Desc, Geometry Icon)[] GfxModes =>
    [
        (1, Loc.T("混合输出"), Loc.T("核显负责输出、独显按需参与渲染（日常省电）"), Icons.GfxHybrid),
        (2, Loc.T("独显直连"), Loc.T("显示输出直连独显，核显被固件隐藏（游戏最高帧）"), Icons.GfxDgpu),
        (3, Loc.T("集显输出"), Loc.T("只用核显出图，独显不参与（待机最省电）"), Icons.GfxIgpu),
    ];

    /// <summary>写完 /api/status 多久之内以本地期望值为准（6000ms）。</summary>
    private const int PerfSettleMs = 6000;

    private readonly LocalApi _api;

    private readonly Dictionary<string, CardButton> _modeButtons = new(StringComparer.Ordinal);
    private readonly Dictionary<long, CardButton> _gfxButtons = new();

    private readonly Dictionary<string, KvRow> _ocRows = new(StringComparer.Ordinal);

    /// <summary>刚写成功的档位 + 那一刻的 TickCount64（见 <see cref="PerfSettleMs"/>）。</summary>
    private string? _perfWant;
    private long _perfWantAt;

    /// <summary>上一次渲染 CPU 块时的输入签名（诊断用，见 <see cref="RenderCpuPower"/>）。</summary>
    private string? _cpuSig;

    private string? _cpuVendor;
    private StatusDto? _status;
    private GpuOcStateDto? _oc;
    private GpuOcStateStatusDto? _ocNvml;
    private bool _ocDraggingGuard;
    private bool _modeBusy;
    private bool _ocBusy;

    /// <summary>
    /// 拖了但还没点「应用」的超频偏移（null = 没改）。5 秒一次的刷新**不许**把它们盖回去 ——
    /// 2026-11-28 用户报「还没应用就自己弹回原位」就是这个原因（只挡住了拖动中那一瞬）。
    /// </summary>
    private long? _ocCorePending;
    private long? _ocMemPending;

    /// <summary>正在用真值回填滑块（别把这次赋值当成用户拖动）。</summary>
    private bool _ocSyncing;

    /// <summary>取消重启正在发请求（防连点）。</summary>
    private bool _rebootBusy;
    private string _capsSig = "";
    private int _tick;

    // ---- 拔电自动切办公模式（presets.perf.auto_office_on_battery）----
    /// <summary>那一行的开关。点击只发请求，<see cref="SwitchButton.IsOn"/> 由真值渲染。</summary>
    private SwitchButton? _autoSwitch;
    private bool _autoBusy;

    // ---- 切模式时同步切换电源计划（presets.perf.follow_power_plan）----
    /// <summary>隔离开关正在保存（防连点）。</summary>
    private bool _followPlanBusy;

    // ---- 切模式时同步切换 CPU 配置（presets.perf.follow_cpu_config）----
    /// <summary>「跟随系统模式」开关正在保存（防连点）。</summary>
    private bool _cpuFollowBusy;


    /// <summary>本机有没有电池（null = 还没有快照）：没有就不摆这一行。</summary>
    private bool? _battPresent;

    /// <summary>这台机器有没有性能模式能力（caps.perf_modes）。</summary>
    private bool _hasPerf = true;

    // ---- 屏幕亮度（内建屏，WMI）----
    /// <summary>最后一次读到的真值（null = 读不到 ⇒ 整块隐藏）。</summary>
    private int? _brightLevel;

    /// <summary>回写真值时的闸门：别让 ValueChanged 把"渲染"当成"用户操作"再写一次。</summary>
    private bool _brightSyncing;

    private bool _brightBusy;

    /// <summary>正在拖拽：拖动中只更新数字，松手写一次（WMI 一次 20~50ms）。</summary>
    private bool _brightDragging;

    private DispatcherTimer? _brightTimer;

    /// <summary>亮度的外读节拍（每 10 秒一次）：FN 键 / Windows 设置也会改亮度，得跟上。</summary>
    private int _brightTick;
    /// <summary>
    /// 上次看到的盖子状态（null = 这台机器不报这个事件 ⇒ 永远不置灰）。
    /// 每秒在 <see cref="Update"/> 里比对一次就够：盖子一合，内建屏本来就已经黑了。
    /// </summary>
    private bool? _lidClosed;

    /// <summary>只有 MainWindow 造这一页（它才有 LocalApi）；页面不自己去摸 AppState。</summary>
    internal PerfView(LocalApi api)
    {
        _api = api;
        InitializeConsole(new ConsoleLayout(this));

        CpuPanel.Attach(api);
        CpuPanel.Notice += (text, ok) => Toast(text, ok);

        BuildModes();
        BuildAutoRow();
        BuildGfx(Array.Empty<long>(), verified: true, [], []);   // 档位要等第一份快照，见 ApplyCaps

        RebootCancel.Click += (_, _) => _ = OnRebootCancel();

        // 盖子状态：合盖时内建屏断电，WMI 却照样"写成功" —— 界面要能说清这件事
        LidSwitch.EnsureSubscribed();

        OcCoreSlider.ValueChanged += OcSlider_ValueChanged;
        OcMemSlider.ValueChanged += OcSlider_ValueChanged;
        OcCoreSlider.IsMoveToPointEnabled = true;    // 点轨道直接跳
        OcMemSlider.IsMoveToPointEnabled = true;

        // 屏幕亮度：拖动中只改数字，松手提交；键盘 / 点轨道走 180ms 防抖（见 Bright_ValueChanged）
        BrightSlider.ValueChanged += Bright_ValueChanged;
        BrightSlider.IsMoveToPointEnabled = true;
        BrightSlider.AddHandler(Thumb.DragStartedEvent,
            new DragStartedEventHandler((_, _) => _brightDragging = true));
        BrightSlider.AddHandler(Thumb.DragCompletedEvent,
            new DragCompletedEventHandler((_, _) =>
            {
                _brightDragging = false;
                _brightTimer?.Stop();
                _ = OnBrightCommit();
            }));

        // ⚠️ 慢读放在 Loaded 之后：构造函数可能在 Dispatcher 消息循环起来之前就跑
        //    （--page perf 的截图路径），那时没有同步上下文，await 会回到线程池线程上碰 UI。
        Loaded += (_, _) =>
        {

            // 先只读 PL 那两行（几毫秒：MSR 两条 + 一次进程快照），再拉电源计划那一堆
            // （解析 `powercfg /list` + 每条计划八个值，几百毫秒）。顺序反过来的话，
            // 功耗墙的数字要陪着电源计划一起等，用户看到的就是"进页面半天还是读取中…"。
            RefreshCpuPower();
            RefreshPlans();
            RefreshOc();
            SyncAutoRow();
            SyncFollowRow();
            RefreshBrightness();
        };
    }

    // ================================================================ 每秒刷新

    /// <summary>
    /// 重新拉一遍这一页的"一次性数据"（重复点击侧栏「性能」时由 MainWindow 调）：
    /// 电源计划列表在系统设置里随时会被改，NVML 那两项超频读数也只在进页 / 定时才拉。
    /// 快照本身不在这里刷 —— 每秒那一拍已经在推了。
    /// </summary>
    public void Refresh()
    {
        RefreshCpuPower();
        RefreshPlans();
        RefreshOc();
        SyncAutoRow();
        SyncFollowRow();
        RefreshBrightness();
    }

    /// <summary>主窗口每秒推一份快照进来（null = 这一拍没数据）。</summary>
    public void Update(StatusDto? status)
    {
        _status = status;

        // 超频卡里那两项只有 NVML 给，5 秒刷一次就够
        if (++_tick % 5 == 0) RefreshOc();

        // CPU 功耗块（PL 两行 + 六路电压 + 「ThrottleStop 是否在跑」）**每拍都对一次表**。
        // 2026-11-28 晚从 5 秒改成 1 秒：这条路上原来夹着一次 `powercfg /list`（起进程）
        // 和一次全进程枚举，重得不敢频繁调；现在换成 `PowerGetActiveScheme` + Toolhelp 快照，
        // 整块读一次是"十几条 MSR ioctl + 一次快照"（微秒级）。用户切档 / 关掉 TS 之后
        // 界面要**当场**跟上，而不是等 5 秒那一拍（"切太快反应不过来"就是这么来的）。
        RefreshCpuPower();

        // 亮度：FN 键 / Windows 设置都会改它，10 秒对一次表就够（WMI 一次 20~50ms，别每拍读）
        if (++_brightTick % 10 == 0) RefreshBrightness();

        // 合盖 / 开盖：只比一个缓存的 int（电源事件在系统线程更新它，不读硬件）。
        // 1 秒的延迟无所谓 —— 盖子合上时内建屏本来就是黑的。
        var lid = LidSwitch.IsClosed;
        if (lid != _lidClosed)
        {
            _lidClosed = lid;
            // 只在真变化时打一行（一天也就几次），排障时能看出"合盖判定到底有没有生效"
            if (lid is { } closedLid)
                Console.WriteLine(closedLid
                    ? Loc.T("[lid] 已合盖：笔记本屏幕亮度不可调")
                    : Loc.T("[lid] 已开盖：恢复笔记本屏幕亮度控制"));
            SyncBrightEnabled();
            if (lid == false) RefreshBrightness();   // 开盖：重新读一次真值再显示
        }

        UpdateModes(status);
        UpdateGfx(status);
        UpdateOcLive();
        // 超频卡的可点状态跟着快照走：`gfx_mode` 一变（切到集显输出），标签上的原因
        // 也要跟着换 —— 光靠 5 秒一次 RefreshOc 会让"核显模式"这句迟一拍才出现
        SyncOcEnabled();
        UpdateReboot(status?.Reboot);
        ApplyCaps(status);

        // 原厂占用时仅限制系统模式和显卡输出。CPU 调校与电源计划仍可使用。
        EcBlockUi.Apply(status?.Ec?.Contended == true, EcBlockNote, ModesHost, GfxBlock);

        // 有没有电池只在**变化时**动一次（这段每秒都跑，每次改 Visibility 会连带重排）
        if (status?.Battery?.Present is { } present && present != _battPresent)
        {
            _battPresent = present;
            SyncAutoRow();
        }
    }

    /// <summary>三档按钮 + 右上角当前档位。</summary>
    private void UpdateModes(StatusDto? status)
    {
        var perf = status?.Perf;
        var mode = perf?.Mode;

        // 待确认窗口：刚写完、快照还没跟上时按本地期望值渲染（快照追上 / 超时即交回真值）
        if (_perfWant is not null)
        {
            if (mode == _perfWant) _perfWant = null;
            else if (Environment.TickCount64 - _perfWantAt < PerfSettleMs) mode = _perfWant;
            else _perfWant = null;
        }

        // 这台机器没有系统模式能力（档案没声明 perf_modes ⇒ 也就没声明 0x0300）：
        // 标签不许停在「读取中…」—— 那是"还在读"的意思，而这台永远不会读到。
        // 现场：七彩虹 隐星 G15 的档案只声明四条只读命令，性能档一条都没有。
        // ⚠️ 措辞用「不支持」而不是「未标定」：后者说的是**整机**没标定过（顶栏那颗胶囊负责），
        //    这里说的是**这一项功能**档案里没有 —— 两件事混成一句话会让人以为"有机型档案就该有"。
        if (mode is null && !_hasPerf)
        {
            PerfState.Text = Loc.T("不支持");
            PerfState.Visibility = Visibility.Visible;
            foreach (var button in _modeButtons.Values) button.IsOn = false;
            return;
        }

        if (mode is not null)
        {
            PerfState.Text = ModeLabel(mode);
            PerfState.Visibility = Visibility.Collapsed;
            foreach (var (key, button) in _modeButtons) button.IsOn = key == mode;
        }
        else if (perf?.Apmd is not null && _perfWant is null)
        {
            // EC 读到了一个不认识的 APMD 码：如实说"未知档位"，别假装在某个模式上
            PerfState.Text = Loc.T("未知档位");
            PerfState.Visibility = Visibility.Visible;
            foreach (var button in _modeButtons.Values) button.IsOn = false;
        }
    }

    private void UpdateGfx(StatusDto? status)
    {
        // 0 不是合法模式（1=混合 / 2=独显直连 / 3=集显）：快照还没读到 EC 时它就是 0，
        // 直接显示会变成「未知(0)」，看着像机器报了错。按"没读到"处理；
        // 其它不认识的码仍如实写出（那是真异常，值得看见）。
        var code = status?.GfxMode is { } raw && raw != 0 ? (long?)raw : null;
        // 当前档只点按钮高亮（界面上没有「当前：xxx」那行字）；读不到时三个都不亮。
        foreach (var (key, button) in _gfxButtons) button.IsOn = code is { } v && v == key;
    }

    // ================================================================ 能力表（caps）

    /// <summary>
    /// 按机型能力表做减法：这台机器没有的能力**整块拿掉**，
    /// 不留灰按钮、不留"点了没反应"的控件。
    /// ⚠️ 只在能力表**变化**时才动控件 —— 这段每秒都跑，每次都改会连带触发整页重排。
    /// </summary>
    private void ApplyCaps(StatusDto? status)
    {
        var caps = status?.Device?.Caps;
        if (caps is null) return;

        var modes = caps.PerfModes;
        var hasPerf = modes is { Count: > 0 };

        // 显卡模式：摆哪几档由 `GfxModePolicy` 一处判定（2026-12-01 改）。
        //   · 已验证机型 = 档案声明过的档位（作者在原厂控制台看过，就是证据）；
        //   · 未适配机型 = 三档全摆（1/2/3 是广达 0x0203 的固定枚举，不会猜错），
        //     但每档都标「未验证」，点进去要勾选确认；固件认不认只能重启后看，
        //     不能用写后回读判（0x0203 读的是上次开机的 SAPD，见 EcHal.ReadGfxProbe）。
        // ⚠️ 写总闸关着时仍然整块不画（`caps.writes=false`）：卡片能点、点了 403 是最差的观感，
        //    与「写总闸关掉时档案白名单一起清空」的既有行为对齐。
        var verified = status?.Device?.Verified == true;
        var accepted = status?.Device?.GfxModesAccepted?.Select(m => (int)m).ToList();
        var rejected = status?.Device?.GfxModesRejected?.Select(m => (int)m).ToList();
        var declared = caps.GfxModes?.Select(m => (int)m).ToList() ?? [];

        // ⚠️ 还要有 0x0203 这条命令（caps.gfx_switch）：没声明命令的未适配档案
        //    不能因为"三档全摆"就画出三张点了必然失败的白卡。
        var gfxCodes = (caps.Writes == true
            ? GfxModePolicy.Drawable(declared, verified, rejected, hasCommand: caps.GfxSwitch == true)
            : []).Select(m => (long)m).ToList();

        var hasGfx = gfxCodes.Count > 0;
        // 签名里带上"哪些档位算已验证"：备忘或档案一变，卡片角标要跟着重画
        var sig = string.Join(",",modes ?? []) + "|" + string.Join(",", gfxCodes)
                  + "|" + (verified ? "v" : "u")
                  + "|" + string.Join(",", verified ? declared : accepted ?? []);
        if (sig == _capsSig) return;
        _capsSig = sig;

        if (_outputColumn != null)
        {
            _outputColumn.Width = new GridLength(hasGfx ? 1 : 0,GridUnitType.Star);
            foreach (var (key,button) in _modeButtons)
            {
                var cell = (Grid)button.Parent;
                var supported = modes?.Contains(key) == true;
                cell.Visibility = supported ? Visibility.Visible : Visibility.Collapsed;
                ModesHost.ColumnDefinitions[Grid.GetColumn(cell)].Width =
                    new GridLength(supported ? 1 : 0,GridUnitType.Star);
            }
        }
        _hasPerf = hasPerf;
        ModesHost.Visibility = hasPerf ? Visibility.Visible : Visibility.Collapsed;
        ModesNote.Visibility = hasPerf ? Visibility.Collapsed : Visibility.Visible;
        GfxBlock.Visibility = hasGfx ? Visibility.Visible : Visibility.Collapsed;
        if (hasGfx) BuildGfx(gfxCodes, verified, declared, accepted ?? []);
        SyncAutoRow();
        SyncFollowRow();
    }

    // ================================================================ 系统模式（写）

    /// <summary>上一次切换还在走的时候又点了别的档 —— 记最新的那个，这一趟走完立刻接着切。</summary>
    private (string Key, int Number)? _modePending;

    private async void OnModeClick(string key, int number)
    {
        // ⚠️ 2026-11-28 晚：以前 `_modeBusy` 期间直接 `return` ⇒ 连点两下**第二下被静默丢掉**，
        //    界面上就是"切快了跟不上/点了没反应"。现在记下最新的意图（中间那几档不必逐个回放，
        //    用户要的本来就是最后那一档），这一趟走完立刻接着切。
        if (_modeBusy)
        {
            _modePending = (key, number);
            return;
        }

        _modeBusy = true;
        foreach (var button in _modeButtons.Values) button.IsEnabled = false;
        try
        {
            var target = (Key: key, Number: number);
            // 上限 4 次：手再快也不会在 2 秒里点出五档，留个保护别变成死循环
            for (var guard = 0; guard < 4; guard++)
            {
                _modePending = null;
                if (!await SwitchModeFromUiAsync(target.Key, target.Number)) break;
                if (_modePending is not { } next || next == target) break;
                target = next;
            }
        }
        finally
        {
            _modeBusy = false;
            _modePending = null;
            foreach (var button in _modeButtons.Values) button.IsEnabled = true;
        }
    }

    /// <summary>
    /// 切一次档：arm → 写 EC → 切同名电源计划 → 反馈（Toast / OSD）→ 刷新计划、亮度、功耗墙。
    /// 返回 EC 是否写成功（失败时 Toast 已经把原因说过了）。
    /// </summary>
    private async Task<bool> SwitchModeFromUiAsync(string key, int number)
    {
        // 2026-11-18：用户要求切系统模式不再弹确认框 —— 点卡片直接写。
        // 高危写仍走 /api/ec/arm + PostHandlers/EcHal 的守卫；电源计划只在 EC 写成功后才切。
        var want = _api.PerfPlan(key) ?? "";

        // 三个请求串成一条（arm → 写 EC → 切计划），中间夹着 EC 通道 0.45s 节流，
        // 所以整段丢后台，UI 上只留"按钮禁用"这一个反馈。
        var (ecHit, error, plan) = await Task.Run(() => SwitchMode(_api, number, want));

        if (!ecHit)
        {
            Toast(error ?? Loc.T("写入失败"), false);
            return false;
        }

        // 写成功才点亮（并告诉 Update 别拿还没更新的快照盖回来）
        _perfWant = key;
        _perfWantAt = Environment.TickCount64;
        PerfState.Text = ModeLabel(key);
        PerfState.Visibility = Visibility.Collapsed;
        foreach (var (name, button) in _modeButtons) button.IsOn = name == key;

        Toast(Loc.T($"{ModeLabel(key)}：EC 已下发 · {PlanNote(plan)}"), true);

        // 与按 FN 键同一条反馈（OSD 由后端弹，失败也不影响切换结果）。
        // ⚠️ `quiet: true`：这个端点 `ok:false` 是**正常态** —— OSD 让位原厂
        //    （presets.osd.mode = vendor_backlight，本机默认就是这个）、设置里关了、
        //    或 1.5 秒内同一条提示被去重。不 quiet 的话日志里每次切档都会多一条
        //    「POST /api/osd 失败」的假故障（2026-11-28 修）。
        await Task.Run(() => _api.Post("/api/osd", new JsonObject
        {
            ["kind"] = "perf",
            ["title"] = Loc.T("性能模式"),
            ["subtitle"] = ModeLabel(key),
            // 与 FN 键那条路同一个 level：没带过去时 OSD 只会画旧版蓝色闪电，
            // 用户点档位卡看不到羽毛/手柄和办公青/游戏蓝/狂暴红。
            ["level"] = QControl.App.HotKey.HotkeyService.PerfLevel(key),
            ["steps"] = 3,
        }, quiet: true));

        // 切完**当场**把 PL 两行对一次表：固件改墙比改 APMD 慢，而按档重放（WatchCpuProfile）
        // 本身也要等采样下一拍 —— 以前这里什么都不做，界面就要干等到 5 秒那一拍，
        // 用户看到的就是"切了档、功耗墙还是上一档的数"（2026-11-28 晚）。
        RefreshCpuPower();

        RefreshPlans();       // 当前计划可能变了
        RefreshBrightness();  // 计划一变，屏幕亮度就被重放成那条计划的值（每档各自记住）
        return true;
    }

    /// <summary>
    /// 后台线程上跑完整条写链。返回值 = (EC 是否写成功, 失败原因, 电源计划去了哪)。
    /// ⚠️ 电源计划只在 **EC 确实切成功** 后才跟：让两边保持在同一个状态上，
    ///    而不是"计划是新档、EC 还是旧档"。
    /// </summary>
    private static (bool EcHit, string? Error, PlanOutcome Plan) SwitchMode(LocalApi _api, int number, string want)
    {
        // 0x0300 属高危命令（无条件写 APMD）：先 arm 授权，再下发。
        // 「已经在位的档位再点一次 = 强制重写」是刻意保留的语义（固件把功耗墙调走后
        // 用户靠再点一次压回来），别优化成幂等。
        var armed = _api.Post("/api/ec/arm", new JsonObject { ["cmd"] = 0x0300 });
        if (!armed.Ok) return (false, armed.Why(Loc.T("授权失败")), PlanOutcome.Missing);

        var written = _api.Post("/api/ec/perf", new JsonObject { ["mode"] = number });
        if (!written.Ok) return (false, written.Why(Loc.T("写入失败")), PlanOutcome.Missing);

        var plan = PlanOutcome.Missing;
        try
        {
            // 隔离联动（presets.perf.follow_power_plan，默认开）：关掉后切档只写 EC，电源计划原样保留。
            // 手动点下面的计划行不走这里，照常能切。
            if (!_api.FollowPowerPlan) return (true, null, PlanOutcome.Isolated);

            var plans = _api.Plans();
            if (plans is null) return (true, null, plan);

            var candidates = (plans.Plans ?? [])
                .Select(x => (Guid: x.Guid, Name: x.Name))
                .ToList();

            // 同名多条（本机「高性能」有两条）由 PickByName 定：正在用的 > 系统自带 > 第一条。
            // 后端 SyncPlanFor 用的是同一个函数 —— 手动点按钮和自动跟档必须挑同一条，
            // 否则同一台机器上「点了按钮」和「切了档位」会落到两个不同计划上。
            var guid = QControl.Hal.Sensors.PowerPlans.PickByName(candidates, want, plans.Active, out _);
            if (guid is null) return (true, null, plan);   // 没有同名计划：Missing

            // 已经是这个计划就别再 setactive：语义上是空操作，但 Windows 会整套重放
            if (guid == plans.Active) return (true, null, PlanOutcome.Switched);

            plan = _api.Post("/api/power/plan", new JsonObject { ["guid"] = guid }).Ok
                ? PlanOutcome.Switched
                : PlanOutcome.Failed;
        }
        catch
        {
            // 计划那边失败不该把"模式已切好"这件事报成失败
            plan = PlanOutcome.Failed;
        }

        return (true, null, plan);
    }

    /// <summary>Toast 里那句话（各种"没切"必须能区分开，否则用户只能猜）。</summary>
    private static string PlanNote(PlanOutcome plan) => plan switch
    {
        PlanOutcome.Switched => Loc.T("电源计划已切换"),
        PlanOutcome.Isolated => Loc.T("电源计划保持不变（已隔离联动）"),
        PlanOutcome.Failed => Loc.T("电源计划切换失败（详见日志）"),
        _ => Loc.T("没找到同名电源计划"),
    };

    /// <summary>切档之后 Windows 电源计划的去向。</summary>
    private enum PlanOutcome
    {
        /// <summary>切到了该档映射的那条（或本来就在那条上）。</summary>
        Switched,

        /// <summary>隔离开关关着（presets.perf.follow_power_plan=false）⇒ 不动电源计划。</summary>
        Isolated,

        /// <summary>列表里没有该档映射的同名计划。</summary>
        Missing,

        /// <summary>找到了，setactive 却没成功（只记日志，不把"模式已切好"报成失败）。</summary>
        Failed,
    }

    // ================================================================ 显卡模式（写）

    private async void OnGfxClick(long code)
    {
        var verified = _status?.Device?.Verified == true;

        // 确认框的文案 / 警告 / 勾选门全在 GfxPrompt（`--ui-dialog gfx-*` 拍的是同一份），
        // 这里只把"切哪一档、当前哪一档、这台验没验过 / 认没认过"递进去。
        // 已验证机型那一版**只有正文**（不带免责声明、不勾选），未适配机型才有警告 + 勾选门。
        var go = await GfxPrompt.ConfirmAsync(this, _api.GfxName(code),
            _status?.GfxMode is { } cur ? _api.GfxName(cur) : null,
            verified, _status?.Device?.Name,
            _status?.Device?.GfxModesAcknowledged == true);
        if (!go) return;

        var result = await Task.Run(() =>
        {
            // 0x0203 属高危写命令：先 arm 授权 → 再下发（授权一次性）
            var armed = _api.Post("/api/ec/arm", new JsonObject { ["cmd"] = 0x0203 });
            if (!armed.Ok) return (Ok: false, Error: armed.Why(Loc.T("授权失败")), Mode: code, Warnings: Array.Empty<string>());
            var written = _api.Post("/api/ec/gfx", new JsonObject { ["mode"] = code });
            if (!written.Ok) return (Ok: false, Error: written.Why(Loc.T("写入失败")), Mode: code, Warnings: Array.Empty<string>());

            // 用**回包里的 mode**（后端按实际写入的档位回）：这才是"写进去的是什么"
            var applied = written.Raw?["mode"] is JsonValue v && v.TryGetValue<long>(out var m) ? m : code;

            // 写前预检的提示（外接屏 / GPU 占用 / 电池）：后端随回包带回，这里念给用户听。
            // ⚠️ 这些**不是**拒绝理由（该写的已经写进去了），只是"重启后会发生什么"。
            var warns = (written.Raw?["warnings"] as JsonArray)?
                .Select(n => n is JsonValue wv && wv.TryGetValue<string>(out var ws) ? ws : null)
                .Where(w => !string.IsNullOrWhiteSpace(w))
                .Select(w => w!)
                .ToArray() ?? Array.Empty<string>();

            return (Ok: true, Error: (string?)null, Mode: applied, Warnings: warns);
        });

        if (!result.Ok)
        {
            Toast(result.Error ?? Loc.T("写入失败"), false);
            return;
        }

        // ⚠️ 写成功 ≠ 固件接受：GFXT 要重启才生效，0x0203 此刻读到的还是上次开机的模式，
        //    不能据此判"这一档不存在"并拦下重启（会把刚写进去的档永久拉黑）。
        var appliedName = _api.GfxName(result.Mode);

        // 写进 EC 只是"存了个值"，真正生效要靠重启 —— 所以写完直接问一句，别让人猜下一步。
        // 只有两条路：
        //   · 立即重启 = `/t 0`，系统立刻重启，不弹任何对话框（有未保存文档时系统会拦下）；
        //   · 稍后重启 = 什么都不做，值留在 EC 里，等用户自己重启。
        // ⚠️ 不要用 `shutdown /r /t N`（N>0）：那会让系统自己弹一个倒计时框，不归我们管。
        // 排版同 <see cref="OnGfxClick"/> 的确认框：一条一行，选项用「· 名称：说明」。
        // 预先发现的注意事项放在「重启前不会发生变化」之后、选项之前：
        // 用户是在**决定要不要现在重启**，这时候说最有用。
        var warnBlock = result.Warnings.Length == 0
            ? ""
            : Loc.T("\n注意：\n") + string.Join("\n", result.Warnings.Select(w => "· " + w)) + "\n";

        var pick = await UiDialog.ChooseAsync(this, Loc.T("显卡模式已写入 EC"),
            Loc.T($"已写入 EC：模式 {result.Mode} · {appliedName}\n")
            + Loc.T("显示输出将在下次开机时由固件切换（与原厂一致），\n")
            + Loc.T("重启前不会发生变化。\n")
            + warnBlock
            + Loc.T("\n· 立即重启：立即重启电脑\n")
            + Loc.T("· 稍后重启：本次不执行任何操作，稍后自行重启\n\n")
            + Loc.T("已写入的值不会丢失，重启后生效。"),
            [
                ("now", Loc.T("立即重启"), true, false),
                ("later", Loc.T("稍后重启"), false, false),
            ]);

        if (pick == "now")
        {
            // seconds = 0 ⇒ `shutdown /r /t 0`：立刻重启，且**不弹**系统的倒计时对话框
            var planned = await Task.Run(() => _api.Post("/api/system/reboot", new JsonObject
            {
                ["seconds"] = 0,
                ["mode"] = result.Mode,
                ["reason"] = Loc.T($"Q-Control 控制中心：显卡模式已切到「{result.Mode}」 {appliedName}，重启后生效"),
            }));
            Toast(planned.Ok
                ? Loc.T("已发起重启，重启后新的显卡模式生效")
                : planned.Why(Loc.T("重启失败")), planned.Ok);
        }
        else
        {
            // 包括 Esc / 点遮罩：当成"稍后重启"，绝不在用户没确认时动系统电源
            Toast(Loc.T($"已写入 EC：模式 {result.Mode} · {appliedName}，请稍后自行重启，重启后生效"), true);
        }
    }

    // ================================================================ 已计划的重启

    /// <summary>
    /// 快照里**还有**计划中的重启时，露一行残余秒数 + 取消。
    ///
    /// 本界面自己只发 `/t 0`（见 <see cref="OnGfxClick"/>），所以这一行正常不会出现；
    /// 留着是因为 `/api/system/reboot` 仍接受延迟秒数（外部客户端排的），而"能取消"这句话
    /// 必须有地方兑现 —— 否则界面没有任何取消入口。
    ///
    /// 每秒跟着快照刷新；`planned=false`（到点 / 已取消 / 从没计划过）就收起来。
    /// </summary>
    private void UpdateReboot(StatusRebootDto? reboot)
    {
        var remain = reboot?.Remain ?? 0;
        var planned = reboot?.Planned == true && remain > 0;

        if (planned)
        {
            // ⚠️ 内容没变就别动控件：这一拍每秒都跑，每次赋 Text 都会连带重排这一行
            var text = Loc.T($"已计划重启：{remain} 秒后");
            if (RebootText.Text != text) RebootText.Text = text;
        }

        var want = planned ? Visibility.Visible : Visibility.Collapsed;
        if (RebootRow.Visibility != want) RebootRow.Visibility = want;
    }

    /// <summary>
    /// 取消计划重启 → 后端 `shutdown /a`。
    /// ⚠️ 后端把 1116（本来就没有关机操作）也算成功，但**其它非 0 表示系统可能还在倒计时**：
    ///    那时必须留住这一行、如实报错，绝不能弹一句「已取消」就把条收掉（2026-10-17 的教训）。
    /// </summary>
    private async Task OnRebootCancel()
    {
        if (_rebootBusy) return;
        _rebootBusy = true;
        RebootCancel.IsEnabled = false;
        try
        {
            var r = await Task.Run(() => _api.Post("/api/system/reboot/cancel"));
            if (r.Ok)
            {
                // 快照有一帧延迟，先自己收起来；真要没停住，下一拍后端会把它顶回来
                RebootRow.Visibility = Visibility.Collapsed;
                Toast(Loc.T("已取消重启 —— 显卡模式的值还在 EC 里，等下次重启才生效"), true);
            }
            else
            {
                Toast(r.Why(Loc.T("取消重启失败")), false);
            }
        }
        finally
        {
            _rebootBusy = false;
            RebootCancel.IsEnabled = true;
        }
    }

    // ================================================================ 电源计划

    // 一次后台读：计划清单 + 每条的具体数值（同一个 Task.Run 里做完，界面线程不碰系统调用）
    private void RefreshPlans() => Offload(ReadPlans, RenderPlans);

    /// <summary>
    /// 只重读「CPU 功耗」这一块（PL / 六路电压 / ThrottleStop 是否在跑）。
    ///
    /// 为什么单独开一条：电源计划那套（解析 `powercfg /list` + 每条八个注册表值）太重，
    /// 不该每秒跑一次；而 TS 是外部程序，用户随时可能打开或关掉，界面必须自己能察觉。
    /// 常读的东西只有 MSR 两个地址 + 一次进程快照，很轻（2026-11-28 晚起 **每秒** 一次）。
    /// </summary>
    private void RefreshCpuPower() => Offload(() => _api.CpuPower(), p =>
    {
        RenderCpuPower(p);
    });

    /// <summary>
    /// 配置被整棵重置（系统页那颗「恢复出厂」）之后调：滑块上的**待应用改动一律作废**，
    /// 回到 MSR 真值。
    ///
    /// 为什么必须由外面通知（2026-11-28 用户报障："系统页恢复出厂，点了后未应用的功耗墙设置
    /// 未复位"）：那一拍只是把 presets 清了、硬件写回原厂值，界面并不知道；
    /// 而"有未应用改动就别被真值盖回去"的保护会一直生效 —— 滑块就永远停在用户拖出来的位置。
    /// </summary>
    internal void ApplyModelReset()
    {
        _ocCorePending = null;     // 超频那两条"待应用"的值同样作废
        _ocMemPending = null;
        CpuPanel.Refresh();

        // 一次把这页所有"从配置读出来"的东西重拉：电源计划列表、超频能力、自动切档开关、亮度。
        Refresh();
    }

    /// <summary>上一次渲染电源计划用的数据（null = 还没读到）。换主题时拿它原地重画。</summary>
    private (PowerPlansDto? Plans,
             Dictionary<string, PowerPlans.PlanValues> Values,
             LocalApi.CpuPowerInfo Power)? _plansData;

    /// <summary>
    /// 主题变了（由 <see cref="MainWindow"/> 统一转发，页面自己不订 <see cref="UiTheme.Changed"/>，
    /// 原因见 <see cref="MainWindow.OnThemeChanged"/> 的注释）。
    ///
    /// 为什么必须重画：电源计划那几行里的「当前 / 亮度 / CPU 区间」是 code-behind 现建的
    /// TextBlock，颜色抓的是 <see cref="UiTheme.PaletteBrush"/> 返回的**画笔实例**
    /// —— 那个实例是冻结的、不会跟着调色板字典变。不重画的话，切到白天模式后
    /// 这几串字还压在暗色那支中灰上（浅底上糊成一片），而且行不会自己刷新，
    /// 会一直错到下次切档位为止。
    /// </summary>
    public void ApplyTheme()
    {
        if (_plansData is { } data) RenderPlans(data);   // 有缓存就原地重画，别再读一次系统
        else RefreshPlans();
    }

    private (PowerPlansDto? Plans,
             Dictionary<string, PowerPlans.PlanValues> Values,
             LocalApi.CpuPowerInfo Power) ReadPlans()
    {
        var plans = _api.Plans();
        return (plans,
                _api.PlanValues(plans?.Plans?.Select(p => p.Guid)),
                _api.CpuPower());
    }

    private void RenderPlans((PowerPlansDto? Plans,
                              Dictionary<string, PowerPlans.PlanValues> Values,
                              LocalApi.CpuPowerInfo Power) data)
    {
        var plans = data.Plans;
        var values = data.Values;

        // 留一份给换主题用（见 ApplyTheme）：这几行的小字抓的是 PaletteBrush 的**实例**，
        // 换完主题不重画就一直是上一套色号。
        _plansData = data;

        // CPU 功耗与计划列表同一批数据（都来自这次读），一起渲染
        RenderCpuPower(data.Power);

        PlansHost.Children.Clear();
        if (plans?.Plans is not { Count: > 0 } list)
        {
            // 读不到就直说，别留一个空盒子（"没数据"和"加载失败"在界面上是同一件事）
            PlansHost.Children.Add(new TextBlock
            {
                Text = Loc.T("读不到电源计划"),
                Style = (Style)FindResource("HintText"),
            });
            return;
        }

        // 同名多条时靠 tooltip 里的完整 GUID 区分（2026-11-03）。
        // 行内**不再**补 GUID 前 8 位：来源标签（系统 / 厂商）已经能分开那两条同名的了，
        // 再挂一串十六进制只是噪音（用户 13:02 要求删掉）。
        var dupNames = list
            .Where(p => (p.Name ?? "").Trim().Length > 0)
            .GroupBy(p => (p.Name ?? "").Trim(), StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet(StringComparer.Ordinal);

        Panel rows = PlansHost;
        {
            rows = new UniformGrid { Columns = 2, Margin = new Thickness(-3,0,-3,0) };
            PlansHost.Children.Add(rows);
        }
        foreach (var plan in list)
        {
            var active = plan.Guid == plans.Active;
            var row = new DockPanel();
            if (active)
            {
                var tag = new TextBlock
                {
                    Text = Loc.T("当前"),
                    FontSize = 11,
                    Foreground = UiTheme.PaletteBrush("AccBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(8, 0, 0, 0),
                };
                DockPanel.SetDock(tag, Dock.Right);
                row.Children.Add(tag);
            }

            // 来源标签（2026-11-03 用户要求"标注清楚哪些是系统的、哪些是原厂的"）。
            // 判据在 Hal：注册表 FriendlyName 是 `@…powrprof.dll,-15,Balanced` 这种
            // **资源引用** ⇒ Windows 自带（名字跟随系统语言）；是"办公""游戏"这种
            // **写死的文本** ⇒ 由厂商软件或别的程序创建。本机这三条的描述分别是
            // 「办公模式 / 游戏模式 / 狂暴模式」，就是原厂 ControlCenter 的三档。
            // ⚠️ 拿不到来源（source 缺席）就**不标**，别把"读不到"画成"厂商的"。
            if (SourceLabel(plan.Source) is { } src)
            {
                var pill = new Border
                {
                    Style = (Style)FindResource("CardTag"),
                    Margin = new Thickness(8, 0, 0, 0),
                    ToolTip = src.Tip,
                    Child = new TextBlock
                    {
                        Text = src.Text,
                        Style = (Style)FindResource("CardTagText"),
                    },
                };
                DockPanel.SetDock(pill, Dock.Right);
                row.Children.Add(pill);
            }

            // 这条计划的几项数值（查一次表，下面亮度 / CPU 两处共用）
            var v = plan.Guid is not null && values.TryGetValue(plan.Guid, out var found)
                ? found
                : default;

            // 屏幕亮度（2026-11-05）：亮度是电源计划里的一项，切档会把它重放出来
            // （本机 平衡 75 / 办公 55 / 游戏 50 / 高性能 40）—— 摆在行内，一眼能看出
            // "切过去会变多亮"，也能解释上面那颗滑块为什么跟着档位走。
            // 只显示交流侧（与 CPU 同口径），电池值在 tooltip 里。
            if (v.BrightAc is { } bright)
            {
                var b = new TextBlock
                {
                    Text = Loc.T($"亮度 {bright}%"),
                    FontSize = 11,
                    Foreground = UiTheme.PaletteBrush("DimBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0),
                };
                DockPanel.SetDock(b, Dock.Right);
                row.Children.Add(b);
            }

            // 具体数值：处理器交流侧的最小–最大（差异最直观的那一项）。
            // 只显示交流：笔记本插电才是常态，电池侧塞进来这行就挤了 —— 完整几项在 tooltip 里。
            if (v.MinAc is { } lo && v.MaxAc is { } hi)
            {
                var num = new TextBlock
                {
                    Text = $"CPU {lo}–{hi}%",
                    FontSize = 11,
                    Foreground = UiTheme.PaletteBrush("DimBrush"),
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0),
                };
                DockPanel.SetDock(num, Dock.Right);
                row.Children.Add(num);
            }

            var name = Loc.T(plan.Name ?? plan.Guid ?? "--");

            row.Children.Add(new TextBlock
            {
                Text = name,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });

            var button = new Button
            {
                Content = row,
                Style = (Style)FindResource(active ? "PlanRowOn" : "PlanRow"),
                Tag = plan.Guid,
                // 悬停给完整数值与（同名时）完整 GUID：这两样都是列表里放不下的
                ToolTip = PlanTip(plan, v, dupNames.Contains((plan.Name ?? "").Trim())),
            };
            {
                button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                button.MinHeight = 36;
                button.Margin = new Thickness(3);
                button.Padding = new Thickness(8,4,8,4);
            }
            button.Click += (_, _) => OnPlanClick(plan.Guid);
            rows.Children.Add(button);
        }
    }

    /// <summary>一行的悬停明细：完整 GUID（仅同名时）+ 六项数值。</summary>
    /// <summary>悬停提示的拼法在 Core（<see cref="PlanTooltip"/>）：名称 / 重名补 GUID / 处理器 / 散热 / 亮度。</summary>
    private static string? PlanTip(PowerPlansPlansItemDto plan, PowerPlans.PlanValues v, bool dupName)
        => PlanTooltip.Build(new PlanTipInput(
            plan.Name, plan.Guid, dupName,
            v.MinAc, v.MaxAc, v.MinDc, v.MaxDc, v.CoolAc, v.CoolDc, v.BrightAc, v.BrightDc));

    /// <summary>来源 → 标签文字与解释；不认识或缺失就返回 null（不标）。</summary>
    private static (string Text, string Tip)? SourceLabel(string? source) => source switch
    {
        "system" => (Loc.T("系统"), Loc.T("Windows 自带的计划（名字跟随系统语言）。")),
        "vendor" => (Loc.T("厂商"), Loc.T("不是 Windows 自带的计划 —— 名字由创建它的程序写死，")
                             + Loc.T("本机这几条就是原厂控制中心的办公 / 游戏 / 狂暴三档。")),
        _ => null,
    };

    private async void OnPlanClick(string? guid)
    {
        if (guid is null) return;
        var result = await Task.Run(() => _api.Post("/api/power/plan", new JsonObject { ["guid"] = guid }));
        Toast(result.Ok ? Loc.T("已切换电源计划") : result.Why(Loc.T("切换失败")), result.Ok);
        RefreshPlans();
        RefreshBrightness();      // 计划自带「显示器亮度」索引 ⇒ 切完亮度会跟着变
    }

    // ================================================================ CPU 功耗调节
    //
    // 这一块只有真 PL1/PL2（MSR 0x610）与六路 FIVR 欠压（MSR 0x150），都走 PawnIO。
    // ⚠️ 没有"降级手段"：电源计划的 Turbo 开关与能效偏好已于 2026-11-29 按用户要求删除
    //    （调 PL 就够了，多一个旋钮就是多一个主人）；也没有 ThrottleStop 接管判定 ——
    //    写进去读回不一致时后端会照实报错，不靠扫进程去猜是谁改的。

    /// <summary>
    /// 按真值渲染整块。读不到（PawnIO 不在 / 模块装不上 / 读 MSR 失败）就整块收起 ——
    /// 不留拖了没反应的控件。用户正握着滑块时不回写 —— 与亮度同一条规矩。
    /// </summary>
    private void RenderCpuPower(LocalApi.CpuPowerInfo p)
    {
        // 诊断：这一块的内容只在**变化时**打一行（5 秒一趟，别刷日志）。
        // 2026-11-28 排「PL1/PL2 一直显示读取中」用的：能一眼分开"没读到"与"读到了没渲染"。
        var sig = $"{p.Vendor}/{p.PlAvailable}/{p.Pl1}/{p.Pl2}/{p.VoltAvailable}/{p.TsRunning}/{p.XtuRunning}/{p.TuneReason}/{p.AmdSupported}";
        if (sig != _cpuSig)
        {
            _cpuSig = sig;
            Console.WriteLine("[cpu] " + sig);
        }
        var isAmd = string.Equals(p.Vendor ?? _cpuVendor, "amd", StringComparison.OrdinalIgnoreCase);
        if (p.Vendor is { Length: > 0 }) _cpuVendor = p.Vendor;

        SyncCpuState(p);

        // 面板开着时同步接管状态（面板只在"变成可见"时自己拉一次真值）
        // ⚠️ 只同步启用态 / 提示行，别用 Refresh()（= 全量 Reload）：那会把用户拖了
        //    但还没点「应用」的滑块冲回已存值（2026-11-29）。
        // ⚠️ 判据是"有没有被接管"（TS 或 XTU），不是只看 TS：XTU 起来时面板同样要立刻置灰。
        // 面板自身也会异步重载，和实际已呈现的状态比较，避免旧回包让提示一直停留。
        CpuPanel.SyncConfig(p);
        if (CpuPanel.Visibility == Visibility.Visible &&
            (isAmd || CpuPanel.DisplayedOwner != (p.TsRunning,p.XtuRunning)))
            CpuPanel.RefreshTsState(p);

        var hasPl = p.PlAvailable && p.Pl1 is not null && p.Pl2 is not null;
        // 六路电压：六路全读到才摆 —— 缺一路就不知道自己写的是哪一路的值
        var hasVolt = p.VoltAvailable && p.CoreMv is not null && p.CacheMv is not null
                      && p.GtMv is not null && p.GtUnsliceMv is not null
                      && p.SaMv is not null && p.ECacheMv is not null;
        var hasAmd = isAmd && p.AmdSupported;
        CpuEntry.Visibility = hasPl || hasVolt || hasAmd ? Visibility.Visible : Visibility.Collapsed;
        CpuCfgSwitch.IsOn = p.CpuEnabled;
        CpuFollowSwitch.IsOn = p.CpuFollow;
        // 「这块现在不能用」= 总开关关掉或 ThrottleStop / XTU 在跑 ⇒ 调校区变灰；
        // 整卡（含总开关）只在外部工具接管时置灰。
        // ⚠️ 2026-11-29 用户两次要求过这一条（「TS 接管时 CPU 配置怎么没变灰」）：
        //    TS 守着同一批 MSR，开着的时候这里能点、能切、改完几秒被它打回去 ——
        //    "看着能操作、其实一定失败"比一片灰更误导。卡头那颗红色「TS 接管」标签照旧
        //    说明原因，灰只表示"现在改不了"，不表示这块废了。
        var tsOn = p.TsRunning;
        // ⚠️ Intel XTU 与 TS 是同一类"另一个主人"：它运行期间按自己的设定改写功耗墙与偏移，
        //    界面上看不见窗口，但每次它应用配置 / 系统恢复都会把我们的写入改回去。
        var xtuOn = p.XtuRunning;
        var locked = p.TsRunning || p.XtuRunning;
        // 只有外部工具接管时才整卡置灰（含标题栏与开关）；仅总开关关闭时只灰下面的调校区，开关那栏保持可点。
        CpuEntry.IsEnabled = !locked;
        // ⚠️ TS / XTU 在跑 ⇒ 连「详细 ›」也不让点（2026-11-29 21:34 用户：「改成详细也不能点」，
        //    推翻当天早些时候"别拦门、进去看看"的那条）：进去看到的每个控件都是灰的，
        //    放人进去只是白跑一趟。总开关关掉同款处理。XTU 与 TS 口径一致。
        var canEditCpu = p.CpuEnabled || (isAmd && p.CpuCanEdit);
        // 未适配机型没有供电暂停策略：不要把电池供电的 BlockReason 当成适配失败的原因或提示。
        var powerReason = isAmd && p.AmdSupported ? p.CpuPowerReason : null;
        var cpuLocked = !canEditCpu || locked || (isAmd && !p.AmdSupported);
        CpuPanel.IsEnabled = !cpuLocked && (hasPl || hasVolt || hasAmd);
        CpuCfgSwitch.IsEnabled = !locked && (!isAmd || p.AmdSupported) && powerReason is null;
        CpuCfgSwitch.ToolTip = powerReason ?? (tsOn
            ? Loc.T("ThrottleStop 正在运行：它守着功耗墙与偏移电压，这里改了也会被它改回 —— 请先退出")
            : xtuOn
                ? Loc.T("Intel XTU 正在运行：它会在应用配置或系统恢复时改写同一批 MSR —— 请先退出")
                : isAmd && !p.AmdSupported
                    ? Loc.T("当前 AMD 机型尚未完成适配：CPU 配置暂不可启用")
                    : isAmd
                        ? Loc.T("CPU 配置总开关（AMD 实验性功能，仅已标定机型可写）：关闭后交回固件默认，不再按配置写 CPU")
                        : Loc.T("CPU 配置总开关：关闭后交回固件功耗墙，不再按配置写 CPU"));
    }

    /// <summary>总开关：关 = 交回固件墙并停止重放；开 = 立刻套用当前那套。</summary>
    private async void CpuCfgSwitch_Click(object sender, RoutedEventArgs e)
    {
        var want = !CpuCfgSwitch.IsOn;
        var r = await Task.Run(() => _api.Post("/api/power/cpu-config", new JsonObject { ["enabled"] = want }));
        if (!r.Ok) Toast(r.Why(Loc.T("切换失败")), false);
        RefreshCpuPower();
        CpuPanel.Refresh();
    }

    /// <summary>
    /// 「跟随系统模式」（`presets.perf.follow_cpu_config`）：切档时同步切到对应的 CPU 配置
    /// （配置 1/2/3 = 狂暴/游戏/办公）。与电源计划那颗隔离开关同款交互：
    /// 点击不改 IsOn，成败都按配置真值回填；开关只落盘，生效在**下一次**档位变化。
    /// </summary>
    private async void CpuFollowSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_cpuFollowBusy) return;
        var want = !CpuFollowSwitch.IsOn;      // 点击本身不改 IsOn，这里以当前真值取反
        _cpuFollowBusy = true;
        CpuFollowSwitch.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/model/preset", new JsonObject
            {
                ["path"] = new JsonArray("perf", "follow_cpu_config"),
                ["value"] = want,
            }));
            Toast(result.Ok
                    ? want
                        ? Loc.T("已开启：切系统模式时同步切换对应的 CPU 配置")
                        : Loc.T("已关闭：切系统模式不再改动 CPU 配置")
                    : result.Why(Loc.T("保存失败")),
                result.Ok);
        }
        finally
        {
            _cpuFollowBusy = false;
            CpuFollowSwitch.IsEnabled = true;
            CpuFollowSwitch.IsOn = _api.FollowCpuConfig;   // 成败都回到真值
        }
    }

    /// <summary>
    /// 截图用（`--ui-cpu-tuning`）：直接进 CPU 调校详情，**不走点击那条路**。
    /// 那条路会先看总开关 / ThrottleStop，截图机不一定开着 —— 而版式回归恰恰需要拍到它。
    /// 只切可见性 + 拉一次真值，不写任何配置、不碰硬件。
    /// </summary>
    internal void OpenCpuTuningForShot()
    {
        CpuPanel.Visibility = Visibility.Visible;
        CpuPanel.Refresh();
    }

    /// <summary>
    /// 卡头那个 CPU 状态胶囊（2026-11-28 用户：「显卡超频有就绪，CPU也加入」）。
    /// 口径与右卡的 <see cref="SyncOcEnabled"/> 一致：能读写 = 就绪；打不开设备 = 说清是哪道门。
    ///
    /// ⚠️ TS / XTU 接管时不再收起胶囊换红色标签（2027-01-01 用户：「把CPU配置的提示也
    ///    一样加到胶囊那里」）：接管文案直接写在胶囊上、悬停说明原因，与显卡超频的
    ///    「第三方接管」同款。原来那颗红色标签已删。
    ///
    /// ⚠️ 每秒都会走一趟：内容没变就别赋（赋 Text 会连带重排这一行）。
    /// </summary>
    private void SyncCpuState(LocalApi.CpuPowerInfo p)
    {
        string text;
        string? tip;
        var reason = p.TuneReason ?? "";
        var vendor = p.Vendor ?? _cpuVendor;

        if (p.TsRunning || p.XtuRunning)
        {
            // 另一个主人接管：胶囊直接说明被谁拿走（同时运行的兼容，不是依赖，TS 优先）。
            text = p.TsRunning ? Loc.T("TS 接管") : Loc.T("XTU 接管");
            tip = p.TsRunning
                ? Loc.T("ThrottleStop 正在运行：它按自己的设定持续守着功耗墙与偏移电压，本页这两项暂时改不了。退出 ThrottleStop 后自动恢复。")
                : Loc.T("Intel XTU 正在运行：它会在应用配置或系统恢复时改写功耗墙与偏移电压，")
                  + Loc.T("本页这两项暂时改不了。退出 XTU 后自动恢复。");
        }
        else if (vendor is "amd")
        {
            if (p.AmdSupported && p.CpuRequested && p.CpuPowerReason is { } powerReason)
            {
                text = Loc.T("供电暂停");
                tip = powerReason;
            }
            else if (p.AmdSupported)
            {
                // 已标定 AMD 机型（R16 Pro DP118）：CPU 功耗配置走 EC 通道，SMU 回读确认。
                text = Loc.T("就绪");
                tip = Loc.T("AMD 平台（实验性功能，已标定机型）：CPU 配置通过 EC 写入 SPL / sPPT / fPPT，并用 SMU 回读确认。\n")
                      + Loc.T("当前仅橘宝 R16 Pro（Ryzen 7 8745HX / DP118）完成实机验证，其它 AMD 机型未适配、不开放写入。");
            }
            else
            {
                text = Loc.T("未适配 AMD");
                tip = Loc.T("本机 CPU 是 AMD，但当前机型尚未完成适配：CPU 功耗配置只对已标定的机型开放，")
                      + Loc.T("本机不写入任何 EC 字段。");
            }
        }
        else if (p.PlAvailable && p.VoltAvailable)
        {
            text = Loc.T("就绪");
            tip = null;
        }
        else if (vendor is "other")
        {
            // 2026-11-28 用户要求：不支持的原因**就写在这个标签上**，别让人去重装驱动。
            // 非 Intel 平台上这两块永远是灰的（下面 RenderCpuPower 会置灰而不收起）。
            // AMD 在前面的 vendor is "amd" 分支里已经单独处理，走到这里只可能是 neither。
            text = Loc.T("不支持该 CPU");
            tip = Loc.T("本机 CPU 不是 Intel")
                  + Loc.T("：功耗墙（PL1/PL2，MSR 0x610）与六路欠压（MSR 0x150）都是 Intel 专有语义，")
                  + Loc.T("这套平台上没有这两条寄存器，PawnIO 的 IntelMSR 模块也不会放行。\n")
                  + Loc.T("所以下面两块只是摆在页面上（灰的）：滑块拖不动、按钮点不了 —— 不是驱动没装好。");
        }
        else if (!p.PlAvailable && !p.VoltAvailable)
        {
            // 设备打不开最常见的原因就是没提权：PawnIO 的 ioctl 要管理员令牌
            var needAdmin = reason.Contains("0x80070005", StringComparison.Ordinal)
                            || reason.Contains(Loc.T("需要管理员"), StringComparison.Ordinal);

            text = needAdmin ? Loc.T("需管理员权限") : Loc.T("通道不可用");
            tip = needAdmin
                ? Loc.T("PawnIO 的 MSR 设备要管理员权限才能打开：现在这个实例是普通权限，功耗墙与六路欠压都读不到、也写不了。\n")
                  + Loc.T("让它以管理员身份运行（退出后从开始菜单 / 托盘重新打开，Windows 会弹一次 UAC；")
                  + Loc.T("开机自启的计划任务本来就是提权启动的）。")
                : Loc.T("功耗墙与欠压不可用：") + (reason.Length > 0 ? reason : Loc.T("MSR 通道不在（PawnIO 驱动没装 / 服务没起来）"));
        }
        else
        {
            // 一半可用：读得出这个窗，另一个读不出来（典型是模块不放行 0x150）
            text = p.PlAvailable ? Loc.T("无电压通道") : Loc.T("无功耗墙通道");
            tip = Loc.T("功耗墙与欠压走同一台 MSR 设备，但这一路读不出来：")
                  + (reason.Length > 0 ? reason : Loc.T("模块没放行对应的 MSR"));
        }

        if (CpuState.Text != text) CpuState.Text = text;
        ConsoleLayout.SetStatus(CpuStateBox,CpuState,text == Loc.T("就绪"));
        if ((string?)CpuStateBox.ToolTip != tip) CpuStateBox.ToolTip = tip;
    }

    // ================================================================ 屏幕亮度

    /// <summary>
    /// 读一次真实亮度（WMI，20~50ms ⇒ 后台线程 + Dispatcher 回填）。
    /// 拖动 / 写入期间跳过：那会儿滑块下面已经有用户的意图，被真值盖回去就成了"跟人抢手柄"。
    /// </summary>
    private void RefreshBrightness()
    {
        if (_brightDragging || _brightBusy) return;
        if (BrightSlider.IsMouseCaptureWithin) return;
        Offload(() => _api.Brightness(), RenderBrightness);
    }

    private void RenderBrightness(JsonObject? node)
    {
        var ok = node?["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        var level = ok && node?["level"] is JsonValue lv && lv.TryGetValue<int>(out var n) ? n : (int?)null;

        // 读不到内建屏（外接显示器 / 台式机）：整块不摆 —— 不留一个拖了没反应的滑块。
        if (level is null)
        {
            _brightLevel = null;
            BrightBlock.Visibility = Visibility.Collapsed;
            return;
        }

        _brightLevel = level;
        BrightBlock.Visibility = Visibility.Visible;
        SyncBrightEnabled();     // 合盖态可能在这期间变过（窗口关着时合上的盖）

        // 用户正握着滑块（拖动中 / 待提交）⇒ 不回写，等他撒手
        if (_brightDragging || _brightBusy || BrightSlider.IsMouseCaptureWithin) return;
        RenderBrightValue(level.Value);
    }

    /// <summary>
    /// 按真值回填滑块。⚠️ 必须闸住 <see cref="Bright_ValueChanged"/>：
    /// 否则每次回填都会被当成用户操作，接着写一次 WMI（进页即写 + 弹 toast）。
    /// </summary>
    private void RenderBrightValue(int level)
    {
        _brightSyncing = true;
        BrightSlider.Value = level;
        _brightSyncing = false;

        // 合盖时数值位置不摆一个"看起来生效"的百分比 —— 那块屏根本没亮
        BrightValue.Text = LidSwitch.IsClosed == true ? Loc.T("已合盖") : level + "%";
    }

    /// <summary>
    /// 合盖时置灰并说清原因：内建屏断电，`WmiSetBrightness` 照样返回成功、回读也是旧值，
    /// 界面若还显示"已调到 60%"就是在说一件用户看不见的事。
    /// 盖子状态未知（null = 台式机 / 这台机器不报这个事件）⇒ 保持可用，不猜。
    /// </summary>
    private void SyncBrightEnabled()
    {
        var closed = LidSwitch.IsClosed == true;
        BrightSlider.IsEnabled = !closed;

        if (closed)
            BrightValue.Text = Loc.T("已合盖");
        else if (_brightLevel is { } level)
            BrightValue.Text = level + "%";
    }

    private void Bright_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var level = (int)Math.Round(e.NewValue);
        BrightValue.Text = level + "%";

        if (_brightSyncing) return;     // 回填，不是用户操作
        if (_brightDragging) return;    // 拖动中只更数字，松手由 DragCompleted 提交

        // 键盘方向键 / 点轨道没有 Drag 事件，用 180ms 防抖兜住（与背光页同一个节奏）
        _brightTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        _brightTimer.Tick -= Bright_TimerTick;
        _brightTimer.Tick += Bright_TimerTick;
        _brightTimer.Stop();
        _brightTimer.Start();
    }

    private void Bright_TimerTick(object? sender, EventArgs e)
    {
        _brightTimer?.Stop();
        _ = OnBrightCommit();
    }

    /// <summary>
    /// 把滑块上的值写进显示器。
    /// ⚠️ 成败都以**回读值**渲染：驱动会把 43 量化到 40，界面显示 40 才是真话；
    ///    写失败则退回上一次真值 —— 绝不停在用户拖出来却没生效的位置。
    /// </summary>
    private async Task OnBrightCommit()
    {
        if (_brightBusy)
        {
            // 上一次 POST 还没回来：停在这里会把用户最后拖到的那一格永久丢掉，
            // 180ms 后再试一次（LightView / AboutView 的 debounce 都这么做）。
            _brightTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
            _brightTimer.Stop();
            _brightTimer.Tick -= Bright_TimerTick;
            _brightTimer.Tick += Bright_TimerTick;
            _brightTimer.Start();
            return;
        }

        var want = (int)Math.Round(BrightSlider.Value);
        if (want == _brightLevel) return;      // 没变就不写（回填 / 写后重复触发都会走到这里）

        _brightBusy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/display/brightness",
                new JsonObject { ["level"] = want }));

            if (result.Raw?["level"] is JsonValue v && v.TryGetValue<int>(out var applied))
            {
                _brightLevel = applied;
                RenderBrightValue(applied);
            }
            else if (!result.Ok && _brightLevel is { } keep)
            {
                RenderBrightValue(keep);       // 连回读值都没有：退回上次真值
            }

            if (!result.Ok) Toast(result.Why(Loc.T("调亮度失败")), false);
        }
        finally
        {
            _brightBusy = false;
        }
    }

    // ================================================================ 显卡超频

    private void RefreshOc() => Offload(() => _api.GpuOc(), RenderOc);

    /// <summary>
    /// 后台读一次、回 UI 线程渲染。
    /// ⚠️ 三种情况都要吞掉：窗口已经关掉（Dispatcher 停了 ⇒ BeginInvoke 抛）、
    ///    后台抛异常（Task 置为 Faulted）、页面已卸载。否则每次关窗都会在日志里
    ///    留一条"看起来像 bug"的异常。
    ///
    /// ⚠️ **同一类请求只渲染最新那一次**（2026-12-10 审查）。以前不排队：轮询每 5 拍刷一次
    ///    超频卡，而 `/api/gpu/oc` 里含 NVML 往返，慢的时候几秒才回 —— 于是"先发后到"的旧快照
    ///    会盖在新快照之后（`RenderOc` 还会带着 `_ocSyncing` 回填滑块），用户看到的是刚点完
    ///    「应用」滑块又跳回几秒前的值。`lane` 由调用点的表达式自动生成，不同接口互不影响。
    /// </summary>
    private void Offload<T>(Func<T> work, Action<T> render,
                            [System.Runtime.CompilerServices.CallerArgumentExpression("work")] string lane = "")
    {
        // 发起计数只在此处 +1；渲染侧的比较全在 Dispatcher 回调里做（UI 线程串行，无需加锁）
        var mine = _offloadIssued.AddOrUpdate(lane, 1, (_, n) => n + 1);
        Task.Run(work).ContinueWith(t =>
        {
            if (t.Status != TaskStatus.RanToCompletion) return;
            try
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_offloadRendered.TryGetValue(lane, out var done) && done >= mine) return;
                    _offloadRendered[lane] = mine;
                    render(t.Result);
                }));
            }
            catch { /* 窗口已关，结果没地方放 */ }
        }, TaskScheduler.Default);
    }

    /// <summary>每类后台读取已发起的次数（发起方可能不在 UI 线程 ⇒ 用并发字典）。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _offloadIssued = new();

    /// <summary>每类后台读取已渲染过的最大序号（只在 Dispatcher 回调里读写）。</summary>
    private readonly Dictionary<string, int> _offloadRendered = new();

    private void RenderOc(GpuOcStateDto? dto)
    {
        _oc = dto;

        if (dto is null)
        {
            // 连 DTO 都没拿到（这一拍读取失败 / 后端线路断了）：卡片留着，但一个能点的都没有
            OcNameBox.Visibility = Visibility.Collapsed;
            OcNow.Text = "--";
            OcAutoSwitch.IsOn = false;
            SyncOcEnabled();
            return;
        }

        var cap = dto.Cap;
        var limits = dto.Limits;

        // 型号（nvmlDeviceGetName）。标签位置有限，而 NVML 给的全名是
        // 「NVIDIA GeForce RTX 5070 Ti Laptop GPU」—— 厂商/系列/机型后缀在这一页没有信息量，
        // 裁法在 Core（GpuNaming.Short，有单测覆盖各种卡名）；全名仍挂在悬停提示里。
        var name = cap?.Name ?? "";
        var shortName = GpuNaming.Short(name);
        OcName.Text = shortName;
        OcNameBox.ToolTip = name.Length > 0 ? name : null;
        OcNameBox.Visibility = shortName.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        // ⚠️ 改范围也可能连带改 Value（换 Maximum 会把值夹进来）—— 那同样是"回填"，不是用户拖动。
        _ocSyncing = true;
        ApplySliderRange(OcCoreSlider, limits?.GpuOcCore?.Min, limits?.GpuOcCore?.Max,
            cap?.Core?.EffMin, cap?.Core?.EffMax, -1000, 1000);
        ApplySliderRange(OcMemSlider, limits?.GpuOcMem?.Min, limits?.GpuOcMem?.Max,
            cap?.Mem?.EffMin, cap?.Mem?.EffMax, -1000, 3000);

        // 滑块与按钮的可用性**只由 SyncOcEnabled 判定**（别在这里再设一遍 IsEnabled，
        // 否则"能不能写"会有两个真源，按钮漏判就是 2026-11-07 那个 bug 的形状）。
        // 只显示驱动里当前真正生效的值。⚠️ **有待应用的改动时别盖回去**（那正是"弹回原位"），
        //    正拖着滑块时同样不盖（会跟用户抢手柄）。
        _ocSyncing = true;
        if (_ocCorePending is null && !OcCoreSlider.IsMouseCaptureWithin)
            OcCoreSlider.Value = cap?.Core?.Eff ?? 0;
        if (_ocMemPending is null && !OcMemSlider.IsMouseCaptureWithin)
            OcMemSlider.Value = cap?.Mem?.Eff ?? 0;
        _ocSyncing = false;

        _ocDraggingGuard = true;
        SyncOcLabels();
        _ocDraggingGuard = false;

        // 「已生效」= 驱动里此刻真正在用的偏移，和上面两个滑块的**待应用值**不是一回事：
        // 拖了滑块没点应用时，这两个数字不会变（这行就是用来区分"拖了"和"生效了"）。
        OcNow.Text = cap?.Ok == true
            ? Loc.T($"已生效 核心 {Signed(cap.Core?.Eff)} / 显存 {Signed(cap.Mem?.Eff)} MHz")
            : "--";

        _ocNvml = dto.Status;
        UpdateOcLive();

        // 「重启后自动应用」只认后端真值（与其它开关同一条规矩：点击不改状态，
        // 写完/读回才渲染）。ToolTip 分三支：关着说什么、开着但没值（0/0）怎么办、
        // 开着且有值时怎么改怎么清 —— 用户最常问的就是这三个。
        var autoOn = dto.Auto?.Enabled == true;
        var autoCore = dto.Auto?.Core ?? 0;
        var autoMem = dto.Auto?.Mem ?? 0;
        var demoted = dto.Auto?.Demoted == true;
        var autoNote = dto.Auto?.Note;
        OcAutoSwitch.IsOn = autoOn;
        var conflictTip = string.IsNullOrEmpty(dto.Conflict)
            ? "" : GpuOcConflict.Message(dto.Conflict) + "\n\n";
        OcAutoSwitch.ToolTip = conflictTip + (
            // 被硬件防护自动关掉的（上次蓝屏 / 显卡驱动反复重置）：先说清为什么，
            // 否则用户只会看到开关自己变灰、以为设置丢了。
            demoted && !autoOn
                ? (string.IsNullOrWhiteSpace(autoNote)
                       ? Loc.T("上次崩溃后已被自动关闭。确认机器稳定后可以重新打开。")
                       : autoNote)
                  + Loc.T("\n不是故障：这是硬件防护在拦「重启后照旧写回可疑值」造成的连环崩溃。")
                : !autoOn
                    ? Loc.T("打开后，开机和睡眠唤醒时自动把已经生效的超频写回驱动")
                      + Loc.T("（驱动本身不保存超频值，重启必会归零）。\n")
                      + Loc.T("只记录已经生效的值：拖了滑块请先点「应用」，再打开这个开关。")
                    : autoCore == 0 && autoMem == 0
                        ? Loc.T("已开启，但记住的是 0 / 0：先把滑块拖到想要的值点「应用」，")
                          + Loc.T("之后开机与睡眠唤醒才会写回。")
                        : Loc.T($"已开启：开机与睡眠唤醒时自动写回 核心 {Signed(autoCore)} / 显存 {Signed(autoMem)} MHz")
                          + Loc.T("（驱动本身不保存超频值，重启必会归零）。\n")
                          + Loc.T("改完点「应用」会自动更新记录；点「复位」会把记录清成 0，开机不再写回。"));

        SyncOcEnabled();
    }

    /// <summary>
    /// 「超频 / 复位能不能点」的**唯一判定处**（2026-11-07 补）：NVML 读不到显卡时
    /// （核显模式下独显被固件整个隐藏，`nvmlDeviceGetHandleByIndex` 直接失败），
    /// 两个滑块和两个按钮必须**一起**置灰。
    ///
    /// 改之前这里只给滑块设了 IsEnabled，两颗按钮全生命周期只在请求进行中临时禁用 ——
    /// 于是核显模式下按钮亮着、点了**必然失败**：写路径在 <see cref="QControl.Hal.Nvml.NvmlOc"/>
    /// 的 `Open()` 就抛了，用户拿到的是一句 NVML 的英文异常串。
    ///
    /// ⚠️ 判据只认 **NVML 自己的回读**（cap.ok / available），**不拿 `gfx_mode` 当开关**：
    ///    EC 里那个值只是"存着、下次开机才生效"，切完没重启时它已经变了、显卡却还在正常工作
    ///    （反过来也一样）。`gfx_mode` 只用来**解释原因**（见 <see cref="OcOffReason"/>）。
    /// ⚠️ 也**不按 admin_hint 禁用**：本机实测权限判定会偶发假值（见 AppState.GpuOcState 注释），
    ///    宁可让用户点一下拿到驱动给的真实报错。
    /// ⚠️ 第三方超频工具接管时同样整组置灰：后端四条写入路径已全拦，"看着能操作、
    ///    其实一定失败"比一片灰更误导 —— 与 CPU 卡 TS / XTU 接管同一条规矩（2026-11-29）。
    ///    只灰可操作区，状态行「第三方接管」与「已生效」读数保留可看；对方退出后下一拍自动恢复。
    /// </summary>
    private void SyncOcEnabled()
    {
        var dto = _oc;
        var live = dto is { Ok: true, Cap.Ok: true } && dto.Available != false;
        var locked = live && !string.IsNullOrEmpty(dto!.Conflict);

        OcCoreSlider.IsEnabled = live && !locked && dto?.Cap?.Core?.Raw is not null;
        OcMemSlider.IsEnabled = live && !locked && dto?.Cap?.Mem?.Raw is not null;
        // ⚠️ 2026-11-29 用户要求：显卡超频「应用」**一直可以点**，不再按"有没有待应用的改动"置灰。
        //    点一次 = 把当前两条滑块的值写进驱动，哪怕和已生效值相同（重写一次没有副作用）。
        //    仍挡三种情况：① live=false（NVML 读不到显卡，写了必失败 —— 2026-11-07 那个 bug）；
        //    ② _ocBusy（请求进行中防重入，Click 里也有 if 兜底）；③ 第三方工具接管（后端必拦）。
        OcApplyButton.IsEnabled = live && !locked && !_ocBusy;
        OcResetButton.IsEnabled = live && !locked && !_ocBusy;
        // 「重启后自动应用」也要 live：读不到显卡就没法记录"当前生效值"（后端会拒绝）。
        OcAutoSwitch.IsEnabled = live && !locked && !_ocBusy;

        string text;
        string? tip;
        if (live)
        {
            var conflict = dto!.Conflict;
            text = !string.IsNullOrEmpty(conflict)
                ? Loc.T("第三方接管")
                : dto.AdminHint == false ? Loc.T("需管理员权限") : Loc.T("就绪");
            tip = string.IsNullOrEmpty(conflict) ? null : GpuOcConflict.Message(conflict);
        }
        else
        {
            (text, tip) = OcOffReason(dto);
        }

        // 每秒都会走一趟：内容没变就别赋（赋 Text 会连带重排这一行）
        if (OcState.Text != text) OcState.Text = text;
        ConsoleLayout.SetStatus(OcStateBox,OcState,text == Loc.T("就绪"));
        // ⚠️ 字符串要比**值**：OcOffReason 每次都新建一个内容相同的串，
        //    用 ReferenceEquals 永远判不等 ⇒ 每秒白赋一次（这段注释原本就是这个意思）
        if ((string?)OcStateBox.ToolTip != tip) OcStateBox.ToolTip = tip;
    }

    /// <summary>超频不可用时，右上角那个标签写什么、为什么（点不了的东西必须能问出原因）。</summary>
    private (string Text, string Tip) OcOffReason(GpuOcStateDto? dto)
    {
        // 集显输出：固件把独显整个隐藏 —— 这是"核显模式"下超频用不了的直接原因
        if (_status?.GfxMode is 3)
            return (Loc.T("核显模式"),
                Loc.T("现在是集显输出模式：独显不参与，NVIDIA 驱动不暴露设备，超频与复位都无处下发。\n")
                + Loc.T("在「显卡模式」里切回混合输出或独显直连，重启后这里会自动恢复可用。"));

        if (dto is null)
            return (Loc.T("读不到 NVML"),
                Loc.T("读不到 NVIDIA 的超频接口（nvml.dll）：驱动没装 / 没加载，或者独显被固件隐藏了。"));

        var why = dto.Cap?.Error is { ValueKind: JsonValueKind.String } err ? err.GetString() : null;
        return (Loc.T("不可用"),
            Loc.T("NVML 读不到显卡，超频与复位都无处下发。")
            + (string.IsNullOrWhiteSpace(why) ? "" : "\n" + why));
    }


    /// <summary>
    /// 可拖范围 = LIMITS（项目边界）∩ 驱动允许（capability 的 eff_min/eff_max）。
    /// ⚠️ LIMITS 的键是 model.json 里的名字（gpu_oc_core / gpu_oc_mem），不是 core/mem。
    /// </summary>
    private static void ApplySliderRange(Slider slider, long? limitMin, long? limitMax,
        long? driverMin, long? driverMax, double fallbackMin, double fallbackMax)
    {
        var lo = limitMin ?? (long)fallbackMin;
        var hi = limitMax ?? (long)fallbackMax;
        slider.Minimum = Math.Max(lo, driverMin ?? lo);
        slider.Maximum = Math.Min(hi, driverMax ?? hi);
    }

    private void SyncOcLabels()
    {
        if (_ocDraggingGuard) return;      // 别在"按快照回填"的过程中再触发一轮
        OcCoreValue.Text = Signed((long)OcCoreSlider.Value);
        OcMemValue.Text = Signed((long)OcMemSlider.Value);
    }

    /// <summary>
    /// 超频滑块动了：只更新数字、记下"待应用"的值，**不写硬件**（点「应用」才写）。
    /// ⚠️ 记这个待应用值是为了挡住 5 秒一次的刷新：没有它，拖完松手还没点应用，
    ///    下一拍就把滑块按驱动真值盖回去 —— 用户看到的就是"自己弹回原位"。
    /// </summary>
    private void OcSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        SyncOcLabels();
        if (_ocSyncing) return;            // 回填，不是用户操作

        if (ReferenceEquals(sender, OcCoreSlider)) _ocCorePending = (long)Math.Round(e.NewValue);
        else _ocMemPending = (long)Math.Round(e.NewValue);

        SyncOcEnabled();                   // 刷新就绪提示（「应用」现在恒亮，不再看有没有待提交值）
    }



    private void UpdateOcLive()
    {
        var gpu = _status?.Gpu;
        var nv = _ocNvml;

        _ocRows["clock"].Set(gpu?.Clock is { } clock ? Fmt(clock) + " MHz" : null);
        _ocRows["mem"].Set(nv?.MemClock is { } mem ? Fmt(mem) + " MHz" : null);
        // ⚠️ pstate 判 `is not null` 而不是真值：P0 就是 0，写 `!= 0` 会把
        //    "正处在最高性能档"这条最该看到的信息吞掉。
        _ocRows["ps"].Set(nv?.Pstate is { } ps ? "P" + ps.ToString(CultureInfo.InvariantCulture) : null);
        _ocRows["temp"].Set(gpu?.Temp is { } temp ? Fmt(temp) + " °C" : null);
        _hotspot?.Set(gpu?.Hotspot is { } hot ? Fmt(hot,1) + " °C" : null);
        _ocRows["power"].Set(gpu?.Power is { } power ? Fmt(power, 1) + " W" : null);
        // 当前链路（不是上限）：读不到就整行隐藏，与其余行同一规矩。
        // 文案在 Core/Display/PcieLink，带宽按每 lane 有效速率算。
        _ocRows["pcie"].Set(PcieLink.Describe(gpu?.PcieGen, gpu?.PcieWidth));

        // 全缺就整块收起（项目规矩：不留「--」、不补 0、不拿旧值凑数）
        OcLive.Visibility = _hotspot?.Root.Visibility == Visibility.Visible ||
            _ocRows.Values.Any(r => r.Root.Visibility == Visibility.Visible)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private async void OcApply_Click(object sender, RoutedEventArgs e)
    {
        if (_ocBusy) return;
        _ocBusy = true;
        SyncOcEnabled();          // 两颗按钮一起禁用（恢复见 finally）
        try
        {
            var body = new JsonObject
            {
                ["core"] = (long)OcCoreSlider.Value,
                ["mem"] = (long)OcMemSlider.Value,
            };
            var result = await Task.Run(() => _api.Post("/api/gpu/oc", body));

            // 后端逐项读回校验，失败原因直接透出来（不做"发出去就算成功"）
            var detail = new List<string>();
            foreach (var key in new[] { "core", "mem" })
                if (result.Raw?[key]?["error"] is JsonValue err && err.TryGetValue<string>(out var s) && s.Length > 0)
                    detail.Add(s);

            Toast(result.Ok ? Loc.T("超频已生效")
                    : detail.Count > 0 ? string.Join("；", detail) : result.Why(Loc.T("失败")),
                result.Ok);
        }
        finally
        {
            _ocBusy = false;
            // 写完（或写失败）都清掉"待应用"：滑块该回到驱动真值，别再钉在拖出来的位置
            _ocCorePending = null;
            _ocMemPending = null;
            // ⚠️ 别写死成 IsEnabled = true：显卡读不到时这两颗按钮本来就该是灰的
            SyncOcEnabled();
            RefreshOc();
        }
    }

    private async void OcReset_Click(object sender, RoutedEventArgs e)
    {
        if (_ocBusy) return;
        _ocBusy = true;
        SyncOcEnabled();
        try
        {
            var result = await Task.Run(() => _api.Post("/api/gpu/oc/reset", new JsonObject()));
            Toast(result.Ok ? Loc.T("已复位出厂频率") : result.Why(Loc.T("复位失败")), result.Ok);
        }
        finally
        {
            _ocBusy = false;
            // 复位 = 两条偏移归零：待应用的值一并作废，滑块回到驱动真值
            _ocCorePending = null;
            _ocMemPending = null;
            // ⚠️ 别写死成 IsEnabled = true：显卡读不到时这两颗按钮本来就该是灰的
            SyncOcEnabled();
            RefreshOc();
        }
    }

    /// <summary>
    /// 「重启后自动应用」开关（2026-12-02）。点一次只改配置，**不写硬件** ——
    /// 真正写入发生在下次开机 / 唤醒（后端 `ReplayGpuOc`）。
    ///
    /// ⚠️ 同其它开关：点击不改 <c>IsOn</c>，成败都回来后端真值。
    /// ⚠️ 打开时后端记的是**驱动里此刻生效**的值；滑块上拖了没点应用的改动不会被记住
    ///    （否则会凭空多出一档没人确认过的偏移）。所以这里要明确告诉用户"先点应用"。
    /// </summary>
    private async void OcAuto_Click(object sender, RoutedEventArgs e)
    {
        if (_ocBusy) return;
        var want = !OcAutoSwitch.IsOn;

        _ocBusy = true;
        SyncOcEnabled();
        try
        {
            var result = await Task.Run(() => _api.Post("/api/gpu/oc/auto",
                new JsonObject { ["enabled"] = want }));

            if (!result.Ok)
            {
                Toast(result.Why(Loc.T("保存失败")), false);
                return;
            }

            var noop = result.Raw?["noop"] is JsonValue nv && nv.TryGetValue<bool>(out var b) && b;
            Toast(want
                    ? noop
                        ? Loc.T("已开启：但当前偏移是 0，把滑块拖到想要的值点「应用」后才会被记住")
                        : Loc.T("已开启：开机与睡眠唤醒时自动写回这组超频值")
                    : Loc.T("已关闭：开机不再自动应用超频"),
                true);
        }
        finally
        {
            _ocBusy = false;
            SyncOcEnabled();
            RefreshOc();        // 回读真值（含后端记下的 core/mem，ToolTip 要用）
        }
    }

    // ================================================================ 造控件

    private void BuildModes()
    {
        for (var i = 0; i < Modes.Length; i++)
        {
            var spec = Modes[i];

            var button = new CardButton
            {
                Style = (Style)FindResource("ModeCard"),
                Margin = new Thickness(0),
                // 开关开着时切档会一并切到该档对应的电源计划（开关关掉即隔离），文案别写成无条件
                ToolTip = Loc.T("往 EC 的 APMD 下发该档位；开关开着时一并切到该档对应的电源计划"),
            };
            {
                button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                button.MinHeight = 69;
                button.Padding = new Thickness(9,7,9,7);
                var mark = UiKit.Icon(spec.Icon,18);
                mark.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,i switch
                    { 0 => "Ok2Brush",1 => "AccBrush",_ => "WarnBrush" });
                var modeName = ConsoleLayout.Value(spec.Name);
                modeName.FontSize = 14;
                var title = ConsoleLayout.Inline(mark,modeName);
                var check = UiKit.Icon(Icons.Check,15);
                check.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"AccBrush");
                check.SetBinding(VisibilityProperty,new System.Windows.Data.Binding("IsOn")
                    { Source=button,Converter=new BooleanToVisibilityConverter() });
                var modeHeading = ConsoleLayout.Pair(title,check);
                modeHeading.MinHeight = 21;
                var details = ConsoleLayout.Note(spec.Desc);
                button.SizeChanged += (_,e) =>
                {
                    if (!e.WidthChanged) return;
                    var narrow = e.NewSize.Width < 157;
                    details.FontSize = narrow ? 12 : 13;
                    button.Padding = narrow ? new Thickness(6,7,6,7) : new Thickness(9,7,9,7);
                };
                button.Content = ConsoleLayout.Column(modeHeading,details);
            }
            var number = spec.Number;
            button.Click += (_, _) => OnModeClick(spec.Key, number);
            _modeButtons[spec.Key] = button;

            // 每档下面原来还会挂一行「CPU 35 W」的功耗墙，2026-11-12 整块删了
            // （用户："CPU 的功耗墙也删了"）—— 它靠"进档后采一次"学出来，而固件那头
            // 的墙会随温度和过渡期漂，永远有一部分时间对不上，不如不显示。
            // ⚠️ 必须是 Grid 不是 StackPanel：StackPanel 按内容高度排按钮，
            // 说明文字多一行的那档会比其余两档高；Grid 会把按钮拉到整行高度，
            // 配合 ModesHost/GfxHost 的共享行高，三档与显卡三档一起等高。
            var box = EcBlockUi.Shade(button,button,fullCard:true);
            box.Margin = new Thickness(i * 2.5, 0, (Modes.Length - i - 1) * 2.5, 0);

            Grid.SetColumn(box, i);
            ModesHost.Children.Add(box);
        }
    }

    /// <summary>
    /// 三档下面那一行开关：左边一句说明、右边一颗开关。
    ///
    /// 这是原厂控制中心的行为（拔电切办公、插回电恢复原档），2026-10-31 起对齐，
    /// 真源 `presets.perf.auto_office_on_battery`（默认开）。执行在**后端采样线程**上
    /// （见 AppState.PowerMode.cs）—— 关掉界面照样生效，这里只负责开合与显示。
    ///
    /// ⚠️ 「开机恢复上次性能模式」是**固定行为、没有开关**（2026-12-07 定）：
    ///    开机就按 `perf.last_mode` 重放一次档位（EC 的 APMD 不跨重启保持，不补这一下
    ///    固件就按默认档位限 GPU TGP —— G16 Pro 表现为开机 100 W、点一次狂暴才 145 W）。
    ///    所以这里只有这一行，别再给它加开关。
    ///
    /// ⚠️ 说明只留一行、细节进 tooltip：三档模式卡下面这块是"一屏装得下"页面的余量，
    ///    多一行小字就会把电源计划那块挤下去。
    /// ⚠️ 开关**点击不改 IsOn**（项目铁律），写完统一走 <see cref="SyncAutoRow"/> 读回真值。
    /// </summary>
    private void BuildAutoRow()
    {
        AutoHost.Children.Add(BuildSwitchRow(
            Loc.T("拔电时自动切办公模式"),
            Loc.T("原厂控制中心就是这样：用电池时自动切到办公模式（省电、更安静），")
            + Loc.T("插回适配器再恢复成拔电前那一档。\n")
            + Loc.T("在电池上自己换了档，就不再做恢复 —— 以你的选择为准。\n")
            + Loc.T("需要管理员权限且「EC 控制」开着，否则什么都不会发生（只记一行日志）。"),
            OnAutoOfficeClick, out _autoSwitch));
    }

    /// <summary>
    /// 造一行「说明 + 右侧开关」。视觉与设置页那些开关行同一个观感。
    /// </summary>
    private FrameworkElement BuildSwitchRow(string text, string tip,
                                            RoutedEventHandler onClick, out SwitchButton sw)
    {
        sw = new SwitchButton
        {
            Style = (Style)FindResource("SwitchButton"),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        sw.Click += onClick;

        var label = new TextBlock
        {
            Text = text,
            Style = (Style)FindResource("RowLabel"),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tip,
        };

        {
            label.TextWrapping = TextWrapping.Wrap;
            label.Margin = new Thickness(0,0,ConsoleLayout.ActionGap,0);
        }
        // 一行：标签占满余量、开关钉在右
        var line = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(sw, Dock.Right);
        line.Children.Add(sw);
        line.Children.Add(label);
        return line;
    }

    /// <summary>
    /// 按真值渲染那一行：开关状态来自配置，显示与否看「有电池 + 有性能模式」。
    /// 两件都成立才摆出来 —— 台式机没有"拔掉适配器"这回事，未适配机型也没有档位可切。
    /// </summary>
    private void SyncAutoRow()
    {
        if (_autoSwitch is null) return;
        _autoSwitch.IsOn = _api.AutoOfficeOnBattery;
        AutoHost.Visibility = _hasPerf && _battPresent == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnAutoOfficeClick(object sender, RoutedEventArgs e)
    {
        if (_autoSwitch is null || _autoBusy) return;
        var want = !_autoSwitch.IsOn;         // 点击本身不改 IsOn，这里以当前真值取反

        _autoBusy = true;
        _autoSwitch.IsEnabled = false;
        try
        {
            // 走通用配置项接口（与「启动默认页」「传感器数据源」同一条路），不动 HTTP 契约
            var result = await Task.Run(() => _api.Post("/api/model/preset", new JsonObject
            {
                ["path"] = new JsonArray("perf", "auto_office_on_battery"),
                ["value"] = want,
            }));

            Toast(result.Ok
                    ? want
                        ? Loc.T("已开启：拔掉适配器自动切办公模式，插回电恢复原来那一档")
                        : Loc.T("已关闭：插拔电源不再改动性能模式")
                    : result.Why(Loc.T("保存失败")),
                result.Ok);
        }
        finally
        {
            _autoBusy = false;
            _autoSwitch.IsEnabled = true;
            SyncAutoRow();      // 成败都回到真值
        }
    }

    // ================================================================ 电源计划联动隔离开关

    /// <summary>
    /// 按真值渲染「切模式时同步切换电源计划」那一行：状态来自配置，没有系统模式能力的机型整行收起
    /// （切档本身就不存在，摆个开关没有意义）。点击不改 IsOn，成败都走这里回填。
    /// </summary>
    private void SyncFollowRow()
    {
        if (FollowPlanRow is null) return;
        FollowPlanSwitch.IsOn = _api.FollowPowerPlan;
        FollowPlanRow.Visibility = _hasPerf ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void FollowPlanSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_followPlanBusy) return;
        var want = !FollowPlanSwitch.IsOn;     // 点击本身不改 IsOn，这里以当前真值取反

        _followPlanBusy = true;
        FollowPlanSwitch.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/model/preset", new JsonObject
            {
                ["path"] = new JsonArray("perf", "follow_power_plan"),
                ["value"] = want,
            }));

            Toast(result.Ok
                    ? want
                        ? Loc.T("已开启：切系统模式时同步切换电源计划")
                        : Loc.T("已关闭：切系统模式不再改动电源计划")
                    : result.Why(Loc.T("保存失败")),
                result.Ok);
        }
        finally
        {
            _followPlanBusy = false;
            FollowPlanSwitch.IsEnabled = true;
            SyncFollowRow();      // 成败都回到真值
        }
    }

    /// <summary>
    /// 造显卡模式卡。档位清单由 <see cref="GfxModePolicy.Drawable"/> 给（已验证 = 档案声明的，
    /// 未适配 = 三档全摆但可能带「未验证」角标）。
    ///
    /// ⚠️ 角标不是装饰：未验证的档位写进去如果固件不认，重启后可能黑屏只能刷 BIOS。
    ///    所以验证过的档位**不标**，没证据的才标 —— 卡片数与角标都跟着证据走。
    ///    未用到的列宽压成 0，一两张卡也会铺满这一行。
    /// </summary>
    private void BuildGfx(IReadOnlyList<long> codes, bool verified,
                          IReadOnlyList<int> declared, IReadOnlyList<int> accepted)
    {
        GfxHost.Children.Clear();
        GfxHost.RowDefinitions.Clear();
        _gfxButtons.Clear();

        var n = codes.Count;
        for (var i = 0; i < n; i++)
        {
            var (code, name, desc, icon) = Array.Find(GfxModes, g => g.Code == codes[i]);
            // 1..3 之外的值 ApplyCaps 已经滤掉；这里只是不让它变成一张空白卡
            if (name is null) continue;

            var proven = GfxModePolicy.IsProven(declared, verified, (int)code, accepted);

            var button = new CardButton
            {
                Style = (Style)FindResource("GfxCard"),
                Margin = new Thickness(0, 0, i == n - 1 ? 0 : 8, 0),
                // 说明只进 tooltip（卡上不放那行小字）
                ToolTip = (proven ? "" : Loc.T("这一档还没在本机验证过：写入前要勾选确认，固件是否接受只能重启后看。\n"))
                          + (_api.GfxDesc(code) ?? desc),
            };
            var value = code;
            button.Click += (_, _) => OnGfxClick(value);
            _gfxButtons[code] = button;

            {
                var badge = UiKit.Icon(icon,18);
                badge.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, GfxHost.Children.Count switch
                    { 0 => "Ok2Brush",1 => "AccBrush",_ => "WarnBrush" });
                var labelRow = ConsoleLayout.Inline(badge,ConsoleLayout.Value(name));
                if (!proven) labelRow.Children.Add(ConsoleLayout.Note(Loc.T("未验证")));
                var hint = ConsoleLayout.Note(code switch
                {
                    1 => Loc.T("核显输出，独显按需渲染"),
                    2 => Loc.T("独显输出，核显停用"),
                    3 => Loc.T("核显输出，独显停用"),
                    _ => desc
                });
                hint.Margin = new Thickness(10,0,0,0);
                hint.FontSize = 12;
                hint.VerticalAlignment = VerticalAlignment.Center;
                hint.TextAlignment = TextAlignment.Right;
                var line = new DockPanel { Children = { labelRow,hint } };
                button.Content = line;
                button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                button.Margin = new Thickness(0,0,0,5);
                button.Padding = new Thickness(10,4,10,4);
                button.MinHeight = 36;
                Grid.SetRow(button,GfxHost.RowDefinitions.Count);
                GfxHost.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }
            GfxHost.Children.Add(button);
        }
    }

    // ================================================================ 小工具

    private void Toast(string text, bool ok) => (Window.GetWindow(this) as MainWindow)?.Toast(text, ok);

    private static string ModeLabel(string key) => key switch
    {
        "office" => Loc.T("办公模式"),
        "game" => Loc.T("游戏模式"),
        "beast" => Loc.T("狂暴模式"),
        _ => key,
    };

    private static string Fmt(double value, int digits = 0)
        => value.ToString(digits == 0 ? "F0" : "F" + digits.ToString(CultureInfo.InvariantCulture),
            CultureInfo.InvariantCulture);

    private static string Fmt(long value) => value.ToString(CultureInfo.InvariantCulture);

    /// <summary>带符号的 MHz（+120 / -40 / 0）。</summary>
    private static string Signed(long? value)
        => value is not { } v ? "--" : (v > 0 ? "+" : "") + v.ToString(CultureInfo.InvariantCulture);
}
