using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http;
using QControl.App.Http.Contract;
using QControl.Core.Devices;
using QControl.Core.History;
using QControl.Core.Model;

namespace QControl.App.Ui;

/// <summary>
/// 已保存的背光（`presets.backlight`）。<c>Zones</c> 恒为 3 项，下标 = 界面 A/B/C（EC 地址 5/4/3）。
/// <c>Effect</c> 是 EC 灯效码（常亮 1 / 呼吸 3 / 多彩循环 6 / 流光溢彩 7），null = 配置里没有。
/// <c>Sync</c> = 分区联动：开启后调任一区，其余键盘分区跟着变；配置里缺省 false。
/// <c>SyncLights</c> = 灯珠联动：Logo 与尾灯同色；<c>SyncAll</c> = 神光同步全同步总开关：
/// 键盘分区、Logo 灯与尾灯全部同色（与上面两项并存，开启时覆盖它们）。
/// <c>Power</c> = 灯光总开关（`presets.backlight.enabled`，缺省 true；关闭时写灯效码 0 锁定）。
/// </summary>
internal readonly record struct BacklightPreset(int[][] Zones, long? Effect, bool Sync,
                                               int[]? Logo = null, int[]? Tail = null,
                                               long? Level = null,
                                               long? LogoEffect = null, long? TailEffect = null,
                                               bool SyncLights = false,
                                               bool SyncAll = false,
                                               bool Power = true,
                                               long? LogoLevel = null, long? TailLevel = null);

/// <summary>
/// WPF 界面的数据入口。独立界面通过 UiBridge 转发到后端的同一套实现，
/// 同进程及自检直接调用。写操作仍由 UiActions 和 PostHandlers 执行原有守卫。
///
/// ⚠️ 只读 <see cref="AppState.CachedStatus"/>，**绝不**在 UI 线程上调 Status() 现算 ——
///    那会当场读 EC/PDH（非管理员还会抛），界面就会一秒一卡。
/// ⚠️ DTO 是契约生成物（spike/_gen_dtos.py）。这里反序列化用的是同一份 DTO 和同一份
///    JsonOptions，所以界面拿到的字段与契约**逐字一致**。
/// </summary>
internal sealed partial class LocalApi
{
    private readonly AppState? _state;

    // 采样 1 秒一拍、界面也 1 秒一刷：两边错开的时候会拿到**同一份** JsonObject 实例。
    // 按引用判等直接复用上次的 DTO，省掉每秒一次的全量反序列化（100+ 字段）。
    private JsonObject? _lastStatusNode;
    private StatusDto? _lastStatusDto;

    /// <summary>本次界面会话里见过**全量帧**没有（首帧兜底的闸门，见 <see cref="Status"/>）。</summary>
    private bool _sawFull;

    /// <summary>精简帧最长能老多久还允许当首帧画（毫秒）。见 <see cref="Status"/>。</summary>
    private const long PartialMaxAgeMs = 3000;

    /// <summary>
    /// 最近一次 <see cref="Status"/> 交出去的是不是**精简帧**（缺展示段）。
    ///
    /// 界面靠它决定"要不要继续用 150 ms 的快节奏等全量帧"（见 `MainWindow.MarkFirstData`）：
    /// 精简帧只够画温度/转速/占用，展示段还在路上，这时候切回 1 秒就会让补全慢半秒。
    /// </summary>
    public bool LastWasPartial { get; private set; }

    // 历史曲线同理：版本号没动就用上次的 DTO（见 History() 的注释）
    private long _lastHistVersion = -1;
    private HistoryDto? _lastHistory;

    public LocalApi(AppState? state) => _state = state;

    /// <summary>
    /// 「界面还开着、还在看」的心跳 —— 把全量快照的需求窗口续上
    /// （关窗后没人看，采样线程就走精简档）。
    ///
    /// 这不是业务写操作（不碰 EC、不改 presets），只是延长一个"需求窗口"，
    /// 所以放在这里而不是 PostHandlers。
    /// </summary>
    public void KeepUiAlive()
    {
        if (UiBridge.Connected) { UiBridge.Call<bool>(nameof(KeepUiAlive)); return; }
        _state?.DemandFullSnapshot();
    }

    /// <summary>
    /// 「一键采集」进行到哪一步（`null` = 没在采）。界面在采集期间每 300 ms 读一次。
    ///
    /// 采集是个 30 秒的 POST，进度由后端单独读取 volatile 字段。
    /// **只报阶段，不报百分比** —— 那些数字编不出来。
    /// </summary>
    public string? AdoptStage
        => UiBridge.Connected ? UiBridge.Call<string?>(nameof(AdoptStage)) :
           _state?.AdoptStage;

    /// <summary>采集进行到第几段（1..5；0 = 没在采）。界面画分段进度用。</summary>
    public int AdoptStep
        => UiBridge.Connected ? UiBridge.Call<int>(nameof(AdoptStep)) :
           _state?.AdoptStep ?? 0;

    /// <summary>
    /// 原厂里**会碰 EC 的那几只**是否在跑（不含提示条 OSD）。
    /// 采集页据此显示「退出原厂」：标定阶段它们本该是关的，被拉回来就得当场退掉。
    /// </summary>
    public bool VendorEcRunning
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(VendorEcRunning)) :
           _state?.VendorEcAlive == true;

    /// <summary>「观察原厂」是否正在进行（界面据此显示「完成观察」按钮）。</summary>
    public bool Observing
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(Observing)) :
           _state?.Observing ?? false;

    /// <summary>
    /// 原厂此刻有没有**可点的界面**（采集门槛用，见 <see cref="VendorPrompt"/>）。
    ///
    /// 直接读进程与窗口，不走 HTTP 也不走 10 秒一份的缓存：用户点「一键采集」的那一刻
    /// 刚打开原厂，缓存里还是"没在跑"，那就会把他赶去一个已经开着的窗口前。
    /// 代价是枚举 5 个进程名 + 一次 `GetProcessesByName`（几毫秒），点一次按钮摊得起。
    /// </summary>
    public VendorUiState VendorUi
        => UiBridge.Connected ? UiBridge.Call<VendorUiState>(nameof(VendorUi)) :
           _state?.VendorUi() ?? VendorUiState.Unknown;

    /// <summary>
    /// 这台机器上原厂控制中心的**存在形态**（采集门槛用，见 <see cref="VendorPrompt"/>）。
    ///
    /// 与 <see cref="VendorEcRunning"/> 不是一回事：没装 / 只卸载一半 = 引导那一步无对象可抓，
    /// 确认框不该再说"标定完提示你打开原厂"。判据见 `AppState.VendorInstallState`。
    ///
    /// 没有后端（`--ui-shot` 那条无 AppState 的路径）时按「装了」：判"没装"是结论性的，
    /// 拿不到证据就不该改变行为（原来那句"读不到状态不拦"同一条规矩）。
    /// </summary>
    /// <summary>
    /// **截图专用**：假装原厂在这台机器上的存在形态（`--fake-vendor absent|stale`）。
    ///
    /// 生产路径恒 null。存在的唯一理由：本机装着原厂，构造不出 `Absent` / `Stale`，
    /// 而"原厂已卸载"那一版界面（OSD 选项置灰、采集门槛少两段文案）必须拍到图才算验过。
    /// 只由 <see cref="SelfTest.UiShot"/> 在截图线程里赋值，截完即进程退出。
    /// </summary>
    internal static VendorPresence? FakeVendorPresence;

    public VendorPresence VendorInstallState
        => UiBridge.Connected ? UiBridge.Call<VendorPresence>(nameof(VendorInstallState)) :
           FakeVendorPresence ?? _state?.VendorInstallState ?? VendorPresence.Installed;

    /// <summary>
    /// 本机是否可信（`Device.MachineTrusted`：档案验过 ∧ 型号名命中，或档案来自本机采集）。
    ///
    /// 与 <c>device_verified</c> 不是一回事：那个是**档案**的属性（这份档案在作者机器上标定过），
    /// 本机型号没命中 `calibrated_for` 时它仍是 true，而 EC 一个字节都不发。
    /// 关于页的机型卡按这个画，才与顶栏胶囊的「未适配」一致（2026-12-09）。
    ///
    /// 没有后端（截图 / 自检）时按**可信**处理：与 <see cref="VendorInstallState"/> 同一条规矩 ——
    /// "未适配"是结论性的判断，拿不到证据就不该把界面画成未适配。桩样本 app_about.json
    /// 本来就是已验证机型，返回 false 会让关于页冒出"档案已验证 · 本机未命中"这句假话
    /// （2026-12-09 新改动引入）。
    /// </summary>
    public bool MachineTrusted
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(MachineTrusted)) :
           _state?.Current.MachineTrusted ?? true;

    /// <summary>
    /// 当前**实际生效**的 EC 写许可（已适配机型默认就是开）。
    /// 关于页用它决定要不要摆「启用本机」—— 写都开了还摆一颗"启用"，点下去只是白重启一次。
    /// </summary>
    public bool EcWritesAllowed
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(EcWritesAllowed)) :
           _state?.Current.WritesAllowed ?? false;

    /// <summary>
    /// 「引导适配」当前走到哪一步（步骤清单 + 每步抓到几条 + 有没有走完）。
    /// 与 <see cref="AdoptStage"/> 同源，后端直接读内存。
    /// 采集结束后返回的 <c>active</c> 是 false —— 界面据此关掉引导弹窗。
    /// </summary>
    public JsonObject? GuideView
        => UiBridge.Connected ? UiBridge.Call<JsonObject?>(nameof(GuideView)) :
           _state?.Guide.Snapshot();

    /// <summary>
    /// 用户在引导面板上点「这一步做完了」/「这台没有这项」。
    /// 返回 true = 步骤走完（界面应当请求结束观察，不用等满 150 秒）。
    /// </summary>
    public bool GuideMark(bool skip)
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(GuideMark), skip) :
           _state?.Guide.Mark(skip) ?? false;

    /// <summary>退回上一步（点错了 / 原厂那一下没写 EC）。返回 false = 已经在第一步。</summary>
    public bool GuideBack()
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(GuideBack)) :
           _state?.Guide.Back() ?? false;

    /// <summary>
    /// 记一条硬件实物答案（EC 自报不出来、只能照机身答的那几问）。
    /// 与标记走同一条通道，问卷就在引导小窗里，跟步骤同屏。
    /// </summary>
    public void GuideAnswer(string id, string? answer)
    {
        if (UiBridge.Connected) { UiBridge.Call<bool>(nameof(GuideAnswer), id, answer); return; }
        _state?.Guide.AnswerHardware(id, answer);
    }

    /// <summary>请求提前结束当前观察窗口（「完成观察」按钮）。</summary>
    public void RequestObserveStop()
    {
        if (UiBridge.Connected) { UiBridge.Call<bool>(nameof(RequestObserveStop)); return; }
        _state?.RequestObserveStop();
    }

    /// <summary>
    /// 请求把观察窗口往后推（引导小窗上的「再等 60 秒」）。
    /// 到点就按"没做到"收尾，所以这颗按钮是用户唯一能挽回那一步的入口。
    /// </summary>
    public void RequestObserveExtend(int seconds)
    {
        if (UiBridge.Connected) { UiBridge.Call<bool>(nameof(RequestObserveExtend), seconds); return; }
        _state?.RequestObserveExtend(seconds);
    }

    /// <summary>没有真数据源（没找到 model.json / 初始化失败）时界面要显示"读不到"，别装作有。</summary>
    public bool HasState
        => UiBridge.Connected ? UiBridge.HasState :
           _state is not null;

    /// <summary>
    /// 当前历史曲线时间窗（秒，已按配置归一）。
    /// 总览页的「最近 N 秒」文案与系统页滑块都读这一份；没有后端（截图 / 自检）时给默认值。
    /// </summary>
    public int HistoryWindowSec
        => UiBridge.Connected ? UiBridge.Call<int>(nameof(HistoryWindowSec)) :
           _state?.HistoryWindowSec ?? HistoryWindow.DefaultSec;
    public (long AgeMs, bool Failed)? SnapshotFreshness
        => UiBridge.Connected ? UiBridge.Call<(long AgeMs, bool Failed)?>(nameof(SnapshotFreshness)) :
           _state?.SnapshotFreshness;

    /// <summary>
    /// 读当前一秒的快照。任何异常都返回 null —— 界面按"没有数据"处理，不抛进渲染循环。
    ///
    /// ⚠️ 2026-11-02 起采样线程在**没人看的时候**只拼精简档（见 `AppState.DemandFullSnapshot`）。
    ///    所以这里先续上需求窗口、再要求"缓存必须是全量帧"：宁可让界面显示一帧
    ///    "读取中…"（≤1 个采样拍），也不能把缺段的快照渲染出去（那会像字段丢了）。
    ///
    /// ⚠️ 2026-12-11 修订上面那一条（用户报「后台挂久了，点开界面数据要等很久才出现」）：
    ///    "≤1 个采样拍"这个前提**不成立** —— 首帧那一拍要补的展示段（hwmon / 磁盘 IOCTL /
    ///    WMI 内存·网络·显示 / device / env）在托盘常驻期间一次都没跑过，页早被
    ///    `MemTrim` 换出（实测关窗后工作集 185 → 1.9 MB），得逐页缺页拉回来，
    ///    再叠上两发 EC 的 0.45 s 节流 ⇒ 首帧 1~7 秒都见过。
    ///    而缓存里那份**精简帧**是热的（`ec` / `cpu` / `gpu` / `battery` / `perf`），
    ///    总览页与顶栏要的全在里面。所以：**本次界面会话还没见过全量帧时，允许精简帧先上屏**，
    ///    展示段随全量帧补（界面那边 `MarkFirstData(partial)` 会继续用 150 ms 的探针等它）。
    ///
    /// ⚠️ 只在**首帧**这么干（`_sawFull`）：一旦见过全量帧，之后某拍若退回精简档
    ///    （需求窗口断了 / 采样卡了），照旧回 null 等下一拍 —— 那时界面上已经有完整的数，
    ///    拿一份缺段的帧去覆盖它才是真的"字段丢了"。
    ///
    /// ⚠️ 还要调用方**点名允许**（<paramref name="allowPartial"/>），默认不许。
    ///    目前只有总览页允许：精简帧里有它要的全部字段（`ec` / `cpu` / `gpu` / `perf`）。
    ///    别的页不行 —— 系统页会拿 `device.writes_allowed` 画「可写/只读」徽章、
    ///    拿 `disk_info` 画硬盘卡，缺了就会先闪一下"只读 / 未读到"，
    ///    那是本项目最不能出现的"界面在骗人"。宁可让它多等半秒。
    /// </summary>
    /// <param name="allowPartial">这一拍允许用精简帧当首帧吗（见上）。</param>
    public StatusDto? Status(bool allowPartial = false)
    {
        if (UiBridge.Connected)
        {
            FinishWarmup();
            return RemoteStatus(allowPartial);
        }
        if (PublishedStatus(allowPartial) is not { } node) return null;
        if (ReferenceEquals(node, _lastStatusNode) && _lastStatusDto is not null) return _lastStatusDto;
        try
        {
            _lastStatusDto = JsonSerializer.Deserialize(node, UiSnapshotJson.Default.StatusDto);
            _lastStatusNode = node;
            return _lastStatusDto;
        }
        catch
        {
            return null;
        }
    }

    private JsonObject? PublishedStatus(bool allowPartial)
    {
        if (_state is null) return null;
        _state.DemandFullSnapshot();

        // 绝不能退化成 CachedStatus() 的"现算"分支：那会当场读 EC（0.45s 节流），
        // 表现就是"窗口刚打开时卡半秒"。只读采样线程已经发布的那一帧。
        LastWasPartial = false;
        if (_state.CachedFrame is not { } frame) return null;

        // ★ 采样线程拼快照失败的那一拍（`Status(full)` 抛了，见 AppState.Loop 的 catch）
        //   **一律当"这一拍没有数据"**，绝不把它当一帧发出去。
        //
        // 为什么（2026-12-13 用户报「睡一夜起来整页停在读取中…、点什么都没反应」）：
        // 那种帧的内容只有 `{"error": "..."}`，反序列化成 DTO 之后**每个字段都是 null** ——
        // 页面于是把已经画好的数字全部抹成「读取中…」/「--」，而这一拍每半秒来一次，
        // 抹一次、画一次都轮不上：用户看到的就是"界面还在、数字永远不出来"。
        // 而失败原因只在内存里，日志里一个字都没有（那时 catch 是静默的）。
        // 现在：帧失败 = 界面保留上一份好数据，顶栏由 `SnapshotFreshness` 的
        // `Failed` 挂出「⚠ 采样失败」（见 MainWindow.UpdateStaleChip），如实说清。
        if (frame.Failed) return null;

        if (!frame.Full)
        {
            if (!allowPartial) return null;
            // 见过全量帧之后不再接受缺段的帧（见上面第二条注释）。
            if (_sawFull) return null;
            // 太旧 = 采样线程卡住了（或刚被 Interrupt）：宁可继续「读取中…」。
            // 3 秒 = 电池上最长的一拍（2 s）+ 一次抖动的余量；再放宽就是"拿旧温度当现在"。
            if (frame.AgeMs > PartialMaxAgeMs) return null;
            LastWasPartial = true;
        }
        else
        {
            _sawFull = true;
        }

        return frame.Node;
    }

    /// <summary>
    /// 同一版本复用整帧，跨帧只转换新增采样点。
    /// </summary>
    public HistoryDto? History()
    {
        if (UiBridge.Connected)
        {
            FinishWarmup();
            return RemoteHistory();
        }
        if (_state is null) return null;

        var version = _state.HistoryVersion;
        if (version == _lastHistVersion && _lastHistory is not null) return _lastHistory;
        try
        {
            var dto = _state.ChartSnapshot(ref _lastHistVersion, _lastHistory);
            _lastHistory = dto;
            return dto;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// `GET /api/fancurve` 的进程内等价物（<c>FanCurveEngine.State()</c>）。
    /// 每次从曲线引擎读取内存状态。跨进程时直接传输已解析的点列，只在窗口构造 DTO。
    /// </summary>
    public FanCurveStateDto? FanState()
    {
        if (UiBridge.Connected)
        {
            try { return UiBridge.Call<FanCurveStateDto?>(nameof(FanState)); }
            // 传输端序列化失败或接收端字段无效时，与本地读取一样仅让风扇数据缺测。
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { return null; }
        }
        if (_state is null) return null;
        try
        {
            return JsonSerializer.Deserialize<FanCurveStateDto>(_state.Fan.State(), ApiResponse.JsonOptions);
        }
        catch
        {
            return null;
        }
    }


    // ---------------------------------------------------------------- 低频读口
    // ⚠️ 下面两个**会真的去问系统**（powercfg 要起进程、NVML 要开库），
    //    调用方必须放在 Task.Run 里，别在 UI 线程上每秒调（那正是"界面一秒一卡"的成因）。

    /// <summary>截图专用：假装有几条电源计划（与 <see cref="FakeAutomation"/> 同一套口子）。</summary>
    internal static PowerPlansDto? FakePlans;

    /// <summary>`GET /api/power/plans`：电源计划列表 + 当前项。</summary>
    public PowerPlansDto? Plans()
        => UiBridge.Connected ? UiBridge.Call<PowerPlansDto?>(nameof(Plans)) :
           FakePlans ?? Read<PowerPlansDto>(() => QControl.Hal.Sensors.PowerPlans.List());

    // 总览只显示当前名称。直接读 Windows 已解析的本地化名称，失败时才让后端枚举计划。
    internal string? ActivePlanName() => FakePlans is { } sample ? SelectedPlan(sample)
        : ResolvePlanName(QControl.Hal.Sensors.PowerPlans.ActiveSchemeName(), Plans);

    internal static string? ResolvePlanName(string? name, Func<PowerPlansDto?> fallback)
        => string.IsNullOrWhiteSpace(name) ? SelectedPlan(fallback()) : name;

    private static string? SelectedPlan(PowerPlansDto? plans)
        => plans?.Plans?.FirstOrDefault(p => p.Guid == plans.Active)?.Name;

    /// <summary>
    /// 内建屏亮度（0~100）—— **没有对应的 HTTP GET**，读只走这里；
    /// 写走 POST `/api/display/brightness`（<see cref="Post"/>）。
    /// ⚠️ 会真的问 WMI（20~50ms），调用方必须放 Task.Run —— 与 <see cref="Plans"/> 同一条规矩。
    /// </summary>
    public JsonObject? Brightness()
    {
        if (UiBridge.Connected) return UiBridge.Call<JsonObject?>(nameof(Brightness));
        try
        {
            return QControl.Hal.Sys.ScreenBrightness.Read();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 每条计划的关键数值（处理器最小/最大状态、系统散热方式；交流与电池各一份）。
    ///
    /// 走 powrprof 的 `PowerRead?CValueIndex`（进程内、微秒级、返回**合并后的有效值**），
    /// 不是读注册表 —— 注册表里只有"自己覆盖过的"项，本机平衡/办公/游戏那三条一个值都没有。
    /// ⚠️ 是系统调用，但极快；仍然放在 <see cref="Plans"/> 同一个 Task.Run 里调，别放 UI 线程。
    /// </summary>
    public Dictionary<string, QControl.Hal.Sensors.PowerPlans.PlanValues> PlanValues(
        IEnumerable<string?>? guids)
    {
        if (UiBridge.Connected)
        {
            var values = UiBridge.Call<Dictionary<string, QControl.Hal.Sensors.PowerPlans.PlanValues>>(
                nameof(PlanValues), guids);
            return new(values, StringComparer.OrdinalIgnoreCase);
        }
        var map = new Dictionary<string, QControl.Hal.Sensors.PowerPlans.PlanValues>(
            StringComparer.OrdinalIgnoreCase);
        foreach (var g in guids ?? [])
        {
            if (string.IsNullOrEmpty(g)) continue;
            map[g] = QControl.Hal.Sensors.PowerPlans.Values(g);
        }
        return map;
    }

    /// <summary>
    /// CPU 功耗整块状态（界面只认这个）。PL 不可用时 Pl1/Pl2 为 null；
    /// 电压不可用（驱动不在 / 0x150 读不出来）时六路 mV 全为 null。
    /// `Vendor` = `intel` / `amd` / `other` / null（认不出来）：AMD 上 PL 与欠压**必然**都不可用，
    /// 界面据此说「不支持 AMD」，而不是含混地说「通道不可用」（见 <see cref="QControl.Core.Power.CpuVendors"/>）。
    /// </summary>
    /// <summary>
    /// 截图专用：假装 Intel XTU 在跑（`--ui-shot --fake-xtu`）。
    ///
    /// 与 <see cref="FakeVendorPresence"/> 同一套口子：这台机器没装 XTU，"XTU 接管"那一版
    /// 界面（卡头标签、整块置灰、面板说明行）否则永远拍不到。只在截图线程里赋值，截完即退出；
    /// **不参与写入决策**（真正的让路在后端守卫里）。
    /// </summary>
    internal static bool? FakeXtuRunning;

    /// <summary>
    /// 截图专用：假装是已适配的 AMD 机型（`--ui-shot --fake-amd`）。
    /// 只改这份 DTO 的显示字段，不碰后端状态与硬件；用来拍 AMD 版的 CPU 配置界面。
    /// </summary>
    internal static bool FakeAmd;

    /// <summary>
    /// 截图专用：假装是正常的 Intel 机型（`--ui-shot --fake-intel`）。本机装了 ThrottleStop / XTU
    /// 或 MSR 读不到时，CPU 配置界面会置灰，拍不到"就绪"那一版；只改 DTO 显示字段，不碰后端与硬件。
    /// </summary>
    internal static bool FakeIntel;

    public sealed record CpuPowerInfo(
        bool PlAvailable, int? Pl1, int? Pl2, bool Locked,
        bool VoltAvailable, int? CoreMv, int? CacheMv, int? GtMv, int? GtUnsliceMv,
        int? SaMv, int? ECacheMv, string? TuneReason, bool TsRunning, string? Vendor = null,
        // 使能位（bit15 / bit47）：false = 这条墙不生效（瓦数里仍留着旧值）。
        // null = 这一拍没读到 / 旧后端没这个字段 —— 界面只对明确的 false 做提示。
        bool? Pl1Enabled = null, bool? Pl2Enabled = null,
        // 本档 BIOS/DPTF 动态 PL1（W，档案实测）。null = 这台机器没记录 ⇒ 界面不标。
        // 与 Pl1（MSR 0x610 的值）是两份：CPU 取更严的一份，所以 Pl1 高于它时调高不生效。
        int? DptfPl1 = null,
        // 本档的默认值（「恢复默认」写它：本档固件上限，读不到才退回机器级固件墙）。
        int? DefaultPl1 = null, int? DefaultPl2 = null,
        // 当前选中的那套 CPU 配置（c1/c2/c3）+ 三套一览（每套 pl1_w / pl2_w / saved / summary）。
        string? ActiveConfig = null, JsonObject? Configs = null,
        // CPU 配置总开关：**默认关**（2026-11-29 用户定），关着时界面置灰、后端也不写 MSR。
        bool CpuEnabled = false,
        // MCHBAR（BIOS/DPTF 维护的那份 PL）的 PL2，W。null = 读不到。
        // 与 Pl2（MSR 0x610 的现值）是两份：ThrottleStop 只改 MSR，不改这份 ⇒
        // 配置里没存 PL2 时，界面用这一份当起点，不要拿 MSR 里别人留下的值冒充固件墙。
        int? MmioPl2 = null,
        // 本次开机**固件（BIOS / XTU）写进 0x150 的六路偏移**（mV）：
        // `{core, cache, e_cache, gt, gt_unslice, sa}`；null = 还没采到。
        // 界面用它把「不偏移」讲清楚 —— 那是"这一路不写"，硬件仍按这份值跑。
        JsonObject? BiosOffsets = null,
        // Intel XTU 的程序进程是否在跑（不含常驻服务）：与 TsRunning 同口径，
        // 只用于把 CPU 配置整块置灰并说清原因 —— 写入侧另有守卫。
        bool XtuRunning = false,
        // AMD 平台：已标定机型（R16 Pro DP118）开放 EC 功耗配置；AmdLive 是 SMU 当前读回的
        // 限值 `{ok, stapm_w, slow_w, fast_w}`（2 秒缓存），界面用它当滑块起点与状态说明。
        bool AmdSupported = false, JsonObject? AmdLive = null, string? CpuPowerReason = null,
        bool CpuCanEdit = false,
        // 用户保存的 CPU 配置总开关偏好：AMD 电池供电暂停期间 CpuEnabled=false 但这里仍为 true，
        // 界面据此区分「供电暂停」与「总开关本来就是关的」。
        bool CpuRequested = false,
        // 「跟随系统模式」（presets.perf.follow_cpu_config）：切档时同步切到对应的 CPU 配置。
        // 默认关 —— 三套配置自 2026-11-29 起与档位脱钩，这个键是可选的联动。
        bool CpuFollow = false);

    /// <summary>
    /// 这台机器的**固件功耗墙**（机器级一对）。null = 档案没记、也还没观测到。
    ///
    /// ⚠️ 界面拿到 null 时不许自己填一组数（35/55/110 是各档实测功耗，不是墙）。
    ///    正确做法是"不动墙 + 把话说清"。
    /// </summary>
    public (int Pl1, int Pl2)? FirmwarePl()
        => UiBridge.Connected ? UiBridge.Call<(int Pl1, int Pl2)?>(nameof(FirmwarePl)) :
           _state?.FirmwarePl();

    /// <summary>
    /// CPU 功耗整块状态：真 PL1/PL2 + 六路电压（都走 PawnIO 的 IntelMSR 模块）。
    /// `PlAvailable=false` 表示 MSR 通道不在 —— 界面把整块置灰并说清原因。
    /// `TsRunning=true` 表示 ThrottleStop 正在跑：读值仍然是真的，但写入会被它覆盖
    /// （同时运行的兼容，不是依赖）。
    /// </summary>
    public CpuPowerInfo CpuPower()
    {
        if (UiBridge.Connected) return UiBridge.Call<CpuPowerInfo>(nameof(CpuPower));
        try
        {
            var n = _state?.CpuLimitState() ?? QControl.Hal.Sensors.PowerPlans.CpuLimitState();
            int? Int(string k) => n[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
            bool? Bool(string k) => n[k] is JsonValue v && v.TryGetValue<bool>(out var i) ? i : null;
            var info = new CpuPowerInfo(
                Bool("pl_available") == true, Int("pl1_w"), Int("pl2_w"),
                Bool("locked") == true,
                Bool("volt_available") == true,
                Int("core_offset_mv"), Int("cache_offset_mv"), Int("gt_offset_mv"),
                Int("gt_unslice_offset_mv"), Int("sa_offset_mv"), Int("e_cache_offset_mv"),
                n["tune_reason"] is JsonValue rv && rv.TryGetValue<string>(out var rs) ? rs : null,
                Bool("ts_running") == true,
                n["cpu_vendor"] is JsonValue gv && gv.TryGetValue<string>(out var gs) ? gs : null,
                Bool("pl1_enabled"), Bool("pl2_enabled"),
                Int("dptf_pl1_w"), Int("default_pl1_w"), Int("default_pl2_w"),
                n["active"] is JsonValue av2 && av2.TryGetValue<string>(out var ac2) ? ac2 : null,
                n["configs"] as JsonObject,
                Bool("cpu_enabled") ?? false,
                Int("mmio_pl2_w"),
                n["bios_offsets"] as JsonObject,
                Bool("xtu_running") == true,
                Bool("amd_supported") == true,
                n["amd_live"] as JsonObject,
                n["cpu_power_reason"] is JsonValue pr && pr.TryGetValue<string>(out var reason) ? reason : null,
                Bool("cpu_can_edit") == true,
                Bool("cpu_requested") == true,
                Bool("follow_cpu_config") == true);

            if (FakeAmd) return FakeAmdInfo(info);
            if (FakeIntel) return FakeIntelInfo(info);
            // 截图演练（--fake-xtu）：只改这份 DTO 的显示，不碰后端状态。
            return FakeXtuRunning is { } fake ? info with { XtuRunning = fake } : info;
        }
        catch
        {
            return new CpuPowerInfo(false, null, null, false, false,
                null, null, null, null, null, null, null, false, null);
        }
    }

    /// <summary>截图演练：AMD 已适配机型的三套配置与 SMU 读回值（只影响界面显示）。</summary>
    private static CpuPowerInfo FakeAmdInfo(CpuPowerInfo b)
    {
        static JsonObject Cfg(string name, int? spl, int? sppt, int? fppt, bool saved) => new()
        {
            ["name"] = name,
            ["spl_w"] = spl,
            ["sppt_w"] = sppt,
            ["fppt_w"] = fppt,
            ["saved"] = saved,
            ["summary"] = spl is { } s && sppt is { } p && fppt is { } f
                ? $"SPL {s} / sPPT {p} / fPPT {f} W"
                : Loc.T("固件默认"),
        };
        var configs = new JsonObject
        {
            ["c1"] = Cfg(Loc.T("配置 1"), 55, 65, 102, true),
            ["c2"] = Cfg(Loc.T("配置 2"), 45, 55, 75, true),
            ["c3"] = Cfg(Loc.T("配置 3"), null, null, null, false),
        };
        var live = new JsonObject { ["ok"] = true, ["stapm_w"] = 55.0, ["slow_w"] = 65.0, ["fast_w"] = 102.0 };
        return b with
        {
            PlAvailable = false, Pl1 = null, Pl2 = null, VoltAvailable = false,
            CoreMv = null, CacheMv = null, GtMv = null, GtUnsliceMv = null, SaMv = null, ECacheMv = null,
            TuneReason = null, TsRunning = false, XtuRunning = false, Vendor = "amd",
            ActiveConfig = "c1", Configs = configs, CpuEnabled = true,
            AmdSupported = true, AmdLive = live,
        };
    }

    /// <summary>截图演练：正常的 Intel 机型（就绪态、三套已保存配置）。</summary>
    private static CpuPowerInfo FakeIntelInfo(CpuPowerInfo b)
    {
        static JsonObject Cfg(string name, int pl1, int pl2) => new()
        {
            ["name"] = name,
            ["pl1_w"] = pl1,
            ["pl2_w"] = pl2,
            ["core_mv"] = -125,
            ["cache_mv"] = -125,
            ["e_cache_mv"] = -125,
            ["gt_mv"] = -24,
            ["gt_unslice_mv"] = -24,
            ["sa_mv"] = 0,
            ["saved"] = true,
            ["summary"] = Loc.T($"功耗墙 {pl1} / {pl2} W"),
        };
        var configs = new JsonObject
        {
            ["c1"] = Cfg(Loc.T("配置 1"), 110, 157),
            ["c2"] = Cfg(Loc.T("配置 2"), 55, 157),
            ["c3"] = Cfg(Loc.T("配置 3"), 35, 157),
        };
        return b with
        {
            PlAvailable = true, Pl1 = 110, Pl2 = 157, Locked = false,
            VoltAvailable = true, CoreMv = -125, CacheMv = -125, GtMv = -24, GtUnsliceMv = -24,
            SaMv = 0, ECacheMv = -125, TuneReason = null, TsRunning = false, XtuRunning = false,
            Vendor = "intel", Pl1Enabled = true, Pl2Enabled = true, DptfPl1 = 110,
            DefaultPl1 = 110, DefaultPl2 = 157, ActiveConfig = "c1", Configs = configs,
            CpuEnabled = true, MmioPl2 = 157, BiosOffsets = null,
            AmdSupported = false, AmdLive = null,
        };
    }

    /// <summary>
    /// 丢掉 MSR / MCHBAR 的模块缓存再重读（界面「重读通道」用）。
    /// 驱动重装 / 睡眠唤醒后句柄失效时，不重启程序也能恢复。
    /// </summary>
    public CpuPowerInfo RecoverCpuChannel()
    {
        if (UiBridge.Connected) return UiBridge.Call<CpuPowerInfo>(nameof(RecoverCpuChannel));
        QControl.Hal.Msr.MsrAccess.Reset();
        QControl.Hal.Msr.MchBarPowerLimit.Reset();
        _state?.ResetAmdLiveCache();
        return CpuPower();
    }

    /// <summary>`GET /api/gpu/oc`：超频能力（当前偏移 + 驱动允许范围）+ 实时状态 + 边界表。</summary>
    public GpuOcStateDto? GpuOc()
        => UiBridge.Connected ? UiBridge.Call<GpuOcStateDto?>(nameof(GpuOc)) :
           Read<GpuOcStateDto>(() => _state!.GpuOcState());

    /// <summary>
    /// `GET /api/app/settings`：设置页那几个开关的真源。
    /// ⚠️ 会去查计划任务（`Autostart.IsOn()`），属于慢读 —— 调用方放 Task.Run 里。
    /// </summary>
    public AppSettingsDto? Settings()
        => UiBridge.Connected ? UiBridge.Call<AppSettingsDto?>(nameof(Settings)) :
           Read<AppSettingsDto>(() => _state!.AppSettings());

    /// <summary>`GET /api/vendor/state`：原厂进程 / 登录自启 / OSD 服务现状（要枚举进程，同样慢读）。</summary>
    public VendorStateDto? Vendor()
        => UiBridge.Connected ? UiBridge.Call<VendorStateDto?>(nameof(Vendor)) :
           Read<VendorStateDto>(() => _state!.VendorState());

    /// <summary>
    /// `GET /api/hardware`：硬件档案（8 组静态信息，开机采一次缓存）。
    /// ⚠️ **第一次调用会真起后台采集**（八组 WMI 并行，实测 ~120 ms，期间回 busy:true）。
    ///    尚未采集完时由硬件页隔 250 ms 再拉一次。
    /// </summary>
    public HardwareDto? Hardware()
        => UiBridge.Connected ? UiBridge.Call<HardwareDto?>(nameof(Hardware)) :
           Read<HardwareDto>(() => _state!.HardwareInfo());

    /// <summary>
    /// 本机综合模具厂判定（整机厂 + 显卡 ODM）。**不触发八组硬件档案预热**，关于页用。
    /// 读不到给 Unknown，不抛给界面。
    /// </summary>
    internal sealed record ProfileIdentity(string? Vendor,string? Product,string? Mold);
    internal ProfileIdentity ReadProfileIdentity() => UiBridge.Connected
        ? UiBridge.Call<ProfileIdentity>(nameof(ReadProfileIdentity))
        : new(_state?.SystemVendor,_state?.SystemProduct,_state?.Current.Mold);

    public QControl.Core.Devices.MachineOdmInfo Odm()
        => UiBridge.Connected ? UiBridge.Call<QControl.Core.Devices.MachineOdmInfo>(nameof(Odm)) :
           _state?.CachedOdm() ?? new QControl.Core.Devices.MachineOdmInfo(null, QControl.Core.Devices.OdmVerdict.Unknown);

    /// <summary>
    /// `GET /api/app/about`：「关于」页要的一次性信息 —— 版本 / 运行环境 / 机型 / 端口 /
    /// 启动时间 / 已运行秒数 + 日志现状与最后 24 行 + 区间记录现状。
    /// </summary>
    public AboutDto? About()
        => UiBridge.Connected ? UiBridge.Call<AboutDto?>(nameof(About)) :
           Read<AboutDto>(() => _state!.About());

    /// <summary>`GET /api/app/log/usage`：日志目录占用明细（清理按钮旁边那份）。</summary>
    public LogUsageDto? LogUsage()
        => UiBridge.Connected ? UiBridge.Call<LogUsageDto?>(nameof(LogUsage)) :
           Read<LogUsageDto>(() => _state!.LogUsage());

    /// <summary>
    /// `GET /api/guard`：硬件防护的能力检测 / 活动告警 / 策略 / 统计。
    /// 每次调用都是新造的一份 JsonObject（后端只读快照），直接给界面画。
    /// </summary>
    public JsonObject? Guard()
        => UiBridge.Connected ? UiBridge.Call<JsonObject?>(nameof(Guard)) :
           _state?.GuardState();

    /// <summary>
    /// 本次开机因崩溃自动关闭超频 / 降压的说明；null = 没有降级。
    ///
    /// ⚠️ 纯内存读取（不碰 NVML / EC），可以在每秒 tick 里调 —— 见面窗口进场时弹一次提示。
    /// 为什么要弹：开关被自动关掉后，用户只看到它变灰，会以为"设置丢了"；
    /// 告警虽然记在关于页，但没人会主动去翻。
    /// </summary>
    public string? CrashDemoteNote
        => UiBridge.Connected ? UiBridge.Call<string?>(nameof(CrashDemoteNote)) :
           _state?.CrashDemoteNote;

    /// <summary>
    /// 上一次运行是否卡到"停止自救"了（空 = 正常）。进场弹一次，见
    /// <see cref="AppState.SelfHealNote"/>。
    ///
    /// 为什么单列一条：连续卡死说明还有没修掉的缺陷，而"停手"这个决定本身必须在界面上
    /// 说得出来 —— 只写日志等于没告诉用户，他既不知道出过事，也不知道该反馈什么。
    /// ⚠️ 纯内存（AppState 侧算一次并缓存），可以在每秒 tick 里调。
    /// </summary>
    public string SelfHealNote
        => UiBridge.Connected ? UiBridge.Call<string>(nameof(SelfHealNote)) :
           _state?.SelfHealNote ?? "";

    /// <summary>
    /// 区间记录的现状（手动 / 自动那两格）—— 关于页在**可见时每 2 秒**对齐一次。
    ///
    /// 为什么需要：自动档什么时候开一段、什么时候收，都不是用户点的；页面只在切进来时
    /// 拉一次 `about`，不轮询的话两格会一直停在那一帧（自动段早就收了，界面还写着"记录中"）。
    /// ⚠️ 没有对应的 HTTP GET（见 `AppState.CaptureState`）：后端读一个锁内快照，
    ///    几微秒、不碰文件、不碰 EC —— 别为了它去开一条路由。
    /// </summary>
    public AboutCaptureDto? Capture()
        => UiBridge.Connected ? UiBridge.Call<AboutCaptureDto?>(nameof(Capture)) :
           Read<AboutCaptureDto>(() => _state!.CaptureState());

    /// <summary>
    /// `GET /api/app/update`：检查更新的内存状态（当前版本 / 有没有新版 / 上次检查 / 失败原因）。
    ///
    /// ⚠️ 只读内存，**不发网络请求** —— 检查期间的轮询会每 500 ms 调它一次，
    ///    这条路必须是"拼一个 JsonObject"这么便宜。真正的查询在 POST 里跑。
    /// </summary>
    public UpdateDto? Update()
        => UiBridge.Connected ? UiBridge.Call<UpdateDto?>(nameof(Update)) :
           Read<UpdateDto>(() => _state!.UpdateState());

    /// <summary>截图专用：假装已有几条自动化规则（与 <see cref="FakeVendorPresence"/> 同一套口子）。</summary>
    internal static AutomationDto? FakeAutomation;

    /// <summary>
    /// `GET /api/automation`：自动化规则配置 + 运行态（正在生效的规则 / 上次事件 / 上次错误）。
    /// 纯内存读取，不碰硬件；写配置走 <see cref="UiActions.Post"/>（POST /api/automation）。
    /// </summary>
    public AutomationDto? Automation()
        => UiBridge.Connected ? UiBridge.Call<AutomationDto?>(nameof(Automation)) :
           FakeAutomation ?? Read<AutomationDto>(() => _state!.AutomationState());

    private T? Read<T>(Func<JsonObject> source) where T : class
    {
        if (_state is null) return null;
        try
        {
            return source().Deserialize<T>(ApiResponse.JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    // ---------------------------------------------------------------- 配置读口
    // 只读（presets.*）；写配置走 UiActions → PostHandlers。

    /// <summary>某档的 Windows 电源计划绑定值（model.json 的 presets.perf.modes[档].plan）：GUID 或旧版计划名。</summary>
    public string? PerfPlan(string modeKey)
        => UiBridge.Connected ? UiBridge.Call<string?>(nameof(PerfPlan), modeKey) :
           _state?.Model.Get("perf", "modes", modeKey, "plan") is JsonValue v && v.TryGetValue<string>(out var s)
            ? s : null;

    /// <summary>
    /// 显卡模式的名字（model.json 的 presets.gfx.modes[码]）。
    /// 三档语义已实测标定，配置缺失时有兜底 —— 不会露出空字符串。
    /// </summary>
    public string GfxName(long code)
        => UiBridge.Connected ? UiBridge.Call<string>(nameof(GfxName), code) :
           _state?.Model.Get("gfx", "modes", code.ToString(System.Globalization.CultureInfo.InvariantCulture), "name")
               is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0
            ? s
            : code switch { 1 => Loc.T("混合输出"), 2 => Loc.T("独显直连"), 3 => Loc.T("集显输出"), _ => Loc.T("未知(") + code + ")" };

    /// <summary>显卡模式的说明（只进悬停提示）。</summary>
    public string? GfxDesc(long code)
        => UiBridge.Connected ? UiBridge.Call<string?>(nameof(GfxDesc), code) :
           _state?.Model.Get("gfx", "modes", code.ToString(System.Globalization.CultureInfo.InvariantCulture), "desc")
               is JsonValue v && v.TryGetValue<string>(out var s) && s.Length > 0
            ? s : null;

    /// <summary>
    /// 写操作的唯一入口（转发给 <see cref="UiActions"/>：同一份守卫、同一份副作用）。
    /// 页面里**不要**自己去拿 AppState 直调 EC —— 那样会绕过 arm / 总闸 / verified。
    /// </summary>
    public ActResult Post(string path, JsonObject? body = null, bool quiet = false)
        => UiBridge.Connected ? UiBridge.Call<ActResult>(nameof(Post), path, body, quiet) :
           UiActions.Post(_state, path, body, quiet);

    /// <summary>
    /// 启动默认页（`presets.ui.start_page`）。没写过就走默认页。
    /// </summary>
    public string? SavedStartPage
        => UiBridge.Connected ? UiBridge.Call<string?>(nameof(SavedStartPage)) :
           _state?.Model.Get("ui", "start_page") is JsonValue v
           && v.TryGetValue<string>(out var s) && s.Length > 0
            ? s
            : null;

    /// <summary>
    /// 拔掉适配器时自动切办公模式（`presets.perf.auto_office_on_battery`）。
    /// **缺省为开** —— 原厂控制中心就是这个行为，与 `presets.default.json` 里那份默认值一致
    /// （用户关掉后落盘 false，之后都以配置为准）。
    /// </summary>
    public bool AutoOfficeOnBattery
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(AutoOfficeOnBattery)) :
           _state?.Model.Get("perf", "auto_office_on_battery") is JsonNode n
            ? QControl.Core.Devices.Device.Truthy(n)
            : true;

    /// <summary>
    /// 切系统模式时同步切换电源计划（`presets.perf.follow_power_plan`）。
    /// **缺省为开** —— 与 `presets.default.json` 一致；关掉 = 隔离：切模式只改性能档，
    /// 不再动 Windows 电源计划（手动点下面的计划照常）。
    /// </summary>
    public bool FollowPowerPlan
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(FollowPowerPlan)) :
           _state?.Model.Get("perf", "follow_power_plan") is JsonNode n
            ? QControl.Core.Devices.Device.Truthy(n)
            : true;

    /// <summary>
    /// 切系统模式时同步切换 CPU 配置（`presets.perf.follow_cpu_config`）。
    /// **缺省为关** —— 三套配置与档位脱钩是 2026-11-29 定的行为，联动只是可选项；
    /// 开着时映射为 配置 1/2/3 = 狂暴/游戏/办公。
    /// </summary>
    public bool FollowCpuConfig
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(FollowCpuConfig)) :
           _state?.Model.Get("perf", "follow_cpu_config") is JsonNode n
            ? QControl.Core.Devices.Device.Truthy(n)
            : false;

    /// <summary>
    /// 读一个数字节点。⚠️ 不能靠 `TryGetValue&lt;double&gt;`：配置里的值可能是
    /// 解析来的（JsonElement）也可能是我们 `JsonValue.Create(int)` 写回去的（强类型 int），
    /// 两者不互通 —— 走 <see cref="JsonNumbers.Of"/>（按装箱类型逐个试，不分配字符串）。
    /// </summary>
    private static double? NumOf(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number)
            return null;
        return JsonNumbers.Of(v);
    }

    /// <summary>
    /// 硬件页「进阶行」的展开态（`presets.ui.hw_adv_open`）。
    /// 没写过就是 false（= 默认折叠）。
    /// </summary>
    public bool HwAdvOpen
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(HwAdvOpen)) :
           _state?.Model.Get("ui", "hw_adv_open") is JsonValue v
           && v.TryGetValue<bool>(out var b) && b;

    /// <summary>
    /// 已保存的背光（`presets.backlight`）：**按 EC 地址**取各分区颜色（顺序 = 配置里的 zones 顺序），
    /// 外加灯效码。读取顺序：
    ///   · 优先 `zones`（新结构），按 addr 找、不按下标（presets 里的顺序是历史遗留）；
    ///   · 没有 zones 才退回老的单色 `rgb`（所有分区同色）；
    ///   · 都读不到 ⇒ 白色（EC 上电默认也是白）。
    /// ⚠️ 只读配置、不读 EC：档位（level）走每秒快照的 `ec.backlight_level`，
    ///    颜色 EC 根本读不回来（只能靠 presets 记着），所以这两条来源不能混。
    /// ⚠️ 所有数字一律走 <see cref="NumOf"/>（**不许** `TryGetValue&lt;long/double&gt;`）：
    ///    `PostHandlers.EcBacklight` 落盘时是用 `JsonValue.Create(int)` 重建 zones 的，
    ///    所以本进程写过一次颜色以后，`presets.backlight` 里就是**强类型 int**，
    ///    而 `TryGetValue` 不跨数值类型转换 —— addr 读成 -1、rgb 读成 null，
    ///    表现是"改完颜色关窗再打开，背光页三区全白、灯效回默认"（2026-11-07 修）。
    ///    从磁盘读回来的那份是 JsonElement，转得动，所以只有**同一进程内**才复现。
    /// </summary>
    public BacklightPreset SavedBacklight()
    {
        if (UiBridge.Connected) return UiBridge.Call<BacklightPreset>(nameof(SavedBacklight));
        var addrs = KbZoneAddrs;
        var zones = addrs.Select(_ => new[] { 255, 255, 255 }).ToArray();
        long? effect = null;
        var sync = false;

        var model = _state?.Model;
        if (model is null) return new BacklightPreset(zones, null, false);
        int[]? logo;
        int[]? tail;
        long? logoEff;
        long? tailEff;
        long? logoLevel;
        long? tailLevel;
        bool syncLights;
        bool syncAll;
        bool power;
        try
        {
            // ⚠️ 整段读配置都要持 SyncRoot：后台重放线程（ApplyBacklightForMode /
            //    ObserveBacklightLevel）会在同一棵 presets 树上改 zones / light，
            //    无锁枚举 JsonArray 会撞上 "Collection was modified" —— 被 catch 吞掉后
            //    返回全白配色，背光页当场闪一下白。
            lock (model.SyncRoot)
            {
                // 分区联动：缺省 false（配置里还没这个键就是老行为 —— 各区独立）
                sync = SyncOn(model);

                if (model.Get("backlight", "zones") is JsonArray arr && arr.Count > 0)
                {
                    foreach (var zone in arr)
                    {
                        if (zone is not JsonObject zo) continue;
                        // ⚠️ 必须转成 int 再查表：`Array.IndexOf(int[], long)` 会落到
                        //    `IndexOf(Array, object)` 那个重载上，装箱后 int 5 ≠ long 5 ⇒ 永远找不到，
                        //    于是全部分区都被当成"读不到"退回白色（第一版就是这个症状）。
                        // ⚠️ 取值走 NumOf：本进程写回的 addr 是强类型 int，`TryGetValue<long>` 读不出来
                        //    （会静默 -1 ⇒ 每个分区都跳过）。
                        var addr = NumOf(zo["addr"]) is { } a ? (int)Math.Round(a) : -1;
                        var slot = Array.IndexOf(addrs, addr);
                        if (slot < 0) continue;
                        if (Rgb3(zo["rgb"]) is { } rgb) zones[slot] = rgb;
                    }
                }
                else if (Rgb3(model.Get("backlight", "rgb")) is { } single)
                {
                    // 老结构（单色）⇒ 所有分区同色
                    for (var i = 0; i < zones.Length; i++) zones[i] = single;
                }

                // effect 同理：`JsonValue.Create(int)` 写回去的是强类型 int，`TryGetValue<long>` 读不出
                if (NumOf(model.Get("backlight", "effect")) is { } eff) effect = (long)Math.Round(eff);

                logo = Rgb3(model.Get("backlight", "logo"));
                tail = Rgb3(model.Get("backlight", "tail"));
                // 每颗灯自己的灯效（null = 没单独设过，跟键盘那一档）
                logoEff = NumOf(model.Get("backlight", "logo_effect")) is { } le ? (long)Math.Round(le) : (long?)null;
                tailEff = NumOf(model.Get("backlight", "tail_effect")) is { } te ? (long)Math.Round(te) : (long?)null;
                // 每颗灯自己的亮度档（null = 没单独设过，跟键盘那一档）；没颜色那一路的残留键不算数
                logoLevel = logo is null ? null
                    : NumOf(model.Get("backlight", "logo_level")) is { } ll ? (long)Math.Round(ll) : (long?)null;
                tailLevel = tail is null ? null
                    : NumOf(model.Get("backlight", "tail_level")) is { } tl ? (long)Math.Round(tl) : (long?)null;
                syncLights = SyncLightsOn(model);
                syncAll = SyncAllOn(model);
                power = PowerOn(model);
            }
        }
        catch
        {
            // 配置读坏了不该让整页白屏：退回白色 + 默认灯效
            logo = null;
            tail = null;
            logoEff = null;
            tailEff = null;
            logoLevel = null;
            tailLevel = null;
            syncLights = false;
            syncAll = false;
            power = true;
        }

        return new BacklightPreset(zones, effect, sync, logo, tail, null, logoEff, tailEff,
                                   syncLights, syncAll, power, logoLevel, tailLevel);
    }

    // 页面创建、重载或切换档案时一次取齐。预览和鼠标移动只用本地数据。
    internal sealed record LightingSnapshot(int[] Zones, IReadOnlyDictionary<string,int> Extras,
        IReadOnlyList<int> Effects, bool BrightnessOnly, bool Writable, bool Trusted, bool HasModes,
        bool Custom, string? Current, string Editing, BacklightPreset Preset,
        bool OwnTimer, int Minutes, bool OnLock);

    internal LightingSnapshot Lighting(string? editing)
    {
        if (UiBridge.Connected) return UiBridge.Call<LightingSnapshot>(nameof(Lighting), editing);
        var custom = BacklightCustomOverride;
        var current = PerfModeKey;
        var key = BacklightModes.Key(editing) ??
            (custom ? "custom" : BacklightModes.Key(current) ?? BacklightModes.Keys[0]);
        var timer = ModeAutoOff(key);
        return new(KbZoneAddrs,ExtraLightAddrs,EffectCodes,BacklightBrightnessOnly,BacklightWritable,
            MachineTrusted,HasPerfModes,custom,current,key,SavedModeProfile(key) ?? SavedBacklight(),
            timer.Own,timer.Minutes,timer.OnLock);
    }

    /// <summary>
    /// 当前系统模式键（`office` / `game` / `beast`，读不到为 null）。
    /// 背光页据此标出"现在系统在哪一档"，与 <see cref="SavedModeProfile"/> 配合。
    /// </summary>
    public string? PerfModeKey
        => UiBridge.Connected ? UiBridge.Call<string?>(nameof(PerfModeKey)) :
           _state?.CurrentPerfKey();

    /// <summary>第四套灯效的「自定义接管」总闸（`presets.backlight.custom_override`）。</summary>
    public bool BacklightCustomOverride
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(BacklightCustomOverride)) :
           _state?.Model.Get("backlight", "custom_override") is JsonNode o
           && QControl.Core.Devices.Device.Truthy(o);

    /// <summary>键盘之外的独立灯珠（name → EC 地址）；空表 = 这台机器没有，界面不摆控件。</summary>
    public IReadOnlyDictionary<string, int> ExtraLightAddrs
        => UiBridge.Connected ? UiBridge.Call<IReadOnlyDictionary<string, int>>(nameof(ExtraLightAddrs)) :
           _state?.Current.ExtraLightAddrs ?? new Dictionary<string, int>();

    /// <summary>
    /// 键盘是不是**只有亮度、没有分区彩色**（机型档案 `ec.backlight_mode: "brightness"`）。
    /// 为 true 时背光页不画分区 tab / 键盘图，色盘只对 Logo / 尾灯生效。
    /// </summary>
    public bool BacklightBrightnessOnly
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(BacklightBrightnessOnly)) :
           _state?.Current.BacklightBrightnessOnly == true;

    /// <summary>
    /// 这台机器的键盘背光**不归我们写**（档案 `ec.backlight_mode: "none"`，现场机型：隐星 G15）。
    /// 为 false 时背光页整块置灰并挂一句说明 —— 摆了控件却点不动比不摆更糟。
    /// </summary>
    public bool BacklightWritable
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(BacklightWritable)) :
           _state?.Current.BacklightWritable != false;


    /// <summary>
    /// 界面该摆哪几种灯效（机型档案 `ec.kb_effects`，缺省 = 原厂四码）。
    /// 本机没有的灯效一个都不摆 —— 摆出来点了没反应比不摆更糟。
    /// </summary>
    public IReadOnlyList<int> EffectCodes
        => UiBridge.Connected ? UiBridge.Call<IReadOnlyList<int>>(nameof(EffectCodes)) :
           _state?.Current.KbEffects ?? [1, 3, 6, 7];

    /// <summary>
    /// 本机有没有系统性能档（`caps.perf_modes` 非空）。
    /// 没有就**不摆**背光页底部那排「办公 / 游戏 / 狂暴」按钮 —— 那排是"每档各一套配色"的
    /// 编辑目标，机器连系统档都没有的时候摆出来只会让人以为有。
    /// </summary>
    public bool HasPerfModes
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(HasPerfModes)) :
           _state?.Current.Caps()["perf_modes"] is JsonArray arr && arr.Count > 0;

    /// <summary>
    /// 某一档的灯效档案（`presets.perf.modes[档].light`，含第四套 custom）。**没有就返回 null** ——
    /// 调用方要退回"当前生效的那套"，而不是自己编一套（见 BacklightModes 的规矩②）。
    /// </summary>
    public BacklightPreset? SavedModeProfile(string? mode)
    {
        if (UiBridge.Connected) return UiBridge.Call<BacklightPreset?>(nameof(SavedModeProfile), mode);
        var model = _state?.Model;
        if (model is null || _state is null) return null;

        // 先取 Current（AppState 锁）再进配置锁 —— 不持配置锁去碰 Current（ABBA 铁律）
        var maxZones = QControl.Core.Devices.BacklightZones.Sanitize(_state.Current.KbZones);
        var addrs = KbZoneAddrs;
        BacklightProfile? profile;
        bool sync;
        bool syncLights;
        bool syncAll;
        bool power;
        lock (model.SyncRoot)
        {
            // 后台重放线程会改同一棵 presets 树（见 SavedBacklight 的说明）
            profile = QControl.Core.Devices.BacklightModes.ForMode(model.Presets, mode, maxZones);
            sync = SyncOn(model);
            syncLights = SyncLightsOn(model);
            syncAll = SyncAllOn(model);
            power = PowerOn(model);
        }
        if (profile is null) return null;

        var zones = addrs.Select(_ => new[] { 255, 255, 255 }).ToArray();
        foreach (var (addr, rgb) in profile.Zones)
        {
            var slot = Array.IndexOf(addrs, addr);
            if (slot >= 0) zones[slot] = rgb;
        }
        return new BacklightPreset(zones, profile.Effect, sync, profile.Logo, profile.Tail,
                                   profile.Level, profile.LogoEffect, profile.TailEffect,
                                   syncLights, syncAll, power, profile.LogoLevel, profile.TailLevel);
    }

    /// <summary>
    /// 某一档的自动熄灭策略（`perf.modes[档].light` 的 `auto_off_min` / `auto_off_on_lock`）。
    ///
    /// `Own = false` ⇒ 这一档**还没单独设过**，策略是**不自动熄灭**（0 / false）。
    /// 默认不熄是硬规矩：这是"会替你动硬件"的功能，没设过就不许自己灭
    /// （2026-11-19 用户定）—— 也不拿全局 `presets.light` 顶。
    /// </summary>
    public (bool Own, int Minutes, bool OnLock) ModeAutoOff(string? mode)
    {
        if (UiBridge.Connected) return UiBridge.Call<(bool Own, int Minutes, bool OnLock)>(nameof(ModeAutoOff), mode);
        var model = _state?.Model;
        if (model is not null)
        {
            // 后台重放线程会改同一棵 presets 树（见 SavedBacklight 的说明）
            lock (model.SyncRoot)
            {
                if (QControl.Core.Devices.BacklightModes.AutoOffOf(model.Presets, mode) is { } own)
                    return (true, own.Minutes, own.OnLock);
            }
        }

        return (false, 0, false);
    }

    /// <summary>分区联动（`presets.backlight.sync`）：缺省 false = 各区独立。</summary>
    private static bool SyncOn(QControl.Core.Model.ModelStore model)
        => model.Get("backlight", "sync") is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;

    /// <summary>
    /// 灯珠联动（Logo / 尾灯同色，`presets.backlight.sync_lights`）。
    ///
    /// 与键盘的「分区联动」**分开两个键**：键盘有流光溢彩、灯珠没有，两条灯路的联动语义
    /// 本来就不一样 —— 一个开关同时管两者，会出现"键盘转彩、Logo 被拖成单色"这种怪状态。
    /// </summary>
    private static bool SyncLightsOn(QControl.Core.Model.ModelStore model)
        => model.Get("backlight", "sync_lights") is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;

    /// <summary>
    /// 神光同步全同步总开关（`presets.backlight.sync_all`）：开启后键盘分区、Logo 灯与尾灯
    /// 全部同色；与分区联动 / 灯珠联动并存，缺省 false。
    /// </summary>
    private static bool SyncAllOn(QControl.Core.Model.ModelStore model)
        => model.Get("backlight", "sync_all") is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;

    /// <summary>灯光总开关（`presets.backlight.enabled`）：缺键视为开；false 时 EC 写入被锁定为灯效码 0。</summary>
    private static bool PowerOn(QControl.Core.Model.ModelStore model)
        => !(model.Get("backlight", "enabled") is JsonValue ev && ev.TryGetValue<bool>(out var on) && !on);

    /// <summary>
    /// 界面 tab 顺序对应的 EC 地址，**数量 = 配置里的分区数**（1~N，不再固定三区）。
    ///
    /// 以前是写死的 `[5,4,3]`（本机 NL5），后来按配置读但要正好 3 条 —— 于是单区 / 双区 /
    /// 四区键盘的机型永远拿不到自己的地址，背光页也被 `caps.kb_zones` 关着。
    /// 现在按 `presets.backlight.zones` 的实际条目顺序给（引导适配按地址降序写进来的），
    /// 没有可用配置时才回落到 NL5 的 5/4/3。
    /// </summary>
    public int[] KbZoneAddrs
    {
        get
        {
            if (UiBridge.Connected) return UiBridge.Call<int[]>(nameof(KbZoneAddrs));
            // 已知没有键盘分区的机型（ZERO NLZE：只有亮度）⇒ 一个分区都不摆。
            // 背光不接管的机型（`backlight_mode: none`，例：隐星 G15）同样一个都不摆 ——
            // 它们的配置里可能还留着上一份档案（NL5 家族）的 A/B/C 三区。
            // ⚠️ 这一条必须排在最前：下面在"配置里没有可用条目"时会退回 NL5 的 5/4/3，
            //    对这类机器等于凭空画三条不存在的分区。
            if (BacklightBrightnessOnly || !BacklightWritable) return [];

            int[] fallback = [5, 4, 3];
            try
            {
                var model = _state?.Model;
                if (model is null) return fallback;
                // 先取 Current 再进配置锁（ABBA 铁律），之后整段读配置都在锁内
                var maxZones = BacklightZones.Sanitize(_state!.Current.KbZones);
                lock (model.SyncRoot)
                {
                    if (model.Get("backlight", "zones") is JsonArray arr && arr.Count > 0)
                    {
                        // ⚠️ 必须先按机型声明的分区数裁一刀（见 BacklightZones.Limit）：
                        //    配置里的表可能被探针试色撑大过（本机 5/4/3 曾涨成 5 条，页面上就是 A~E 五个 tab、
                        //    键盘按五等分画）。`caps.kb_zones` 说几个分区，界面上就只摆几个。
                        //    Sanitize 再兜一层：五分区键盘世上不存在，声明超过 4 一律按三区处理。
                        var (kept, _) = BacklightZones.Limit(arr, maxZones);
                        var addrs = new List<int>(kept.Count);
                        foreach (var z in kept)
                        {
                            if (z is not JsonObject zo) continue;
                            if (NumOf(zo["addr"]) is { } a) addrs.Add((int)Math.Round(a));
                        }
                        if (addrs.Count > 0) return addrs.ToArray();
                    }
                }
            }
            catch
            {
                // 配置被手改坏：按默认三地址走，不让灯效页整页打不开
            }
            return fallback;
        }
    }

    /// <summary>
    /// 取 `[r, g, b]` 三项（0~255）。⚠️ 数值走 <see cref="NumOf"/>，别用 `TryGetValue&lt;double&gt;`：
    /// 本进程写回的 rgb 是强类型 int，读不出来就会让全部分区一起退回白色。
    /// </summary>
    private static int[]? Rgb3(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count != 3) return null;
        var rgb = new int[3];
        for (var i = 0; i < 3; i++)
        {
            if (NumOf(arr[i]) is not { } d) return null;
            rgb[i] = Math.Clamp((int)Math.Round(d), 0, 255);
        }
        return rgb;
    }

    /// <summary>
    /// 现在是否**真的**在拦 Win 键（钩子装着，不是"用户点过开"）。
    ///
    /// 为什么不自己记一个布尔：钩子可能安装失败（被安全软件挡住等），那时用户点过、
    /// 按钮亮了，实际一个键都没拦住 —— 开关必须画成假的那一边，否则用户按了 Win 键
    /// 弹出开始菜单，界面却说"已锁定"。另外这个状态**不跨重启**（开机一律是关的）。
    /// 没有对应的 HTTP GET（同 `CaptureState` / `SavedStartPage`），后端读一个布尔值。
    /// </summary>
    public bool WinKeyLocked
        => UiBridge.Connected ? UiBridge.Call<bool>(nameof(WinKeyLocked)) :
           _state?.WinKeyLocked ?? false;

    // 与摄像头写操作共用后端进程和设备枚举权限。未发现设备时不能显示为已关闭。
    internal bool? CameraEnabled
    {
        get
        {
            if (UiBridge.Connected) return UiBridge.Call<bool?>(nameof(CameraEnabled));
            if (_state is null) return null;
            var camera = QControl.Hal.Sys.CameraSwitch.State();
            return camera["ok"]?.GetValue<bool>() == true && camera["found"]?.GetValue<int>() > 0
                ? camera["on"]?.GetValue<bool>() : null;
        }
    }

    internal sealed record ShortcutSnapshot(bool WinLocked, bool? FnLocked, int CameraRevision);

    // 纯内存，一次调用拿到按键状态。设备枚举仅在相机变更或低频校准时进行。
    internal ShortcutSnapshot ShortcutState() => UiBridge.Connected
        ? UiBridge.Call<ShortcutSnapshot>(nameof(ShortcutState))
        : new(WinKeyLocked, _state?.FnLocked, QControl.Hal.Sys.CameraSwitch.Revision);

    internal ActResult ToggleCamera()
    {
        if (UiBridge.Connected) return UiBridge.Call<ActResult>(nameof(ToggleCamera));
        if (_state == null) return ActResult.Fail(Loc.T("后端未连接"));
        var result = QControl.Hal.Sys.CameraSwitch.Toggle();
        return new(result["ok"]?.GetValue<bool>() == true, result["error"]?.GetValue<string>(), result);
    }

    /// <summary>
    /// model.json 解析失败的原因（null = 正常）。失败时后端保住上一份配置、拒绝写盘，
    /// 界面必须**明说**（卡头写「model.json 解析失败」），不能让用户以为保存没生效。
    /// </summary>
    public string? ModelLoadError
        => UiBridge.Connected ? UiBridge.Call<string?>(nameof(ModelLoadError)) :
           _state?.Model.LoadError;

    /// <summary>已保存的主题模式（dark / light / auto）。读不到按 dark。</summary>
    public string SavedTheme
    {
        get
        {
            if (UiBridge.Connected) return UiBridge.Call<string>(nameof(SavedTheme));
            try
            {
                return _state?.Model.Get("ui", "theme") is JsonValue v && v.TryGetValue<string>(out var s)
                    ? s
                    : "dark";
            }
            catch
            {
                return "dark";
            }
        }
    }

    /// <summary>主题写回 presets.ui.theme（唯一入口，别处别直接写这个键）。</summary>
    public void SaveTheme(string token)
    {
        if (UiBridge.Connected) { UiBridge.Call<bool>(nameof(SaveTheme), token); return; }
        try
        {
            _state?.SetAppSettings(new JsonObject { ["theme"] = token });
        }
        catch
        {
            // 存偏好失败不影响本次显示（下次启动回到旧模式而已），不打扰用户
        }
    }
}
