using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Core.FanCurve;
using QControl.Core.History;
using QControl.App.HotKey;
using QControl.App.Mem;
using QControl.App.Osd;
using QControl.App.Ui;
using QControl.Core.Model;
using QControl.Core.Power;
using QControl.Core.Sensors;
using QControl.Hal.Ec;
using QControl.Hal.Nvml;
using QControl.Hal.Sensors;
using QControl.Hal.Sys;
using QControl.Hal.Wmi;

namespace QControl.App;

/// <summary>
/// 进程级状态：把 ModelStore / Device / EcHal / 传感器串成一份快照。
///
/// 采样循环（后台线程按固定间隔把各段拼成一帧缓存）：
/// `Start()` 起一个每秒跑一次的线程，`/api/status` 直接读它刷出来的那一帧。
///
/// ⚠️ P6-a 曾经是"请求来了现算"，读数是准的，但 `/api/history` 会变成
///    "只有开着页面时才有点"。现在改成真正的采样循环（2026-10-19）。
/// </summary>
public sealed partial class AppState : IDisposable
{
    /// <summary>原厂软件进程名（小写比较）。关掉界面后守护进程仍驻留，会和我们抢 FN 键。</summary>
    private static readonly string[] VendorProcs =
    [
        "controlcenter.exe", "controlcenterdaemon.exe", "cdsosrv.exe",
        "hkeyosdsvis.exe", "hkeyuserps.exe",
    ];

    private readonly ModelStore _model;
    private readonly StatusSnapshot _sensors;
    /// <summary>
    /// NVML（显卡超频 + **GPU 读数**）。懒加载：nvml.dll 是 NVIDIA 驱动库，
    /// 加载 + 初始化要占一份工作集，所以字段初始化就写 <c>Instance</c> 等于在构造期
    /// 就把整个库拖进常驻内存。
    /// ⚠️ 2026-11-03 起**读数也走它**（<see cref="NvmlSensors"/>，经 GpuSensors 的懒路径）：
    ///    第一条采样就会初始化，所以"不玩超频就白养着"这句不再成立 —— 换来的是
    ///    每秒少起一个 nvidia-smi 进程。超频端点仍然复用同一个实例。
    /// </summary>
    private NvmlOc? _nvml;
    private NvmlOc Nvml => _nvml ??= NvmlOc.Instance;

    /// <summary>
    /// 显卡名（NVML 原样字符串，取不到给空串）。只为档案 `ec.fans_by_gpu` 判风扇路数用 ——
    /// 同一型号不同代显卡的风扇数不同，SMBIOS 与 SKU 都分不开。
    /// 失败一律返回空串：判不出路数就保持档案默认，不抛。
    /// </summary>
    private static string GpuNameForFans()
    {
        try { return NvmlOc.Instance.Capability()["name"]?.GetValue<string>() ?? ""; }
        catch { return ""; }
    }

    private readonly EcHal _ec;
    private readonly FanCurveEngine _fan;

    /// <summary>
    /// 「这台机器实测是三路风扇」的跨重启备忘（`&lt;配置目录&gt;\state\fan-count.json`）。
    /// null = 配置目录拿不到，不记（只影响下次启动要不要重探）。
    /// </summary>
    private readonly FanCountMemo? _fanMemo;
    /// <summary>备忘用的机器身份键（SMBIOS 厂商+型号+主板型号），见 <see cref="FanCountMemo.KeyFor"/>。</summary>
    private readonly string? _fanMemoKey;

    /// <summary>
    /// 「这台机器风扇满转能到多少转」的跨重启备忘（`&lt;配置目录&gt;\state\fan-rpm-peak.json`）。
    /// 转速环的满量程用它 —— EC 没有"最大转速"这个字段，只能记日常采样里见过的峰值。
    /// </summary>
    private readonly FanRpmScaleMemo? _rpmScale;

    /// <summary>转速环当前该用的满量程（≥ 5000；观察到过更高就用更高）。</summary>
    public int FanRpmScale => _rpmScale?.ScaleFor(_fanMemoKey) ?? FanRpmScaleMemo.DefaultScale;

    /// <summary>
    /// 风扇接管租约文件（`state\fan-lease.json`）。在首次接管写入前落盘并每 5 秒
    /// 续期；正常交回后删除。上次进程被强杀/崩溃没来得及交回时，下次启动先读它并把风扇交回固件。
    /// </summary>
    private readonly string? _fanLeasePath;
    private bool _fanLeaseOwned;
    private long _fanLeaseWrittenAt;
    private Process? _fanRecoveryAgent;
    private readonly object _leaseLock = new();
    private bool _agentReady;
    private EventWaitHandle? _pendingReady;

    /// <summary>
    /// 「这台机器哪些显卡模式被固件接受过」的跨重启备忘（`&lt;配置目录&gt;\state\gfx-modes.json`）。
    /// 未适配机型放开三档之后，勾选门按机器只问一次（Acknowledge）；accepted/rejected
    /// 是兼容既有备忘的字段，没有运行时写入方（0x0203 回读是上次开机的 SAPD，不能当证据）。
    /// null = 配置目录拿不到，不记（只影响下次要不要重新勾选）。
    /// </summary>
    private readonly GfxModeMemo? _gfxMemo;

    /// <summary>
    /// 曲线引擎的硬件适配层（把 EcHal 的 JsonObject 快照翻成强类型读数）。
    /// 单独留一份引用，方便以后在这里挂诊断；引擎本身只认 IFanHardware。
    /// </summary>
    private readonly EcFanHardware _fanHw;
    private readonly OsdWindow _osd;
    private readonly HotkeyService _hotkey;
    internal bool? FnLocked => _hotkey.FnLocked;

    /// <summary>
    /// 系统开关类提示（CapsLock / NumLock / ScrollLock / 触控板 / 麦克风）。
    /// 走**轮询系统状态**，不碰 EC —— 这几个键在 EC 事件里只有一个笼统的 `evid=0x06`，
    /// 分不出按的是哪个（2026-11-25 实测，见 <see cref="Osd.KeyWatch"/>）。
    /// </summary>
    private readonly Osd.KeyWatch _keyWatch;

    /// <summary>
    /// 媒体键（播放/暂停、停止、上一首、下一首）的低级键盘钩子。
    /// **只在「全我们」/「两边都弹」模式下装**，其余模式不装 —— 常驻全局钩子不该白挂在系统上。
    /// </summary>
    private readonly Osd.MediaKeyWatch _mediaKeys;
    /// <summary>锁定 Win 键（低级键盘钩子，进程内，退出即自动恢复）。见 <see cref="Input.WinKeyLock"/>。</summary>
    private readonly Input.WinKeyLock _winLock = new();
    private readonly object _lock = new();

    /// <summary>
    /// 历史曲线的**时间窗（秒）**。缓冲区保留"最近这么久"的采样，**不是固定 150 个点**。
    ///
    /// ⚠️ 2026-11-01 之前限的是点数（`HistoryLen = 150`），于是卡片上写「最近 150 秒」、
    ///    悬停却能查到 154 秒前 —— 采样是"睡到下一拍"（`Thread.Sleep(1000 - spent)`），
    ///    每拍实际 1.000~1.9 秒（读 EC 0.45s 节流的拍子必然超时且不补偿），
    ///    150 个点的时间跨度天然大于 150 秒。实测：150 点 / 152.077 秒 / 27 拍超时。
    ///    限秒之后点数会浮动（约 145~152），文案和悬停数字才对得上。
    ///
    /// 总览可选 60 或 150 秒，历史配置中的其它时长按默认档处理。
    /// </summary>
    public int HistoryWindowSec
        => HistoryWindow.From(_model.Get(HistoryWindow.ConfigSection, HistoryWindow.ConfigKey));

    /// <summary>
    /// 采样间隔：**插电 0.5 秒，电池上 2 秒**。
    ///
    /// 插电这一档 2026-11-15 从 1 秒提到 0.5 秒。能提的前提是同一轮把 EC 的人为节流
    /// 去掉了（读→读不再等 50 ms、读→写不再等 450 ms，见 `GmWmi.Throttle`）：
    /// 整帧从 76 ms 掉到 20 ms 上下，翻倍采样率之后每秒的 CPU 占用仍只有约 4% 单核，
    /// 而界面上的温度/转速/占用从"一秒一跳"变成"半秒一跳"，拔插电源、开负载的反应都跟手了。
    ///
    /// 为什么电池上**不提**：托盘常驻的采样是这台机器上唯一"永远在跑"的定时活动，
    /// 拔电时那份开销是纯浪费 —— 曲线的可读性在 2 秒一档完全不变。
    ///
    /// 不受这条影响的东西（有意为之）：
    ///   · **风扇曲线**在 `FanCurveEngine` 自己的线程里每秒一轮，不等采样拍 ——
    ///     降采样只让它的输入温度变旧，写 EC 的节奏不变；
    ///   · 拔电自动切办公按**墙钟**（`TickCount64`）计时，不数拍；
    ///   · 历史落盘由 `HistoryStore` 按 5 秒节流，与拍频无关。
    ///
    /// ⚠️ 按**拍**轮转的那些慢变量（显卡模式 10 拍 / PCH 5 拍 / 厂商进程 10 拍 /
    ///    EC 探活 60 拍 / 曲线自愈 30 拍 / trim 60 拍）跟着拍频一起变快或变慢：
    ///    插电时它们分别是 5 s / 2.5 s / 5 s / 30 s / 15 s / 30 s，电池上是它们的四倍。
    ///    这些都是分钟级的慢变量，**别再为此把它们改成按时间计数**。
    /// </summary>
    private const int SampleIntervalAcMs = 500;

    /// <summary>电池上的采样间隔。见 <see cref="SampleIntervalAcMs"/>。</summary>
    private const int SampleIntervalBattMs = 2000;

    /// <summary>
    /// 整机负载判定（每拍喂一次 CPU/GPU 占用）。
    /// 持续高负载时只暂缓会阻塞/制造缺页的周期维护，**不降采样节拍** ——
    /// 满载时界面读数、历史曲线仍按正常 500 ms 刷新。
    /// </summary>
    private readonly HighLoadPolicy _loadCadence = new();

    /// <summary>
    /// 当前是否靠电池供电（`battery.plugged` 取反）。由采样线程每拍刷新，
    /// 只用来决定下一拍睡多久 —— **不是一个"状态"，别拿它代替快照里的 battery 段**。
    /// </summary>
    private volatile bool _onBattery;

    /// <summary>上一次记录过的供电形态，只在翻转时打一行日志。</summary>
    private bool _onBatteryLogged;

    private Device _device;
    private bool? _ecOverride;
    private int _tick;

    /// <summary>本实例起来的那一刻（「关于」页显示"启动时间 / 已运行"）。</summary>
    private readonly DateTime _startedAt = DateTime.Now;

    /// <summary>
    /// 同一起点的**单调时钟**（毫秒）。「已运行」用它算 —— 墙钟会被对时/NTP 往回调，
    /// 算出来会是负数（被钳成 0）或者凭空跳几小时；`started` 那行仍用墙钟，那是给人看的时间点。
    /// </summary>
    private readonly long _startedTick = Environment.TickCount64;
    private int? _gfxMode;
    private double? _pch;
    private JsonArray? _vendor;

    /// <summary>
    /// EC 通道现在归不归我们：null = 归我们；非 null = 原厂控制中心在跑，**一条命令都不发**
    /// （值就是给用户看的理由，见 <see cref="EcContention"/>）。
    ///
    /// 由采样循环每 10 拍重算一次（`_vendor` 同一次扫描），并交给 `GmWmi.Gate` 当闸门。
    /// `volatile`：写线程（采样 / 退出原厂软件）改，采样线程和 HTTP 线程读。
    /// </summary>
    private volatile string? _ecBlock;

    /// <summary>
    /// 原厂 <c>FanControlStatus</c> 的辅助仲裁：运行中看到它从非 1 变成 1 时，
    /// 即使原厂进程名没在名单里也暂停 EC 通信；已知原厂进程在跑时只看进程名单。
    /// </summary>
    private readonly OemFanOwnershipTracker _oemFanClaim = new();

    /// <summary>系统正在关机 / 重启 / 注销（见 <see cref="PrepareShutdown"/>）。</summary>
    private volatile bool _shuttingDown;

    /// <summary>关机期间给 EC 闸门用的理由文案（同时会进日志，说明那几发为什么没发）。</summary>
    private const string ShutdownReason = "系统正在关机，已停止 EC 通信";

    /// <summary>
    /// EC 通道现在是不是让给了原厂（见 <see cref="EcContention"/>）。
    /// 给"必须独占 EC 才做得了"的流程用 —— 目前只有一键采集：它要先独占 EC 标定偏移，
    /// 再请用户打开原厂抓写命令（见 MachineAdopt 的 3.9 段）。
    /// </summary>
    public bool EcContended => _ecBlock is not null;

    /// <summary>
    /// EC 在不在（`ec_available`）。null = 还没判过。由采样帧维护：
    /// 读成功置 true、读失败才回头探测 —— 别每帧调 `Available()`，那是一次完整 WMI 枚举。
    /// </summary>
    private bool? _ecAvailable;

    private int _curveHealTick;           // 曲线自愈计数（每 30 拍试一次，与 _tick 分开）
    private JsonObject? _ident;
    internal string? SystemVendor { get; }
    internal string? SystemProduct { get; }

    // ---- 硬件档案：后台采一次 + 长期缓存 ----
    private readonly object _hwLock = new();
    private JsonObject? _hwProfile;
    private volatile bool _hwBusy;

    // ---- 采样循环 ----
    private readonly object _sampleLock = new();     // Status 是独占地读 EC 的，不能被两个线程同时进
    /// <summary>
    /// 最近一帧快照。**请求只读它，不自己现算** —— 与早先实现同构：
    /// 后台线程每秒刷一次缓存，`status()` 直接把那一帧给出去。
    /// 采样循环独立于请求，所以关掉页面再打开，历史曲线是接着的而不是从空开始。
    /// 用 volatile 是因为读者不拿锁：引用赋值是原子的，发布后不再改内容。
    ///
    /// ⚠️ 2026-11-02 起这一帧带"全量/精简"标记，所以包成 <see cref="SnapshotFrame"/>：
    ///    「节点」和「是不是全量」必须是**同一次原子发布**，否则读者可能拿到
    ///    "精简的内容 + 全量的标记"，把缺段的快照当成完整的发出去。
    /// </summary>
    private volatile SnapshotFrame? _frame;

    /// <summary>当前帧的 JSON 节点（只读）。</summary>
    private JsonObject? _cache => _frame?.Node;

    /// <summary>一帧快照 + 它是按哪一档拼的。见 <see cref="AppState.Status"/> 的说明。</summary>
    private sealed record SnapshotFrame(JsonObject Node, bool Full, long StartedAt, bool Failed = false);

    internal (long AgeMs, bool Failed)? SnapshotFreshness
        => _frame is { } frame ? (Environment.TickCount64 - frame.StartedAt, frame.Failed)
            : _running ? (Environment.TickCount64 - _startedTick, false) : null;

    private readonly SamplingTimings _fullTimings = new();
    private readonly SamplingTimings _leanTimings = new();

    /// <summary>
    /// 采样线程**一拍分配了多少托管内存**（字节）。2026-12-07 加，只为回答一个问题：
    /// 「gen0 预算该给多大」和「下一次优化该改哪一段」都要看这个数，而不是看活堆。
    ///
    /// 为什么值得单独量：托盘态实测累计 307 MB / 5958 拍 ≈ 52 KB/拍，而活堆只有 3.9 MB
    /// —— 也就是说这一拍分配出来的东西**几乎全是下一拍就死的垃圾**，分配速率本身
    /// 会把 gen0 预算顶上去（见 csproj 里「GC 提交」那段实测）。
    /// 判据是「改完之后这个数有没有降」，不是「活堆有没有降」。
    /// </summary>
    private long _allocLastTick;
    private long _allocSum;
    private long _allocTicks;

    /// <summary>最近一拍 / 平均每拍的采样线程分配量（字节）。诊断口 `/api/debug/mem` 用。</summary>
    public (long Last, long Avg) SnapshotAllocBytes
    {
        get
        {
            var ticks = Interlocked.Read(ref _allocTicks);
            return (Interlocked.Read(ref _allocLastTick),
                    ticks > 0 ? Interlocked.Read(ref _allocSum) / ticks : 0);
        }
    }


    private Thread? _sampler;
    private volatile bool _running;

    /// <summary>采样线程看门狗（见 <see cref="SamplerWatchdog"/>；可被 <see cref="EnsureBackgroundLoops"/> 重起）。</summary>
    private Thread? _samplerWatch;

    /// <summary>起 / 重起后台循环的串行锁（托盘线程与那道兜底核对会同时进来，见 <see cref="EnsureBackgroundLoops"/>）。</summary>
    private readonly object _loopsLock = new();

    /// <summary>
    /// 已经走过 <see cref="Dispose"/>（正常退出 / 自救重启收尾）。
    ///
    /// 为什么要这一位：<see cref="Dispose"/> 把 EC 句柄、传感器句柄都关掉了，而
    /// <see cref="ResumeFromSleep"/> 那条恢复路径是**从计时器线程**进来的 —— 用户在一次
    /// 「关机询问被取消」之后立刻点托盘退出，兜底计时器随后到期，会把 `_running` 拉回 true
    /// 并重新起采样线程：那几条线程手里只有已关闭的句柄，退出也会被拖住。
    /// </summary>
    private volatile bool _disposed;

    /// <summary>
    /// 「有需求了，别睡到下个整拍」的唤醒信号（<see cref="Loop"/> 的睡眠用它等）。
    ///
    /// 为什么需要：一拍要花 ~0.9 秒（两发 EC 往返各等 0.45s 节流），而拍与拍之间
    /// 还要睡到下一个 1 秒整点（电池上 2 秒）。用户点开窗口时采样线程多半正在睡，
    /// 于是首帧白白多等 0~1（电池 0~2）秒，界面上就是干看着「读取中…」。
    /// 现在 <see cref="DemandFullSnapshot"/> 在"缓存不是全量帧"时 Set 一下，
    /// 采样线程立刻结束睡眠进入下一拍 —— 只省等待，**不改采样频率**：全量帧一到手
    /// 就不再 Set，之后仍按原节奏走。
    /// </summary>
    private readonly AutoResetEvent _wake = new(false);

    public AppState(string modelPath, int port = 8765)   // 8765 = 主端口（P8 起）
    {
        Port = port;
        _model = new ModelStore(modelPath);
        // 界面语言必须在任何托盘 / OSD / 窗口文案构造之前定下来（auto 按系统 UI 语言）。
        Loc.Configure(Str(_model.Get("ui", "language")));
        // 功耗墙功能已删（2026-11-12）⇒ 老配置里那一段一并清掉，别让 /api/model 继续吐死数据
        PurgePowerWallPresets();
        // 锁定 Win 键改成"不跨重启"（2026-11-21）⇒ 之前落盘的 presets.keyboard 没人读了，
        // 留着只会让人以为它还在生效
        PurgeWinLockPreset();
        // 开机恢复档位改成固定行为（2026-12-07）⇒ 上一版那个开关键一并清掉，
        // 否则 /api/model 会一直吐一个没人读的键
        PurgePerfRestoreKey();
        // 历史采样落在 model.json 同级的 history\（与 logs\ 同一套规则；安装版在 ProgramData）
        HistoryStore.Init(modelPath);

        // 本机采集出来的机型档案：与 model.json 同级的 devices\（安装版 = %ProgramData%\Q-Control\devices）。
        // ⚠️ 必须在下面 Resolve 之前设置 —— Device 一旦造好就跟着 EcHal / 风扇引擎一路下去，
        //    之后再改档案目录只会改到"下一份档案"，不会改到这台机器正在用的那份。
        DeviceResolver.UseUserProfiles(
            Path.GetDirectoryName(modelPath) is { Length: > 0 } dataDir
                ? Path.Combine(dataDir, "devices")
                : null);

        var ident = MachineIdent.Collect();
        SystemVendor = Str(ident["system_vendor"]);
        SystemProduct = Str(ident["system_product"]);
        _device = DeviceResolver.Resolve(ident, _model.EcEnabled);
        _ecOverride = _model.EcEnabled;

        // 三风扇路数的跨重启备忘：判出来过一次，下次启动就别再从头探
        // （冷机重启后 SYS 风扇不转，靠现探要等到有负载才认，2026-11-29 用户报障）。
        // 目录规则与 logs\ / history\ 一致：model.json 同级，安装版即 %ProgramData%\Q-Control。
        var cfgDir = Path.GetDirectoryName(modelPath);
        _cfgDir = cfgDir;
        _fanMemo = cfgDir is { Length: > 0 }
            ? new FanCountMemo(Path.Combine(cfgDir, "state", "fan-count.json"))
            : null;
        _fanMemoKey = FanCountMemo.KeyFor(
            Str(ident["system_vendor"]),
            Str(ident["system_product"]),
            Str(ident["board_product"]));
        // 转速环满量程的备忘：EC 没有"最大转速"字段，只能记日常采样里见过的峰值
        // （没明显超过 5000 就按 5000 画；改装过更大风扇的机器会自动跟上去）。
        _rpmScale = cfgDir is { Length: > 0 }
            ? new FanRpmScaleMemo(Path.Combine(cfgDir, "state", "fan-rpm-peak.json"))
            : null;
        _fanLeasePath = cfgDir is { Length: > 0 }
            ? Path.Combine(cfgDir, "state", "fan-lease.json")
            : null;
        // 显卡模式的"固件接受过哪几档"：与风扇那份同一个键、同一个目录，重启不丢
        _gfxMemo = cfgDir is { Length: > 0 }
            ? new GfxModeMemo(Path.Combine(cfgDir, "state", "gfx-modes.json"))
            : null;

        // 显卡切换的一次性记账：写 GFXT 时记下请求的档，**下次开机**读 SAPD 验证
        // （写完立刻回读读到的必然是旧档，只有重启后的 SAPD 才是合法证据）
        _gfxSwitch = cfgDir is { Length: > 0 }
            ? new GfxSwitchJournal(Path.Combine(cfgDir, "state", "gfx-switch.json"))
            : null;

        // 循环重启断路器（2027-01-02）：账本与 gfx-switch 同目录，服务路径的
        // BeginBootGuard 决定本次开机是直接启动、静默窗口还是安全模式
        InitBootGuard(cfgDir);

        // 原厂控制中心（含后台 daemon）在跑 ⇒ 从**第一发**命令起就不许发。
        // 必须在造 EcHal 之前判：开机自动接管风扇 / 读第一帧状态都会立刻发命令，
        // 等采样循环第一拍再判，那几发已经踩进去了。
        RefreshEcContention();

        // 「这台机器没验证过 ⇒ 一个字节都不发」的闸门（2026-12-08）。
        //
        // 现场：隐星 G15 只是把程序打开，几秒内 EC 就卡死，之后连关机都要长按 ——
        // 它落在通用档案上（型号没认出来），我们照着借来的 NL5 命令表每拍读
        // 0x0200 / 0x0201 / 0x0202，那台固件不一定认这几条。
        //
        // 所以判据跟 0x0207 同源：`Device.MachineTrusted`（档案 verified ∧ 型号名命中
        // calibrated_for）。不满足就**连读都不发**，界面走 CPU/GPU 原生读数，
        // 温度/转速从缺（宁可不显示，也不拿别人的 EC 去赌）。
        // 唯一放行的是用户主动发起的「一键采集 / 观察」—— 那本来就是明确要碰这台 EC。
        // （闸门挂在下面构造的主 GmWmi 上；这里先判事实，避免对未适配机器发任何探测。）
        if (!_device.MachineTrusted)
            Console.WriteLine(Loc.T("[ec] 未适配机型：EC 读写已停用（") + _device.Name + "）"
                              + Loc.T("—— 温度与占用走 CPU/GPU 原生读数；采集完成后启用"));

        // SKU 认家族 / 升级：名字没认出来的机器按 EC 自报 SKU 认；已经被家族档案认出的机器，
        // 如果 SKU 说它是三风扇、而更专用的档案写了 `sku_claim_fans`，也在这里升级过去
        // （雷神猎刃16 就是这种情况：SMBIOS 可能是营销名，但 SYS 风扇不会骗人）。
        // ⚠️ 必须在造 EcHal **之前**换：档案一进 EcHal 就跟着风扇引擎一路下去，
        //    之后再换只能重建整个实例。认到了会在 matched_by 里追加 `ec_sku`。
        // ⚠️ 位置必须在争用判定**之后**（2026-12-08）：这段会自己开一条 WMI 读 0x0201，
        //    以前跑在 `RefreshEcContention()` 之前，原厂 daemon 在跑也照样先发四发。
        // ⚠️ 只对**本机可信**的档案跑：通用档案（未适配机型）按 SKU 升级就是"拿别人的
        //    命令表去赌"，而且这一步是整个启动路径上第一条碰 EC 的命令。
        // ⚠️ 通道被**另一个我们自己的进程**占着时，TryResolveBySku 自己会在第一次探测前
        //    发现拿不到 EC 互斥并立即返回，不会白等四发 × 400 ms（见该方法内部）。
        if (_device.MachineTrusted && _ecBlock is null
            && FamilyFallback.TryResolveBySku(_device, _model, _fanMemo, _fanMemoKey) is { } family)
        {
            _device = family;
            Console.WriteLine(Loc.T($"[device] EC SKU 认领到专用档案：{family.Id}")
                              + Loc.T($"（依据 {string.Join(" / ", family.MatchedBy)}）"));
        }

        // 显卡世代定风扇路数（档案 `ec.fans_by_gpu`，2026-12-12）：同一型号、同一个 SKU 也可能
        // 装不同代显卡，风扇数跟着显卡走 —— 隐星 G16 的 50 系三风扇、40 系两风扇，SMBIOS 型号名
        // 与 `0x0201` 的 SKU 完全一样，只有显卡分得开。
        // ⚠️ 必须在造 EcHal **之前**定下来：路数一路带进风扇引擎与 `0x0207` 的闸门。
        // ⚠️ 取不到显卡名就保持档案默认（档案默认写成两风扇）：宁可少画一路 SYS，
        //    也不对一台两风扇的固件去问 `0x0207`。
        if (_device.Ec.FansByGpu.Count > 0 && GpuNameForFans() is { Length: > 0 } gpuName
            && _device.Ec.ApplyGpu(gpuName) is { } gpuFans)
        {
            Console.WriteLine(Loc.T($"[device] 按显卡定为 {gpuFans} 路风扇（{gpuName}）"));
        }

        // ⚠️ 主传输层必须在 SKU 升级**之后**才构造（2026-12-08 回归修复）：
        //   ① GmWmi.Spec 来自构造时的 EcSpec。提前构造会让升级后的 Device 进了 EcHal，
        //      而 EcHal.Spec / Fans / SYS 布局仍停在家族档案 —— 三路机器按两路跑。
        //   ② FamilyFallback 自己会临时开 GmWmi 探 0x0201（用完即 Dispose 释放 EC 互斥）。
        //      主实例若先构造并一直握着互斥，那四次探测全部本地抛错，SKU 认领彻底失效。
        var io = new GmWmi(_device.Ec);

        // 另一个我们自己的进程已经在用 EC 通道 ⇒ 这一份只当"看板"：一个字节都不发。
        // 见 EcOwner：两个进程轮流写同一个单槽缓冲区，会把对方的命令顶掉。
        if (!io.OwnsEcChannel)
            Console.WriteLine("[ec] " + GmWmi.OwnerBusyMessage
                              + Loc.T($"（互斥体 {io.EcOwnerName}）"));

        // 两道闸门（2026-12-10 拆开）：
        //   GateHard = 「原厂在跑 / 关机中」—— 通道真的被别人占着，连交还风扇也绕不过；
        //   Gate     = 再加上「这台机型没验证过」—— 只挡普通收发，ReleaseToEc 用 escape 穿过去。
        // 现场（隐星 G15）：采集里扫速把风扇写到 100%，采集一结束 AdoptStep 归零 ⇒ 闸门重新
        // 落下 ⇒ 之后任何交还都被挡回，风扇钉死且没有第二次机会。拆开就是为了堵这个洞。
        io.GateHard = () => _shuttingDown ? ShutdownReason : _ecBlock;
        io.Gate = () => _ecBlock ?? UntrustedEcNote();

        _ec = new EcHal(io, () => Current, _model)
        {
            BeforeFanTakeover = PrepareFanLease,
            AfterFanRelease = CompleteFanRelease,
            FanWriteGate = FanWriteBlockReason,
        };
        // 固件读 0x0200 会把 0x0206 置 1（真机实测）：正常运行轮询要在非接管时恢复自动；
        // 一键采集/观察期间保持纯读，避免额外写干扰采样与原厂帧。
        _ec.StatusSideEffectGuard = () => !Adopting && !Observing && AdoptStep == 0;
        _fanHw = new EcFanHardware(_ec);
        _fan = new FanCurveEngine(_fanHw, _model);
        _sensors = new StatusSnapshot();

        // OSD 是"锦上添花"：窗口建不起来也照跑后端（Available=false 会如实反映到 /api/osd）
        // 读一次存局部：构造器里同一个值没必要查两遍模型。
        var osdMode = ReadOsdMode();
        _osd = new OsdWindow
        {
            // 模式决定"谁弹"（见 OsdWindow.Mode）：全原厂 / 原厂+背光 / 全我们 / 两边都弹 / 关闭。
            // 由 ApplyOsdMode 在 Start 里统一应用（含原厂 OSD 服务的启停与媒体键钩子）。
            Mode = osdMode,
            Enabled = osdMode is not (OsdWindow.ModeVendor or OsdWindow.ModeOff),
            // 配色跟界面主题走：交一个**现读**的委托，每次弹出时读一次 presets.ui.theme，
            // auto 的"跟随系统"由 OsdPalette/ThemeIntent 现算（与托盘菜单同一套路子）。
            ThemeToken = () => Str(_model.Get("ui", "theme")),
            Rounded = () => _model.Get("ui", "rounded") is JsonValue v && v.TryGetValue<bool>(out var on) && on,
        };
        // 原厂**界面**进程在跑时，FN+3 由它把 PERM 同步成 APMD —— 我们不能抢着写。
        // ⚠️ 只看 ControlCenter.exe，不看 daemon：daemon 不做同步（实测：它在跑时
        //    APMD 照样不动），按 daemon 判断会让 FN+3 永远让位给一个不干活的进程。
        _hotkey = new HotkeyService(_ec, _fan, _model, _osd,
            () => VendorRunning().Any(n => string.Equals(
                n?.GetValue<string>(), "ControlCenter.exe", StringComparison.OrdinalIgnoreCase)),
            // 采集/观察期间 FN 热键只提示不动作：那两下都会写 EC，会把正在采的帧带偏。
            () => AdoptStep > 0 || Observing);

        _keyWatch = new Osd.KeyWatch(_osd);
        _mediaKeys = new Osd.MediaKeyWatch(_osd);

        // 自动记录：开机按 presets.log 恢复（默认关）。真源在 model.json，
        // 与"曲线开机无条件接管"不同 —— 这个会自己往磁盘写文件，默认不许默默开着。
        Logging.LogCapture.SetAuto(
            Truthy(_model.Get(JsonValue.Create(false), "log", "auto")),
            (int)(Num(_model.Get(JsonValue.Create(90), "log", "auto_temp")) ?? 90));

        // 硬件防护策略（presets.guard：阈值 / 禁写名单追加项 / 写入护栏参数；总开关常开）。
        // 只读配置、不碰硬件；判定要到采样循环第一拍才开始（见 TickGuard）。
        ApplyGuardPolicy(verbose: true);

        // CPU 调校的唯一串行入口。真硬件适配器在这里接上，准备阶段由服务启动路径显式调用。
        _cpuTuning = new CpuTuningSequence(new CpuTuningHost(this));
    }

    public ModelStore Model => _model;

    /// <summary>本实例的监听端口。自启命令要把它写进去 —— 用 `--port 9000` 跑过一次，
    /// 开机自启也该回到同一个端口，否则界面会连到别人的页面上。</summary>
    public int Port { get; }

    /// <summary>当前机型（总闸变了会自动重解析）。</summary>
    public Device Current
    {
        get
        {
            // ⚠️ 读 `_model.EcEnabled` 必须放在 `lock (_lock)` **外面**（2026-12-09 晚 ABBA 死锁）：
            //    它取的是配置锁，而别的路径会在持配置锁时调 `Current`（历史上的 MirrorOemLed）。
            //    写成"持 AppState 锁 → 等配置锁"就给了对方一条反向边，两边各持一把互等，
            //    界面线程与 HTTP 线程一起冻死（转储证据：两把锁各 5 个等待者）。
            //    这里先读配置（拿得到就立刻放），再进 AppState 锁——**永远不持 A 等 B**。
            var enabled = _model.EcEnabled;
            lock (_lock)
            {
                if (enabled != _ecOverride)
                {
                    _ecOverride = enabled;
                    _device = _device.WithEcOverride(_ecOverride);
                }
                return _device;
            }
        }
    }

    public EcHal Ec => _ec;

    /// <summary>
    /// 显卡模式的跨重启备忘（哪些档位被固件接受过）。null = 配置目录拿不到。
    /// 界面用它决定「这一档还要不要勾选确认」，后端用它决定「这一档还放不放行」。
    /// </summary>
    public GfxModeMemo? GfxMemo => _gfxMemo;

    /// <summary>备忘用的机器身份键（与风扇那份共用一个键）。</summary>
    public string? MachineKey => _fanMemoKey;

    /// <summary>风扇曲线引擎（`/api/fancurve` 与 `/api/fan/mode` 的唯一入口）。</summary>
    public FanCurveEngine Fan => _fan;

    // ================================================================ 采样循环

    /// <summary>
    /// 系统要关机 / 重启 / 注销了：**立刻停止发 EC 命令**，别再让 Windows 等我们。
    ///
    /// <para>
    /// 现场（2026-12-07）：「关机时间长」「关机时 Fn 亮度还能调」「要长按电源 30 秒」。
    /// 前两条是同一个东西 —— 关机时 Windows 在等进程退出，而采样线程很可能正有一发
    /// EC 往返在途：客户端这边最长等 15 秒的 WMI 超时，EC 若已被拖住则更久。
    /// 第三条说明 EC 本身还活着（它自己处理 Fn 亮度，不走 ACPI 邮箱），卡住的是
    /// ACPI 的 EC 事务链 —— 那正是"一直有命令在途"能拖出来的形态。
    /// </para>
    /// <para>
    /// 所以这里只做两件事，且都必须**立刻返回**：
    /// ① `_shuttingDown` 立起来 ⇒ `GmWmi.Gate` 挡住之后所有命令（含风扇曲线、热键、HTTP）；
    /// ② `_running = false` + 打断采样线程的等待 ⇒ 它下一拍就退出，不再开新的一轮。
    /// 已经在途的那一发**不强行中断**（进程内也没法中断），让它自己走完 ——
    /// 强行打断反而是"半条命令"。
    /// </para>
    /// <para>
    /// ⚠️ 不 Join：这条路径是消息处理里调的，Windows 在等我们回话。
    /// ⚠️ 与正常「退出」不同：正常退出仍要交回风扇（见 Dispose），那是在闸门之外单独判的。
    /// </para>
    /// </summary>
    /// <param name="why">
    /// 非 null = 这不是系统关机，而是**自救重启**（见 <see cref="SelfHealRestart"/>）：
    /// 同样要停手 EC，但日志不能写成"系统关机"——那是假话，事后会误导排查。
    /// </param>
    public void PrepareShutdown(string? why = null)
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        _running = false;
        try { _sampler?.Interrupt(); } catch { /* 关机路径不抛 */ }
        try { _wake.Set(); } catch { /* 同上 */ }
        Console.WriteLine(why is null
            ? Loc.T("[quit] 系统关机 / 注销：已停止 EC 通信，采样线程收尾中")
            : Loc.T($"[quit] 自救重启（{why}）：已停止 EC 通信，采样线程收尾中"));

        // 系统关机 / 注销 ⇒ 这台机器上不该再拉起常驻实例，看护任务看到这一位就不再动它。
        // ⚠️ 自救重启（why 非 null）**不能**写 false：那时我们正要它被拉起来。
        if (why is null)
        {
            HealBook.WriteWanted(false);
            // 系统关机 / 注销是正常结束：进程随后由系统收走，走不到主线程那条正常退出路径。
            // 先把运行标记摘掉，否则下次开机被当成「上次未正常退出」；关机被取消 / 唤醒时
            // ResumeFromSleep 会把它补回来。
            Logging.ProcessRunMarker.Clear(Path.GetDirectoryName(_model.Path), Port);
        }

        // 第二道保险：这次"结束会话"如果**没有真的结束**（休眠被取消、或者恢复时没收到
        // 电源广播），进程还活着、闸门却落着 —— 那就是"界面能开、功能全失效"。
        // 判据（含"为什么窗口不能短"）见 ResumeGatePolicy —— 它是纯逻辑，有单测钉着。
        if (why is null)
        {
            // 每次结束请求都要**重置**这枚一次性计时器：它触发一次就失效，
            // 用 `??=` 只建一次的话，第二次「关机询问被取消」就没有兜底了。
            Volatile.Write(ref _shutdownAt, Environment.TickCount64);
            _resumeProbe ??= new System.Threading.Timer(_ => ResumeProbeFired(), null,
                                                       ResumeGatePolicy.WaitMs, Timeout.Infinite);
            try { _resumeProbe.Change(ResumeGatePolicy.WaitMs, Timeout.Infinite); }
            catch { /* 已释放（退出路径）：那就不需要兜底了 */ }
        }
    }

    /// <summary>闸门落下的时刻（`TickCount64`；0 = 本进程还没落过）。见 <see cref="ResumeProbeFired"/>。</summary>
    private long _shutdownAt;

    /// <summary>
    /// 「会话结束请求之后进程还活着」的那次核对（见 <see cref="PrepareShutdown"/>）。
    ///
    /// 真的关机 / 注销时这个进程会被系统结束，等满了还活着才说明这次结束没成。
    /// 判据本身在 <see cref="ResumeGatePolicy"/>：阈值与三个条件都在那里，单测钉住 ——
    /// 这条逻辑原来埋在 AppState 里（要 EC / 硬件才能构造），改错了没有任何测试会红。
    /// </summary>
    private void ResumeProbeFired()
    {
        var since = Volatile.Read(ref _shutdownAt);
        if (since <= 0) return;
        if (!ResumeGatePolicy.ShouldResume(_shuttingDown, _disposed, Environment.TickCount64 - since)) return;
        try { ResumeFromSleep($"结束会话的请求已经过去 {ResumeGatePolicy.WaitMs / 60_000} 分钟而进程仍在运行（休眠被取消 / 已醒来）"); }
        catch { /* 恢复路径不抛 */ }
    }

    /// <summary>那道兜底核对的计时器（见 <see cref="ResumeProbeFired"/>；每次结束请求都重置）。</summary>
    private System.Threading.Timer? _resumeProbe;

    /// <summary>
    /// 起后台采样线程。**必须在开始服务前调**，否则第一帧要等 1 秒。
    ///
    /// 为什么要有这个循环，而不是"请求来了现算"（P6-a 的做法）：
    ///   ① `/api/history` 需要连续的点。请求驱动的采集等于"只有你盯着屏幕时才记"，
    ///     关掉页面再打开曲线就是从空开始 —— 早先实现不是这样。
    ///   ② 风扇曲线 / OSD 差分 / 重启倒计时都要有一个"每秒走一次"的时钟，
    ///     这个循环就是它，后续直接挂上去即可。
    /// </summary>
    public void Start()
    {
        if (_sampler is not null) return;

        // 背光分区表自愈：要机型的 `caps.kb_zones` 才知道该有几个分区，
        // 所以放在 Start（构造函数里 Device 还没解析完）。
        PurgeExtraKbZones();

        EnsureBackgroundLoops(first: true);
        StartVendorDaemonWatch();
        StartFanSafety();

        // FN 热键监听：两个 WMI 事件类，纯只读，不影响原厂软件
        _hotkey.Start();

        // 系统开关类提示（CapsLock/NumLock/ScrollLock/触控板/麦克风）：250 ms 轮询系统状态，
        // 只在"真的翻转"时弹一条。第一轮只建基线，开机不会连弹三条。
        _keyWatch.Start();

        // 屏幕开关（熄屏 / 亮屏）电源通知：背光跟随靠它区分「EC 熄屏时把亮度清零」与
        // 「用户按 FN 关灯」（见 AppState.BacklightFollow 的 ObserveBacklightContext）。
        QControl.Hal.Sys.DisplayState.EnsureSubscribed();

        // 插电探测：电池档采样 2 秒一拍，只靠采样拍发现回插会让恢复慢好几秒。
        // 电池上 250 ms 看一次 ACLineStatus，看到回插就叫醒采样线程（不写任何硬件）。
        StartPowerProbe();

        // 提示条归属 + 「启动时自动退出原厂软件」**必须在同一条线程里按顺序做**（2026-11-25 修）：
        // 退出原厂会把 `hkosdservice` 一起停掉，如果两条线程各干一半（一条拉、一条停），
        // 最终状态取决于谁最后跑 —— 用户实测到的就是"开了自动退出原厂，提示条跟着哑掉"。
        // 所以这里只起一条线程：先按开关退出原厂，再按 osd_mode 把 OSD 服务评估一次。
        var killVendorOnStart = Truthy(_model.Get(JsonValue.Create(false), "vendor", "kill_on_start"));
        new Thread(() =>
        {
            if (killVendorOnStart) StopVendorOnStart();     // 内部：Stop → ApplyOsdMode
            else ApplyOsdMode();
        })
        {
            IsBackground = true,
            Name = "osd-mode",
        }.Start();

        // 锁定 Win 键：EC 方案下锁**不随退出消失**，所以启动时要按注册表把状态对上
        // （2026-11-22 用户改成走 EC）。读不到记录就什么都不做 —— 默认永远是不锁。
        // 位置在采样线程起来之后：这条要写 EC（走写组），不能在 EC 还没就绪时抢跑。
        RestoreWinKeyLock();

        // 「启动时自动退出原厂软件」（设置页那颗开关，配置键 `vendor.kill_on_start`）：
        // 开关名说的就是"启动时"，真动作必须在这里 —— 只写配置没人读，等于一句空话。
        // 后台跑：VendorControl 停完服务要等 1 秒给 SCM 收宿主进程，不能挡启动。
        // 「启动时自动退出原厂软件」的线程已并入上面那条 `osd-mode`：
        // 退出会把 OSD 服务一起停掉，必须先停、再按模式把它按需拉回来，
        // 分成两条线程会互相踩（谁最后跑，提示条就听谁的）。

        // 自动风扇曲线：**只在用户打开「自定义风扇」后接管**（2026-11-18 用户定，默认交回 EC 固件）。
        //
        // ⚠️ 不接管反而危险：EC 一旦拿到过手动转速就**永不自己接管**（实测 84 °C 下
        //    30% 锁死数小时），所以上次退出时我们写下的转速会被一直保持着 ——
        //    界面写着「自动」，风扇却停在退出那一刻的值上。
        // ⚠️ 位置：排在采样/热键之后、托盘之前的后台线程里，失败只记日志不抛 ——
        //    非管理员（调试）时这里必然失败，那是权限的物理边界，不是缺陷。
        new Thread(TakeOverFans) { IsBackground = true, Name = "fancurve-takeover" }.Start();
    }

    /// <summary>
    /// 一次性清理（2026-11-17）：分区表里超出 `caps.kb_zones` 的条目 + 同名重复条目。
    ///
    /// 由来：探针往本机不存在的地址（8 / 7）试过红 / 绿，当时 <see cref="BacklightZones.Apply"/>
    /// 会把这些陌生地址**追加**进表，于是 `5/4/3` 涨成 5 条 —— 背光页冒出 A~E 五个 tab、
    /// 键盘示意图按五等分画（用户："怎么变成五区了"）。追加现在受机型声明约束
    /// （见 `PostHandlers.EcBacklight`），这里把已经写脏的表收干净。
    ///
    /// 幂等：一条都不多就**一个字节都不写**（别每次启动都刷 model.json）。
    /// </summary>
    private void PurgeExtraKbZones()
    {
        if (_model.Get("backlight", "zones") is not JsonArray zones || zones.Count == 0) return;

        // 已知没有键盘分区的机型（ZERO NLZE）：整张表都不属于它。
        // 这台机器以前会被 NL5 家族档案认走，`presets.backlight.zones` 里留下了 5/4/3 ——
        // 不清掉的话背光页照样按三条画 A/B/C，而那把键盘只有一条白光。
        if (Current.BacklightBrightnessOnly)
        {
            _model.Set(["backlight", "zones"], new JsonArray());
            _model.Save();
            Console.WriteLine(Loc.T($"[backlight] 本机键盘没有分区（只有亮度），已清掉配置里多余的")
                              + Loc.T($" {zones.Count} 条分区"));
            return;
        }

        var max = BacklightZones.Sanitize(Current.KbZones);
        var (kept, removed) = BacklightZones.Limit(zones, max);
        if (removed <= 0) return;

        _model.Set(["backlight", "zones"], kept);
        _model.Save();
        Console.WriteLine(Loc.T($"[backlight] 分区表清掉 {removed} 条多余条目")
                          + Loc.T($"（机型声明 {max} 区，原表 {zones.Count} 条）"));
    }

    /// <summary>
    /// 一次性清理（2026-11-12）：把三档 `presets.perf.modes[*].power` 整段删掉。
    ///
    /// **功耗墙功能已经整体移除**（用户："CPU 的功耗墙也删了"）。界面不显示、接口不输出、
    /// 学习逻辑也删了，但老配置里还留着这段死数据 —— 不清掉的话 `/api/model` 仍会吐出来，
    /// 而且打包时的契约自测（JSON→DTO→JSON 逐字段比对）会因为 DTO 里没有 `power`
    /// 而报"多出 N 个字段"，自测直接不通过。
    ///
    /// 幂等：一个 `power` 都没有就**一个字节都不写**（别每次启动都刷 model.json）。
    /// </summary>
    private void PurgePowerWallPresets()
    {
        if (_model.Get("perf", "modes") is not JsonObject modes) return;

        var dirty = false;
        foreach (var (_, v) in modes)
            if (v is JsonObject cfg && cfg.Remove("power")) dirty = true;
        if (!dirty) return;

        _model.Save();
        Console.WriteLine(Loc.T("[perf] 已清掉三档预设里的功耗墙段（该功能已移除）"));
    }

    /// <summary>
    /// 一次性清理（2026-11-21）：删掉老版本留下的 `presets.keyboard`。
    ///
    /// Win 键锁改成"不跨重启、开机默认关闭"之后，这个配置键再没人读 ——
    /// 留在 model.json 里只会让下一个看配置的人以为它还在起作用。
    /// </summary>
    private void PurgeWinLockPreset()
    {
        if (_model.Presets is not JsonObject presets || !presets.Remove("keyboard")) return;

        _model.Save();
        Console.WriteLine(Loc.T("[winkey] 已清掉 presets.keyboard（锁定状态不再跨重启保留）"));
    }

    /// <summary>
    /// 开机按 `presets.vendor.kill_on_start` 收一次原厂软件（顺序与边界全在 <see cref="VendorControl"/>）。
    ///
    /// 只碰**这一刻在跑**的进程：不动计划任务 —— 自启的抑制是 `vendor.block_autostart` 的事。
    /// ⚠️ 非管理员直接跳过：原厂进程是提权的，杀它必然 AccessDenied，试了只是刷一行红字。
    /// </summary>
    private void StopVendorOnStart()
    {
        try
        {
            if (!Elevation.IsElevated())
            {
                Console.WriteLine(Loc.T("[vendor] 启动：开关已开，但当前不是管理员，跳过（只读实例不动别人的进程）"));
                return;
            }

            var r = VendorControl.Stop();
            var killed = Names(r["killed"]);
            var errors = Names(r["errors"]);
            _vendor = null;                     // 快照缓存：下一帧就按"已经不在了"报

            if (errors.Length > 0)
                Console.Error.WriteLine(Loc.T($"[vendor] 启动：退出原厂软件未完全成功 —— {errors}")
                                        + (killed.Length > 0 ? Loc.T($"（已退出：{killed}）") : ""));
            else if (killed.Length > 0)
                Console.WriteLine(Loc.T($"[vendor] 启动：已退出原厂软件（{killed}）"));
            else
                Console.WriteLine(Loc.T("[vendor] 启动：原厂软件本来就没在跑"));

            static string Names(JsonNode? arr)
                => arr is JsonArray a ? string.Join(" / ", a.Select(n => n?.ToString() ?? "")) : "";
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(Loc.T("[vendor] 启动：退出原厂软件异常 —— ") + ex.Message);
        }
        finally
        {
            // ⚠️ 退出原厂顺手停掉了 `hkosdservice`，而提示条可能正指着原厂画。
            //    不管上面成功与否，都按当前模式再评估一次：依赖原厂就把它拉回来，
            //    `只用我们` 则保持停。这是"两个开关不能互相打死"的那一半。
            //    只读实例（--ui-shot / 非管理员）本来就动不了服务，别去白试一遍。
            if (Elevation.IsElevated()) ApplyOsdMode();
        }
    }

    /// <summary>
    /// 开机接管风扇 —— **只在「软件曲线」总开关打开时**（2026-11-18 起默认不开，
    /// 默认交给 EC 固件；见 <see cref="FanCurveEngine.CurveEnabled"/>）。
    ///
    /// 开关打开时三件事，顺序不能换：
    ///   ① `_fan.Start()` 接管；
    ///   ② **接管成功之后**才把残留的 `mode: manual` 掰回 auto 并落盘。"开机默认自动"
    ///      必须是真的自动，而不是继续钉在昨天那个百分比上；
    ///   ③ 失败**只记日志**，30 秒后自愈线程会再试（见 <see cref="HealFanCurve"/>）。
    ///
    /// ⚠️ ①②的顺序是硬要求（2026-10-23 修）：以前是"先改配置再接管"，可这条路径对
    ///    **只读实例也照跑**（`--ui-shot` / `--selftest` / 非管理员启动），它们的 Start()
    ///    必然被拒，却已经把用户的 `mode: manual` 写成了 auto —— 于是用户设好的手动转速
    ///    被任何一次"启动看看"清掉，散热页滑块（只在 manual 下可用）随之变灰，
    ///    报障就是「手动风扇控制的滑块用不了了」。
    ///    接管不了就不该动配置：谁都没资格替用户改他没能生效的选择。
    ///
    /// ⚠️ 这条路**不看 `presets.fan.enabled`**：那个字段的"上次点过暂停就不接管"语义
    ///    已于 2026-10-18 作废（界面上也没有暂停入口了），`State()` 里它恒为 true。
    /// </summary>
    private void TakeOverFans()
    {
        try
        {
            // 上一进程被强杀/崩溃时没走成交回：先按租约把残留的 UFA 交回固件，再按用户开关决定是否接管。
            try { RecoverStaleFanLease(); } catch (Exception e) { Console.Error.WriteLine(Loc.T("[fancurve] 残留租约交回失败：") + e.Message); }
            // 2026-11-18 用户定：**默认让风扇听 EC 固件**，软件曲线是"自定义"功能，
            // 要用户在散热页自己打开（`presets.fan.curve_enabled`，默认 false）。
            //
            // 这条 if 不是"少做一件事"，而是整个"固件优先"的关键：
            // 只要没人写过 UFA，固件就按自己的曲线调速；一旦写过非零值，EC 会一直照那个值转
            // （实测 7.5 小时纹丝不动），**要交回得显式写两条命令**（0x0206=0 + UFA=0xFF，
            // 见 EcHal.ReleaseToEc）。所以"默认固件控制"最可靠的实现方式仍是开机一个字节都不写；
            // 交回只在用户关开关 / 退出程序时做，不在开机时猜。
            if (!_fan.CurveEnabled)
            {
                Console.WriteLine(Loc.T("[fancurve] 软件曲线未开启（默认）：风扇由 EC 固件按温度自动调速，")
                                  + Loc.T("本程序不写风扇；需要自定义曲线请在散热页打开「软件曲线」"));
                return;
            }

            var r = _fan.Start();
            if (r["ok"]?.GetValue<bool>() == true)
            {
                // 真接管了才归位：曲线在下一次 Step 里就会按温度写转速
                if (_fan.FanMode != "auto")
                {
                    Console.WriteLine(Loc.T("[fancurve] 启动：上次停在手动模式，已被自动曲线接管"));
                    lock (_model.SyncRoot)
                    {
                        if (_model.Presets["fan"] is JsonObject fan) fan["mode"] = "auto";
                        _model.Save();
                    }
                }
                Console.WriteLine(Loc.T("[fancurve] 已接管风扇（软件曲线按温度调速）"));
            }
            else
            {
                Console.Error.WriteLine(
                    Loc.T("[fancurve] 接管失败：") + (r["error"]?.GetValue<string>() ?? r.ToJsonString())
                    + Loc.T("\n           风扇暂时由 EC 固件控制。这类拒绝（权限 / EC 总闸）自愈不会重试，")
                    + Loc.T("\n           修好原因后重启即可接管。配置保持原样（没接管成功就不改用户的模式选择），")
                    + Loc.T("\n           手动模式下散热页的转速滑块仍可用。"));
            }
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T("[fancurve] 接管异常：") + e.Message);
        }
    }

    /// <summary>
    /// 曲线自愈：每 30 拍试一次重新接管。
    ///
    /// 为什么需要：曲线只可能因**故障**自停（连续异常 / 写入被拒），而界面上
    /// 「启用曲线」按钮早已随「暂停曲线」一起删掉 ⇒ 没人再点得回来。
    /// 自愈成功后 `Start()` 会清掉 `LastError`，界面自然从「已自停」回到「运行中」；
    /// 失败就静默等下一轮（原因留在 `LastError` 里，不会丢）。
    ///
    /// ⚠️ **只在 `mode == auto` 时重试**：`manual` 是用户当场做的选择（钉死转速），
    ///    自愈去抢就等于「用户设的手动自己变回曲线」。
    /// </summary>
    private void HealFanCurve()
    {
        // ⚠️ 观察原厂 / 一键采集期间**不许自愈**（2026-11-26 审查）：
        //    采集会自己 `Stop(release:false)` 把转速钉住，那段时间"曲线没在跑"
        //    是**故意的**；接回来就等于在观察窗口里写 UFA —— 转速/温度的采样序列
        //    被打断，"原厂在控还是我们在控"的证据当场作废。
        //    与 `TryFanStuckRescue` ②同一条闸门（那边 11-23 补过，这边当时漏了）。
        if (Observing || Adopting) return;

        if (++_curveHealTick % 30 != 0) return;
        if (_fan.Running) return;
        if (_fan.FanMode != "auto") return;
        // 软件曲线总开关关着 = 用户要的就是固件调速（默认态）。
        // 自愈在这里抢一次就等于"关掉的曲线自己又跑起来"，所以必须先看这个键。
        if (!_fan.CurveEnabled) return;
        // 总闸关着 = 用户自己的选择，别抢（关的时候曲线本来就是被我们停掉的）。
        // 重新打开后由设置页立刻接一次，这里只是兜底：万一那次没接上（设备缓存还没刷新、
        // 恰好在采样线程里等等），30 秒内一定能回来。
        if (!Current.WritesAllowed) return;
        // 档案没有风扇写命令 = 该机型不提供 UFA 写入口（ZERO NLZE 的单台采集出现过写入失败）：
        // Start 必然拒绝，不必每 30 秒再叫一次（也不改用户的 curve_enabled，界面那一块本来就不摆）。
        // 运行期固件明确拒绝过 0x0205 也一样：本会话已停写并把总开关复位，不再自愈重撞。
        if (_ec.Spec.Sub("fan") < 0 || _ec.FanWriteRejected) return;
        if (!_ec.IsAdmin()) return;            // 非管理员写了也不生效，别每 30 秒叫一次

        // ⚠️ 不再要求 `LastError is not null`（2026-11-12 修）：`Stop(release:false)`
        //    （设置页关 EC / 切手动）本来就会把 LastError 清成 null —— 旧写法于是把
        //    "第一次因为别的原因没接上" 变成永久状态：running:false、last_error:null，
        //    界面停在"启动中…"，风扇定在最后写入的转速上，只能重启程序。
        //    现在的不变量很简单：**mode == auto 且写得进去 ⇒ 曲线就该在跑**。
        try { _fan.Start(); } catch { /* 自愈失败静默等下一轮 */ }
    }

    private void PrepareFanLease(bool maximum)
    {
        lock (_leaseLock)
        {
            if (_fanLeasePath is null) throw new WriteDeniedException("风扇恢复租约路径不可用");
            if (_fanLeaseOwned && _agentReady && _fanRecoveryAgent is { HasExited: false }
                && Environment.TickCount64 - _fanLeaseWrittenAt < 10000 && File.Exists(_fanLeasePath)) return;
            bool existing = _fanLeaseOwned || File.Exists(_fanLeasePath);
            if (!existing) _agentReady = false;
            try
            {
                EnsureRecovery(maximum);
            }
            catch (Exception e)
            {
                if (!existing) CompleteFanRelease();
                throw new WriteDeniedException("风扇恢复代理未就绪，已暂停接管：" + e.Message);
            }
        }
    }

    private void SyncFanLease()
    {
        lock (_leaseLock)
        {
            if (!_fanLeaseOwned) return;
            if (_agentReady && _fanRecoveryAgent is { HasExited: false }
                && Environment.TickCount64 - _fanLeaseWrittenAt < 5000 && File.Exists(_fanLeasePath)) return;
            EnsureRecovery(_ec.OemFanMax);
        }
    }

    private void EnsureRecovery(bool maximum)
    {
        var path = _fanLeasePath!;
        // 旧代理可能已经观察到租约消失。等它退出后才允许建立下一份租约。
        if (!_agentReady && _pendingReady is null && _fanRecoveryAgent is { HasExited: false } old && !old.WaitForExit(2500))
            throw new TimeoutException("上一轮风扇恢复代理仍在退出");
        var lease = new JsonObject
        {
            ["pid"] = Environment.ProcessId,
            ["device"] = Current.Id,
            ["mode"] = maximum ? "oem-max" : (_fan.Running ? "curve" : "manual"),
            ["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["duty_cpu"] = _ec.AppliedDutyAt(0),
            ["duty_gpu"] = _ec.AppliedDutyAt(1),
        };
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path + ".tmp", lease.ToJsonString());
        File.Move(path + ".tmp", path, true);
        _fanLeaseWrittenAt = Environment.TickCount64;
        _fanLeaseOwned = true;
        if (_agentReady && _fanRecoveryAgent is { HasExited: false }) return;
        _agentReady = false;
        if (_pendingReady is null || _fanRecoveryAgent is not { HasExited: false })
        {
            _pendingReady?.Dispose();
            var exe = Environment.ProcessPath ?? throw new IOException("无法定位程序");
            var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            if (Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
                info.ArgumentList.Add(typeof(AppState).Assembly.Location);
            var name = $@"Local\QControl.FanReady.{Guid.NewGuid():N}";
            _pendingReady = new EventWaitHandle(false, EventResetMode.ManualReset, name);
            info.ArgumentList.Add("--fan-recovery-agent");
            info.ArgumentList.Add("--fan-agent-pid");
            info.ArgumentList.Add(Environment.ProcessId.ToString());
            info.ArgumentList.Add("--fan-lease");
            info.ArgumentList.Add(path);
            info.ArgumentList.Add("--fan-ready");
            info.ArgumentList.Add(name);
            info.ArgumentList.Add(Loc.IsEnglish ? "en" : "zh");
            info.ArgumentList.Add(Logging.FileLog.Enabled ? "log" : "quiet");
            _fanRecoveryAgent?.Dispose();
            _fanRecoveryAgent = null;
            _fanRecoveryAgent = Process.Start(info) ?? throw new IOException("启动失败");
        }
        if (!QControl.Core.Safety.FanRecoveryPolicy.CanTakeOver(_pendingReady, 3000,
                () => !_fanRecoveryAgent.HasExited, () => File.Exists(path)))
            throw new TimeoutException("风扇恢复代理未响应");
        _pendingReady.Dispose();
        _pendingReady = null;
        _agentReady = true;
    }

    private void CompleteFanRelease()
    {
        lock (_leaseLock)
        {
            if (_fanLeasePath is null || !_fanLeaseOwned) return;
            try { File.Delete(_fanLeasePath); }
            catch (Exception e)
            {
                Console.Error.WriteLine("[fan-agent] " + e.Message);
                return;
            }
            _fanLeaseOwned = false;
            _pendingReady?.Dispose();
            _pendingReady = null;
            _agentReady = false;
        }
    }

    /// <summary>启动时发现上一次未交回的租约：先执行固定交回序列，成功才删除租约。</summary>
    private void RecoverStaleFanLease()
    {
        if (_fanLeasePath is null || !File.Exists(_fanLeasePath)) return;
        lock (_leaseLock) _fanLeaseOwned = true;
        var body = "";
        try { body = File.ReadAllText(_fanLeasePath); } catch { }
        Console.WriteLine(Loc.T("[fancurve] 发现上次未交回的风扇占用租约，先交回 EC 固件：") + body);
        try
        {
            var r = _ec.ReleaseToEc();
            if (r.TryGetPropertyValue("release_verified", out var v)
                && v is System.Text.Json.Nodes.JsonValue jv
                && jv.TryGetValue<bool>(out var verified) && !verified)
            {
                Console.Error.WriteLine(Loc.T("[fancurve] 残留占用交回后回读未确认，保留租约下次再试"));
                return;
            }
            Console.WriteLine(Loc.T("[fancurve] 残留占用已交回 EC 固件"));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T("[fancurve] 残留占用交回失败，保留租约下次再试：") + e.Message);
        }
    }

    /// <summary>上一次为"采样线程不在、已重新拉起"记日志的时刻（`TickCount64`）。</summary>
    private long _samplerReviveLoggedAt;

    /// <summary>至少完整跑过一拍（见 <see cref="Loop"/> 的末尾）。进程级自救从这一刻起才判"后端卡住"。</summary>
    private volatile bool _frameSeen;

    /// <summary>
    /// 采样线程看门狗：**线程不在了就重新拉起来**（每 5 秒看一眼）。
    ///
    /// <para>
    /// 为什么需要：采样这一条线程是界面、历史曲线、硬件防护、拔插切档、开机/唤醒重放
    /// 共用的唯一时钟。而 <see cref="Loop"/> 里只要有一处异常漏出内层 try，线程就**静默结束**——
    /// `_running` 仍是 true，没有任何人会再起一条：界面从此拿到不到新帧（保留上一份、
    /// 顶栏挂"数据未更新"），出路只有退出重开。看门狗把这条出路从"重开"改成"自己接上"。
    /// </para>
    /// <para>
    /// ⚠️ 只处理"线程不在了"（<c>IsAlive == false</c>），**不处理"活着但卡住"**：
    ///    卡住通常是某一发 EC 往返没回来，那种情况下再起一条会与卡着的那条抢同一条
    ///    通道（跨进程只有一条，见 EcOwner），只会把"一条半条命令"变成两条。
    ///    卡住有它自己的证据与恢复路径（`[sample] 这一拍花了 N 秒`、EcChannelLatch）。
    /// </para>
    /// <para>
    /// ⚠️ 关机路径（<see cref="PrepareShutdown"/>）先把 `_running` 置 false，这里的循环
    ///    看到它就退出，不会在关机途中把线程又拉起来。
    /// </para>
    /// </summary>
    private void SamplerWatchdog()
    {
        while (_running)
        {
            try { Thread.Sleep(5000); } catch (ThreadInterruptedException) { }
            if (!_running) return;
            if (_sampler is { IsAlive: true }) continue;

            // 与 EnsureBackgroundLoops（会话恢复那条路）共用同一把锁并**在锁里复检**：
            // 两边都"看到不在了就新建"的话会各起一条采样线程，两条同时读同一条 EC 通道。
            lock (_loopsLock)
            {
                if (_disposed) return;                          // 正在退出：别再起线程
                if (_sampler is { IsAlive: true }) continue;     // 等锁的这会儿被别处拉起来了

                var revived = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "sampler",
                    // 采样是界面 / 历史 / 温控 / 防护共用的时钟：必须比普通线程更早拿到时间片，
                    // 否则满载时温度快照过期会让风扇曲线退回固件控制（见 ProcessScheduling）。
                    Priority = ThreadPriority.AboveNormal,
                };
                _sampler = revived;
                revived.Start();
            }

            if (Environment.TickCount64 - _samplerReviveLoggedAt >= 60_000)
            {
                _samplerReviveLoggedAt = Environment.TickCount64;
                Console.Error.WriteLine(Loc.T("[sample] 采样线程已结束（不在运行），已重新拉起：")
                                        + Loc.T("界面与历史曲线会自己接上，无需重开程序"));
            }
        }
    }

    /// <summary>
    /// 起（或**重新**起）跟随进程生命周期的三条后台循环：采样、采样线程看门狗、进程级自救巡查。
    ///
    /// <para>
    /// 为什么要能"重新起"（2026-12-14）：关机 / 休眠让路时 <see cref="PrepareShutdown"/> 会把
    /// `_running` 置 false，三条循环随即各自退出。而休眠经常被取消、或醒来仍在同一个会话里 ——
    /// 那时没有任何路径把它们拉回来，界面照常、EC 通信却永久停着（见
    /// <see cref="ResumeFromSleep"/>）。所以启动与"会话没结束"两处共用这一个入口。
    /// </para>
    /// <para>
    /// 幂等：线程还活着（<c>IsAlive</c>）就不动它，只在真的不在了才新建 —— 取消关机的窗口里
    /// 循环可能还没来得及退出，重复起一条会让两个采样线程抢同一条 EC 通道。
    /// </para>
    /// </summary>
    /// <param name="first">true = 本次进程第一次启动（要接界面心跳自救、装看护任务）。</param>
    private void EnsureBackgroundLoops(bool first)
    {
        // 退出已经走过 Dispose（句柄都关了）⇒ 一条都不许再起，见 _disposed 的注释。
        if (_disposed) return;

        _running = true;

        // 恢复路径可能同时来自托盘线程（电源广播）与那道兜底核对，两边都调这里 ——
        // 不串行的话会各起一条采样线程，两条线程同时读 EC 就是通道争用的老事故。
        lock (_loopsLock)
        {
            if (_sampler is not { IsAlive: true })
            {
                _sampler = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "sampler",
                    // 采样会读 EC（含 0.45s 人为节流），但它是温控 / 防护 / 界面的唯一时钟：
                    // 原来放 BelowNormal，满载时会被普通线程饿住（温度快照过期、风扇退回固件、
                    // 界面挂「数据未更新」）。进程整体已抬到 High，这里再高一级保证节拍。
                    Priority = ThreadPriority.AboveNormal,
                };
                _sampler.Start();
            }

            // 采样线程看门狗：线程**死掉**就重新拉起来，见 SamplerWatchdog。
            if (_samplerWatch is not { IsAlive: true })
            {
                _samplerWatch = new Thread(SamplerWatchdog)
                {
                    IsBackground = true,
                    Name = "sampler-watch",
                    Priority = ThreadPriority.AboveNormal,
                };
                _samplerWatch.Start();
            }
        }

        // 进程级自救（见 AppState.SelfHeal.cs）：后端久不出帧 / 界面线程卡死 ⇒ 自己重启。
        // 界面那一路由心跳看门狗回调进来；两路共用同一个"只触发一次 + 退避"。
        UiHeartbeat.OnFatalStall = SelfHealRestart;
        StartSelfHeal(announce: first);
    }

    /// <summary>
    /// 会话**没有**真的结束（休眠被取消 / 从睡眠、休眠回到原会话）⇒ 把关机让路时落下的闸门抬起来。
    ///
    /// <para>
    /// 为什么必须有（2026-12-14 反馈的根因）：长睡眠会让 Windows 走「休眠 / 结束会话」这条路 ——
    /// 托盘图标先被系统收走（过一两秒又还回来），而我们收到 WM_QUERYENDSESSION 就把 EC 闸门
    /// **永久**落下、采样线程也停掉。休眠一旦被取消、或醒来仍在同一会话，`_shuttingDown` 与
    /// `_running` 就停在"正在关机"那一档：界面照常能开，但每一次 EC 读写都被
    /// "系统正在关机，已停止 EC 通信"挡掉 ⇒ 功能全失效、设置不生效，只有退出重开能恢复。
    /// 短睡眠（S3）不发 ENDSESSION，所以"短时间没什么事"。
    /// </para>
    /// <para>
    /// 只抬闸门与恢复循环，**不在这一拍补灯 / 补档位**：真正的唤醒补写仍由
    /// <see cref="DetectResume"/> 按"墙钟 − 醒着的时间"的跳变触发（采样恢复后的第一拍就会跑到），
    /// 这样"取消关机但没睡"的场景不会白白多写一次 EC。
    /// </para>
    /// </summary>
    public void ResumeFromSleep(string where)
    {
        // 已经退出（Dispose 走过）：这条恢复路径是计时器 / 托盘线程进来的，
        // 那时句柄都关了，再抬闸门只会让退出过程起一堆注定失败的线程。
        if (_disposed) return;

        var wasShutdown = _shuttingDown;
        var wasRunning = _running;
        _shuttingDown = false;

        // 关机请求被取消 / 从睡眠、休眠恢复：进程还在跑，把 PrepareShutdown 摘掉的运行标记补回来。
        Logging.ProcessRunMarker.Keep(Path.GetDirectoryName(_model.Path), Port, AppVersion);

        // 从睡眠 / 休眠回来 = 刚醒：背光那侧进宽限期（EC 的亮度清零可能晚一两拍才读到），
        // 清掉上一拍的亮度基线。真正的补写仍由 DetectResume 按墙钟跳变触发，这里不写 EC。
        Interlocked.Exchange(ref _blWokeAt, Environment.TickCount64);
        lock (_blFollowLock) _prevEcLevel = null;

        EnsureBackgroundLoops(first: false);

        if (wasShutdown || !wasRunning)
            Console.WriteLine(Loc.T($"[resume] {where}：会话并没有结束")
                              + (wasShutdown ? Loc.T("，EC 闸门已重新打开") : "")
                              + (wasRunning ? "" : Loc.T("，采样与自救巡查已恢复"))
                              + Loc.T("（不需要退出重开）"));
    }

    private void Loop()
    {
        while (_running)
        {
            var started = Environment.TickCount64;

            // 循环重启断路器的心跳：每分钟刷一次"最后一次还活着"的时间戳。
            // 机器断电 / 卡死的时刻就取这份心跳的近似（见 BootGuard.StartSession 的判定）。
            if (++_guardTick % 60 == 0)
            {
                try { _bootGuard?.MarkHeartbeat(); } catch { /* 账本失败不影响采样 */ }
            }

            var timingStart = Stopwatch.GetTimestamp();
            // 这一拍采样线程分配了多少托管内存（见 SnapshotAllocBytes）。
            // `GetAllocatedBytesForCurrentThread` 是读一个 TLS 计数，不分配、不触发 GC。
            var allocStart = GC.GetAllocatedBytesForCurrentThread();
            double? historyMs = null;

            // 墙钟长空档 = 睡眠/休眠唤醒 ⇒ 把易失的 MSR 设定重放一遍（见 WatchWakeGap）
            try { WatchWakeGap(); } catch { /* 重放判定不许影响采样 */ }

            var full = FullSnapshotDue();
            try
            {
                // 内部已加锁；托盘态走精简档，见 AppState.Status。
                // 历史点借 coreReady 在 EC 到位后立刻记，不等后面慢速展示段。
                var snap = Status(full, s => historyMs = AppendHistory(s));
                _frame = new SnapshotFrame(snap, full, started);
                // 整机负载判定：持续高占用时暂缓会抢资源的周期维护
                // （见下面的 MemTrim / GcWatchdog）；采样节拍与界面刷新保持正常。
                _loadCadence.Observe(Num((snap["cpu"] as JsonObject)?["usage"]),
                    Num((snap["gpu"] as JsonObject)?["usage"]));
                // HTTP 并发复用期结束后释放额外的全量树。采样线程不等待正在生成快照的请求。
                if (!full && Volatile.Read(ref _demandFrame) != null && Monitor.TryEnter(_demandLock))
                {
                    try
                    {
                        if (Environment.TickCount64 - _demandAt >= 1000) _demandFrame = null;
                    }
                    finally { Monitor.Exit(_demandLock); }
                }
                if (full) _fullTicks++; else _leanTicks++;

                // 首次请求硬件档案时才采集。直接使用已完成的全量帧，不在界面线程现读。
                if (full && _hardwareRequested)
                {
                    try { StartHardwareCollection(snap, force: false); }
                    catch { /* 档案采集失败不阻断采样 */ }
                }

                // 插拔电源自动切档（presets.perf.auto_office_on_battery）：
                // 挂在采样这一拍上 —— 它就是"每秒走一次的时钟"，且关着界面也照样走。
                try { WatchPowerSource(snap); } catch { /* 自动切档不许影响采样 */ }

                // 自动切档的崩溃恢复（auto-switch.json）：只认拔电那笔账，开机补一次。
                var perfMode = Str((snap["perf"] as JsonObject)?["mode"]);
                // 这一拍的供电形态：两条开机恢复路径都要用它（拔电那笔账只在还插着电时
                // 才该撤销，见 RestoreAutoStateOnStartup）。
                // 开机恢复只认**已确认**的供电形态：刚开机 GetSystemPowerStatus 可能还没填状态
                // （plugged 缺席），或偶发把插电报成电池 1~2 秒（见 PowerFlipConfirmMs）。
                // 把瞬间读数当成"在用电池"会让恢复档位永久跳过（重启后 GPU 被限在默认档位）。
                var bootPluggedRaw = snap["battery"] is JsonObject bobj && bobj["plugged"] is JsonValue pv
                    ? Truthy(pv) : (bool?)null;
                var bootPlugged = bootPluggedRaw is { } bp && PowerReadingSettled(bp)
                    ? bp : (bool?)null;
                var autoWrote = false;
                try { autoWrote = RestoreAutoStateOnStartup(perfMode, bootPlugged); } catch { /* 恢复不许影响采样 */ }

                // 开机恢复上次选的性能档位（固定行为，无开关；见 AppState.PowerMode.cs）。
                // 固件按档位给 GPU 的 TGP 墙 / DPTF PL1：不补这一枪，显卡就一直按默认档限
                // （G16 Pro 开机 100 W、点一次狂暴才 145 W；曙光16 热重启 APMD 虽保留但
                // 功耗墙仍回到 90 W，同样要点一次狂暴）。所以只要选过档就重放一次 0x0300，
                // 不按"EC 读回已相同"跳过。排在崩溃恢复之后：那一枪若刚写过档，本拍跳过。
                try { RestoreLastModeOnBoot(perfMode, bootPlugged, autoWrote); }
                catch { /* 开机恢复不许影响采样 */ }

                // 睡眠 / 休眠唤醒后同样补一次档位重放（S3 会重初始化 EC，显卡墙可能复位）。
                try { ReplayPerfAfterResume(perfMode, bootPlugged); }
                catch { /* 唤醒恢复不许影响采样 */ }

                // 按**所选 CPU 配置**套用功耗墙 + 六路欠压（2026-11-29 起与系统模式脱钩）：
                // 采样线程只看 `presets.cpu.active`，切系统模式不会碰 MSR。
                try { WatchCpuConfig(); } catch { /* 套用不许影响采样 */ }
                if (++_automationTick % AutomationTickEvery == 0)
                {
                    try { WatchAutomation(perfMode, snap); } catch { /* 自动化规则不许影响采样 */ }
                }

                // 键盘背光自动熄灭（presets.light）：闲置 / 锁屏判定挂在这一拍，
                // 真正的 EC 写入丢后台线程（三区背光要 1.4 秒，不能占采样）。
                try { TryAutoOffBacklight(snap); } catch { /* 自动熄灯不许影响采样 */ }
            }
            catch (Exception e)
            {
                // 出错时的语义（整帧换成一条 error）：
                // 出错的这一帧**替换** cache 而不是保留旧值，否则界面会拿一帧多年前的数字
                // 装作还在更新。界面看到 error 会显示断线。
                _frame = new SnapshotFrame(new JsonObject { ["error"] = e.Message }, full, started, Failed: true);

                // ★ 这一行以前**不存在**，于是"整拍拼装一直失败"在日志里一个字都没有
                //   （2026-12-13 用户报「睡一夜起来整页停在读取中…、点什么都没反应」，
                //    事后从日志里查不出任何原因）。失败必须留证据，60 秒最多一行。
                if (Environment.TickCount64 - _beatFailLoggedAt >= 60_000)
                {
                    _beatFailLoggedAt = Environment.TickCount64;
                    Console.Error.WriteLine(
                        Loc.T($"[sample] 这一拍拼快照失败（{(full ? "全量" : "精简")}档）：")
                        + $"{e.GetType().Name}: {e.Message}"
                        + Loc.T(" —— 界面这一拍没有数据，会保留上一份并挂「采样失败」"));
                }
            }

            // 曲线自愈：每 30 拍（≈30 秒）试一次，和采样同频，不另起线程
            try { HealFanCurve(); } catch { /* 自愈本身不许影响采样 */ }
            // 由采样线程续期，交回完成后撤销。
            try { SyncFanLease(); } catch { /* 租约不许影响采样 */ }

            // 风扇卡死自救（未开手动转速时）：判据见 Core/FanCurve/FanStuckGuard。
            // 排在自愈之后 —— 自救自己会 Stop/Start，先把"曲线根本没跑"那种交给自愈。
            try { TryFanStuckRescue(_cache); } catch { /* 自救不许影响采样 */ }

            // 硬件防护：温度/链路/写入被拒/写入速率的判定与告警（只读，不写硬件）。
            // 排在上一条之后 —— 它把"风扇卡死"的判定结果当输入抬成一条告警。
            try { TickGuard(_cache); } catch { /* 防护不许影响采样 */ }

            // 区间记录心跳：**只在"正在记录"的那几分钟里**每 2 拍写一行紧凑状态。
            // 为什么需要：平时后端只记"事件"，一段没问题的时间窗口里日志是一片空白，
            // 导出的文件会只有头尾两行 —— 那对"截取问题区间"毫无意义。
            // 有了心跳，这段日志就是一条能对时间轴的温度/转速曲线，问题时刻前后都有数。
            if (_tick % 2 == 0)
            {
                try { CaptureBeat(_cache); } catch { /* 心跳不许影响采样 */ }
                try { CaptureAutoCheck(_cache); } catch { /* 自动记录判定也不许影响采样 */ }
            }

            // 空闲归还工作集：每分钟问一次「界面关着 + 距上次满 15 分钟」。
            // 只托盘常驻时每秒采样还在分配对象，工作集会慢慢爬回来，隔一段收一次
            // 才能长期停在低位（关窗那一次由 UiHost 自己触发，这里管的是长期漂移）。
            // ⚠️ 启动前 3 分钟不动手：那会儿正在预热（硬件档案 / EC / 传感器），
            //    换出去马上又被拉回来，白付缺页。
            // ⚠️ TrimAsync 内部丢线程池，这一拍不会被 GC 卡住。
            // ⚠️ 整机持续高占用（游戏 / 渲染 / 烤机）期间不做：工作集换出后马上又缺页拉回，
            //    还会带一轮阻塞回收，在满载时就是给正在跑的程序添卡顿；等负载回落再补。
            if (!_loadCadence.HighLoad && _tick % 60 == 0 && (DateTime.Now - _startedAt).TotalMinutes >= 3)
            {
                try { if (MemTrim.IdleDue) MemTrim.TrimAsync("空闲"); } catch { /* 不许影响采样 */ }
            }

            // 托盘态提前回收短命对象。全堆检查仍每 30 拍一次，工作集修剪独立计时。
            // 高占用期间同样暂缓：满堆回收会阻塞采样与界面，负载回落后下一拍自然补上。
            if (!_loadCadence.HighLoad && _tick % 15 == 0 && (DateTime.Now - _startedAt).TotalSeconds >= 15)
            {
                try { GcWatchdog.Check(_tick % 30 == 0, !full); } catch { /* 不许影响采样 */ }
            }

            // 供电形态决定下一拍睡多久（插电 1 秒 / 电池 2 秒，见 SampleIntervalAcMs）。
            // `_onBattery` 由 BuildSnapshot 从 `battery.plugged` 刷新，这里只读。
            // 只在翻转的那一拍打一行 —— 拔插电源是用户能感知的事件，日志里该有痕迹。
            if (_onBattery != _onBatteryLogged)
            {
                _onBatteryLogged = _onBattery;
                Console.WriteLine(_onBattery
                    ? Loc.T($"[sample] 电池供电：采样间隔 {SampleIntervalBattMs} ms（风扇曲线仍每秒一轮）")
                    : Loc.T($"[sample] 已接电源：采样间隔 {SampleIntervalAcMs} ms"));
            }

            // 唤醒只读守护：交还确认且拿到有效温度样本才放行风扇写入（未满足时一个字节都不写）
            try { CheckResumeGate(); } catch { /* 不许影响采样 */ }

            // 这一拍的分配量（含 Status 拼快照 + 历史追加 + 各守卫）。放在"干完活"之后、
            // 睡之前：睡多久不产生分配，量到的是真正的每拍成本。
            var allocNow = GC.GetAllocatedBytesForCurrentThread();
            Interlocked.Exchange(ref _allocLastTick, allocNow - allocStart);
            Interlocked.Add(ref _allocSum, allocNow - allocStart);
            Interlocked.Increment(ref _allocTicks);

            var interval = _onBattery ? SampleIntervalBattMs : SampleIntervalAcMs;
            var spent = Environment.TickCount64 - started;
            (full ? _fullTimings : _leanTimings).Add(Stopwatch.GetElapsedTime(timingStart).TotalMilliseconds,
                historyMs, interval);

            // 采样心跳：一拍花掉好几秒 = 卡在 EC 上（读超时 / 固件忙）。这期间界面上的
            // 温度转速会停在上一帧，而界面自身察觉不到"数据是死的" —— 日志里必须留痕，
            // 否则事后只有"数字看着正常但不对"这一条线索。
            // 卡住时会每拍都超时 ⇒ 60 秒最多打一行，别把日志刷成一片。
            var slow = spent >= SlowTickMs;
            NoteSlowTick(slow);
            if (slow && Environment.TickCount64 - _slowLoggedAt >= 60_000)
            {
                _slowLoggedAt = Environment.TickCount64;
                Console.Error.WriteLine(Loc.T($"[sample] 这一拍花了 {spent / 1000.0:0.#} 秒（EC 慢或卡住）：")
                                        + Loc.T("界面上的读数会停在这一拍之前，恢复后自动继续"));
            }
            var wait = interval - (int)spent;
            if (wait > 0)
            {
                // ⚠️ 用 WaitOne 而不是 Sleep：`DemandFullSnapshot()` 会在"缓存还是精简档"
                //    时 Set 一下，把"等下一个整拍"变成"立刻出这一帧"（见 _wake）。
                //    Stop() 走 Interrupt()，所以这层 catch 必须留着。
                try { _wake.WaitOne(wait); }
                catch (ThreadInterruptedException) { break; }
            }

            // 记下这一拍真正结束的时刻，下一拍用它判断"墙钟有没有出现长空档"（见 WakeGapMs）。
            // 放在 wait 之后：睡眠发生在 WaitOne 里面，睡着的那段时间就会体现在下一个 gap 上。
            _lastLoopEnd = Environment.TickCount64;
            // 至少完成过一拍：进程级自救（AppState.SelfHeal.cs）从这一刻起才判"后端卡住"。
            // 启动阶段本来就可能慢（EC 未就绪、原厂占用要等 90 秒），不能当卡死重启。
            if (!_frameSeen) _frameSeen = true;
        }
    }

    // ================================================================ 睡眠唤醒重放
    //
    // MSR 全是易失的：PL1/PL2（0x610）和 FIVR 四路电压（0x150）睡一觉就回到固件默认。
    // 不补的话，用户合盖一夜再打开会看到"功耗墙回到 80W、欠压回到固件默认"，而界面上
    // 还显示着他设的 -150 —— 那正是本项目最忌讳的"界面在骗人"。
    //
    // 判据故意用**墙钟空档**而不是 `SystemEvents.PowerModeChanged`：
    //   · 那个事件挂在 WPF 的消息泵上，还要额外引 Microsoft.Win32.SystemEvents；
    //   · 而且它只报"电源状态变了"，休眠唤醒、驱动卡死、系统挂起全都长得不一样。
    // 采样线程本来就是每秒一拍，墙钟突然跳掉十几秒只可能是睡过去了 —— 零依赖、还更稳。

    /// <summary>正常采样 1~2 秒一拍；空档超过这个值就当作睡眠/休眠唤醒。</summary>
    private const int WakeGapMs = 12_000;

    /// <summary>一拍超过这么久就记一行"EC 慢"（别每拍都记，见 <see cref="_slowLoggedAt"/>）。</summary>
    private const int SlowTickMs = 8_000;

    private long _slowLoggedAt;

    /// <summary>上一次为"这一拍拼快照失败"记日志的时刻（`TickCount64`），见 <see cref="Loop"/> 的 catch。</summary>
    private long _beatFailLoggedAt;

    /// <summary>上一拍结束的时刻（`Environment.TickCount64`）。</summary>
    private long _lastLoopEnd = Environment.TickCount64;

    /// <summary>
    /// 发现墙钟长空档就按**当前所选配置**重放一次。串行入口负责 Intel 的 MSR 通道复位、
    /// AMD 的 EC 写入条件、总开关与「不偏移」语义；这里不再单独读旧日志。
    /// 总开关关着时入口不写任何设定（AMD 残留覆盖的交回仍照常重试）。
    /// </summary>
    private void WatchWakeGap()
    {
        var gap = Environment.TickCount64 - _lastLoopEnd;
        if (gap < WakeGapMs) return;
        if (!_cpuTuning.Prepared) return;   // 截图 / 自检实例没有准备阶段，不重放
        Console.WriteLine(Loc.T($"[power] 墙钟跳了 {gap / 1000} 秒（睡眠/休眠唤醒？）：按当前选中的配置重放 CPU 调校"));
        ApplyCpuConfigOnWake();
    }

    /// <summary>
    /// 区间记录心跳：正在记录时每 2 拍写一行紧凑状态（`[记录] …`）。
    ///
    /// 平时后端**只记事件**，一段平安无事的窗口里日志是空白 —— 那样"截取问题区间"
    /// 只会得到头尾两行标记，等于没用。加上心跳后，导出的那段就是一条能对时间轴的
    /// 温度 / 占用 / 转速 / duty 曲线，问题发生前后都有数可看。
    /// ⚠️ 只在 `LogCapture.Active` 期间写：不进日常日志（否则 8MB 上限会被心跳自己顶爆），
    ///    这也是"全量日志照旧、区间只是多切一份"的边界。
    /// </summary>
    private void CaptureBeat(JsonObject? snap)
    {
        if (snap is null || !Logging.LogCapture.Active) return;

        var cpu = snap["cpu"] as JsonObject;
        var gpu = snap["gpu"] as JsonObject;
        var ec = snap["ec"] as JsonObject;
        var perf = snap["perf"] as JsonObject;        // ⚠️ CPU 温度不在 status.cpu 里（那边只有占用/频率/功率），实测温度在 `ec.cpu_temp`
        //    （EC 侧）—— 没有 EC 的机型就干脆不显示，别拿 -- 占位。
        // ⚠️ 曲线 duty 走 `Fan.State()`：它不在 /api/status 里（是另一个端点），
        //    每 2 拍取一次只在记录期间发生，开销可以忽略。
        var fan = Fan.State() as JsonObject;
        var duty = Num(fan?["duty"]) ?? Num(fan?["stuck_duty"]);

        var parts = new List<string>();
        parts.Add($"CPU {(ec is not null && Num(ec["cpu_temp"]) is { } ct ? I0(ct) + "°C" : "?°C")}"
                  + $"/{I0(cpu?["usage"]) ?? 0}% {F1(cpu?["power"]) ?? 0}W");
        if (gpu is not null && Truthy(gpu["available"]) != false)
            parts.Add($"GPU {I0(gpu["temp"]) ?? 0}°C/{I0(gpu["usage"]) ?? 0}%");
        if (ec is not null)
            // 三风扇机型（layout 认到 fan3_rpm）就把第三路也写进这一行；没有就还是两路。
            parts.Add(I0(ec["fan3_rpm"]) is { } f3
                ? Loc.T($"风扇 {I0(ec["fan1_rpm"]) ?? 0}/{I0(ec["fan2_rpm"]) ?? 0}/{f3} RPM")
                : Loc.T($"风扇 {I0(ec["fan1_rpm"]) ?? 0}/{I0(ec["fan2_rpm"]) ?? 0} RPM"));
        if (duty is not null) parts.Add($"duty {I0(duty)}%");
        if (perf is not null) parts.Add(Loc.T($"模式 {Str(perf["mode"]) ?? "-"}"));
        parts.Add(Loc.T("EC写:") + (Truthy(snap["ec_writes"]) ? Loc.T("开") : Loc.T("关")));

        Console.WriteLine(Loc.T("[记录] ") + string.Join(" | ", parts));
    }

    /// <summary>
    /// 自动记录判定：与心跳同一个节拍（每 2 拍）调一次，温度从同一帧快照里取。
    /// ⚠️ 放在心跳旁边是刻意的：两件事都用同一帧数据、同一个节拍，
    ///    分开放会多一次锁竞争，也容易两边节拍不一致（开录的那一拍没有心跳行）。
    /// </summary>
    private void CaptureAutoCheck(JsonObject? snap)
    {
        if (snap is null || !Logging.LogCapture.AutoOn) return;
        var ec = snap["ec"] as JsonObject;
        var gpu = snap["gpu"] as JsonObject;
        Logging.LogCapture.AutoCheck(Num(ec?["cpu_temp"]), Num(gpu?["temp"]));
    }
}
