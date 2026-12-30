using System.Text.Json.Nodes;
using QControl.Core.Model;
using QControl.Core.Localization;

namespace QControl.Core.FanCurve;

/// <summary>总览和系统页的即时读数，不携带曲线、档位表或配置节点。</summary>
public sealed record FanReadings(bool Running, bool Enabled, string Mode, bool EcHurricane,
    int? AppliedDutyCpu, int? AppliedDutyGpu, int? AppliedDutySys, bool Protecting,
    int MinDuty, double Hysteresis, int TempWall, double MinInterval);

/// <summary>独立的只读用途快照。点列已经过配置解析与排序，不持有模型树的引用。</summary>
public sealed record FanCurveSnapshot(JsonObject Fields,
    List<CurvePoint> Cpu, List<CurvePoint> Gpu, List<CurvePoint> Sys,
    Dictionary<string, List<CurvePoint>> ModesCpu, Dictionary<string, List<CurvePoint>> ModesGpu,
    Dictionary<string, List<CurvePoint>> ModesSys);

/// <summary>
/// 自动风扇曲线引擎：按曲线算占空比、带迟滞与最小写入间隔。
///
/// 这一段是**整台机器的散热安全阀**，所以迁移原则是"逐行照搬，不重构"：
/// 迟滞、最小写入间隔、温度合理性校验、温度墙、连续失败自停，每一条都对应
/// 一次真实事故（见各方法注释里的日期）。
///
/// 与早先实现的唯一结构性差异：硬件访问走 <see cref="IFanHardware"/>，
/// 时间走 <see cref="TimeProvider"/> 风格的注入函数 —— 于是整个循环可以用
/// 假时钟 + 假硬件在毫秒内跑完 150 轮，不需要真机。
///
/// ⚠️ **2026-10-23 起曲线按原厂拆成 CPU / GPU 两条**（反编译
/// `ControlCenterDaemon.exe::MonitorAndControlFan` 实证，见 docs/PROTOCOL.md §7.3）：
///   · CPU 风扇（UFA1）听 CPU 曲线@CPU 温度，GPU 风扇（UFA2）听 GPU 曲线@GPU 温度；
///   · 老配置里的单条 `curve` 迁移时**同时**填进 cpu/gpu 两路，行为与早先实现一致；
///   · `source`（cpu/gpu/max）字段从此**只读不参与控制** —— 原厂没有这个概念，
///     保留它只会让用户以为还能"只听一边"。
/// </summary>
public sealed partial class FanCurveEngine : IDisposable
{
    /// <summary>曲线可绑定的系统模式键（与 `presets.perf.modes` 一致）。</summary>
    public static readonly string[] ModeKeys = ["office", "game", "beast"];

    /// <summary>连续异常这么多轮就自停（每轮约 1 s ⇒ 半分钟）。</summary>
    public const int FailHaltRounds = 30;

    /// <summary>
    /// 连续这么多秒没有任何有效温度读数时，主动把风扇交回 EC 固件并停写。
    /// 否则曲线线程继续"运行中"，EC 却仍钉在最后一次 UFA 目标上，无法随固件内部温度保护升速。
    /// </summary>
    public const double NoTempReleaseSeconds = 18.0;

    /// <summary>
    /// 接管心跳周期：温度稳定、目标没变时也定期重新下发并重写 0x0206=1。
    /// 固件或睡眠唤醒可能清掉接管标志与 UFA 目标，只在目标变化时写会漏掉这种情况。
    /// </summary>
    public const double ControlHeartbeatSeconds = 10.0;

    /// <summary>
    /// 温度读数合理区间，**开区间**：之外一律当无效。
    ///
    /// EC 回全 0 buffer 时 `cpu_temp = 0` 是"合法解析值"但只可能是坏数据 ——
    /// 拿它插值会得到低于曲线首点的目标（= min_duty 30%），把 EC 钉死在低转速上，
    /// 正是 2026-10-13「84°C 下 1500 RPM 锁死」的事故形态。
    /// </summary>
    public const double TempValidLo = 1.0;
    public const double TempValidHi = 115.0;

    /// <summary>温度快照的保鲜期（秒）。曲线读 EC 用 <c>Temps(10s)</c>。</summary>
    public const double TempFreshSeconds = 10.0;

    /// <summary>
    /// 判 SYS 温度"是不是镜像"要求 CPU 与 GPU 至少差这么多度（见 <see cref="Step"/>）。
    ///
    /// 两路差不多时 a2 等于谁都说明不了问题 —— 凉机三路都停在 45 上下，相等是常态，
    /// 拿那种样本判会得出完全相反的结论。
    /// </summary>
    public const double SysEchoDelta = 5.0;

    /// <summary>判镜像至少要这么多拍"CPU/GPU 明显不同"的样本（约 3 秒）。</summary>
    public const int SysEchoHits = 3;

    private readonly IFanHardware _hw;
    private readonly ModelStore _model;
    private readonly Func<double> _now;          // Unix 秒
    private readonly Action<double>? _sleep;     // 测试可注入"不真睡"

    private readonly object _lifecycleLock = new();

    public FanCurveEngine(IFanHardware hw, ModelStore model,
                          Func<double>? now = null, Action<double>? sleep = null)
    {
        _hw = hw;
        _model = model;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
        _sleep = sleep;
        _lastWrite = 0.0;
        _lastHeartbeat = _now();
    }

    // ================================================================ 状态

    public volatile bool Running;
    public bool Protecting { get; private set; }
    public double? ProtectTemp { get; private set; }
    /// <summary>
    /// FN+1 飓风接管中。**循环看到它就把目标钉到 <see cref="MaxDuty"/>**（见 Step）。
    /// 外部只该通过 <see cref="ApplyHwMax"/> 改它 —— 那里还会立刻写一次 EC，
    /// 否则"曲线没在跑"时按 FN+1 什么都不会发生。
    /// ⚠️ volatile：写它的可能是采样线程 / 热键线程，读它的曲线线程下一次判断要立刻看见。
    /// </summary>
    private volatile bool _yieldHw;
    public bool YieldHw { get => _yieldHw; set => _yieldHw = value; }

    /// <summary>
    /// FN+1 期间已把 UFA 交回 EC，由固件自己的一键强冷（FMAX + EC 曲线）接管。
    /// 与 <see cref="YieldHw"/> 分开记：后者只表示"FN+1 按下"，守护自救强接管
    /// （<c>Start(force:true)</c>）时它也会被采样线程重放回真，但那时必须继续写 UFA。
    /// </summary>
    private volatile bool _ecHurricane;
    /// <summary>EC 一键强冷曲线是否正在生效（外部只读；切换一律走 <see cref="ApplyHwMax"/>）。</summary>
    public bool EcHurricane => _ecHurricane;

    /// <summary>
    /// 进入飓风之前我们自己写过的转速（退出飓风时恢复用；曲线在跑时不用它）。
    ///
    /// ⚠️ **必须逐路记**（2026-12-10 修）：以前只有一个值（`DutyApplied` = 三路里第一个非空），
    ///    退出时把它同时写给 CPU/GPU —— 手动模式下用户钉的是 60% / 40%，进出一次 FN+1 就
    ///    变成 60% / 60%，SYS 那一路更是直接被 `max(CPU,GPU)` 顶掉。三个槽各记各的才还原得回去。
    /// </summary>
    private int? _dutyBeforeMax;
    private int? _dutyBeforeMaxGpu;
    private int? _dutyBeforeMaxSys;

    public int? LastDuty { get; private set; }
    public int? LastDutyGpu { get; private set; }
    /// <summary>
    /// 第三路（SYS / UFA3）最近一次下发值。null = 这一路没在由我们控制
    /// （两风扇机型，或者配置里没有 `curve_sys`）。
    /// </summary>
    public int? LastDutySys { get; private set; }
    /// <summary>CPU 那一路最近一次用上的温度（兼容字段 = 这个）。</summary>
    public double? LastTemp { get; private set; }
    public double? LastTempCpu { get; private set; }
    public double? LastTempGpu { get; private set; }
    /// <summary>
    /// 第三路（SYS）最近一次用上的温度。
    /// </summary>
    public double? LastTempSys { get; private set; }

    /// <summary>
    /// a2 被判成"固件拿 CPU/GPU 温度填的字节"（判别见 <see cref="Step"/>）。
    ///
    /// <para>
    /// 判成镜像时 `temp_sys` 给的是"曲线实际用的那个温度"（CPU/GPU 里更热的一路），
    /// **不是 SYS 传感器读数**。界面据此不再把它标成 SYS 温度 —— 环下面只留「SYS 风扇」。
    /// </para>
    /// <para>样本还不够时（没出现过"CPU 与 GPU 明显不同"的拍）一律当可信，别抢先下结论。</para>
    /// </summary>
    public bool SysTempEcho => _sysEchoHits >= SysEchoHits && _sysOwnHits * 4 <= _sysEchoHits;
    public string? LastError { get; private set; }

    private double _lastWrite;
    private double _lastHeartbeat;
    private int _failStreak;

    /// <summary>连续无有效温度的起点；有任意一路有效温度或正式下发后清空。</summary>
    private double? _noTempSince;
    private bool _tempFailSafe;

    /// <summary>当前是否因连续无有效温度已交回固件（等待温度恢复后重新接管）。</summary>
    public bool TempFailSafe => _tempFailSafe;

    /// <summary>
    /// SYS 温度"是镜像"的票数 / 例外票数（见 <see cref="Step"/> 里那段判别）。
    /// 只在 CPU 与 GPU 明显不同的样本上投票，跨 Start/Stop 保留 —— 机器不会中途换。
    /// </summary>
    private int _sysEchoHits;
    private int _sysOwnHits;
    /// <summary>判定结果只播报一次，别每秒刷一行日志。</summary>
    private bool _sysEchoLogged;
    private int _gen;
    private volatile bool _stop;
    private Thread? _thread;

    /// <summary>
    /// 交回（<see cref="Stop"/>）与曲线写 EC 的互斥闸。
    ///
    /// `Join(1500)` 超时**不代表**旧线程已经停手：它可能正卡在 `_hw.SetFans` 里
    /// （GmWmi 严格串行 + 节流，一次往返可达秒级，还要跟采样线程抢锁）。没有这把闸，
    /// Stop 的 `ReleaseToEc()` 会先落地，随后那条**已在排队**的 SetFans 又把 UFA 写回去 ⇒
    /// 界面报「已交回固件 / released:true」，实际风扇仍被钉在曲线值上（要重启才恢复）。
    /// 加闸后顺序固定：要么写先完成、要么交回先完成，不会再反过来盖掉交回。
    /// </summary>
    private readonly object _hwGate = new();

    /// <summary>
    /// 串行化 <see cref="ApplyHwMax"/> 的整个状态翻转：采样线程每帧重放镜像、热键线程收到
    /// FN+1 事件也会直接调它。两条线程同时进来时，都会在对方写入前读到"状态没翻转"，
    /// 于是各写一次 EC；后进的那条还会把 <see cref="_dutyBeforeMax"/> 从"进飓风前的值"
    /// 改写成刚写下去的 MaxDuty —— 退出飓风时"恢复"成 100%，用户原来钉的转速再也回不来。
    /// 只在 <see cref="_hwGate"/> 外层再套这一把，顺序固定为 _hwMaxLock → _hwGate。
    /// </summary>
    private readonly object _hwMaxLock = new();
    private string? _perfKey;                 // 当前 EC 性能模式键
    private JsonObject? _switch;              // 待播报的「切模式换曲线」事件

    // ================================================================ 快照

    /// <summary>只取配置标量与内存中最后写入的目标值。即使采样帧未换，手动档和强冷也可能已变。</summary>
    public FanReadings Readings()
    {
        var (enabled, mode) = ReadCfg(static fan => (Truthy(fan["curve_enabled"]), Str(fan, "mode") ?? "auto"));
        return new(Running, enabled, mode, EcHurricane,
            _hw.AppliedDutyAt(0), _hw.AppliedDutyAt(1), _hw.AppliedDutyAt(2), Protecting,
            MinDuty, Hysteresis, Wall, MinInterval);
    }

    /// <summary>
    /// `GET /api/fancurve` 的响应体。
    /// 旧字段（`curve` / `mode_curves` / `source` / `duty` / `temp`）保留作兼容镜像，
    /// 语义分别是「CPU 那一路」与「CPU 温度」；新增的 `*_cpu` / `*_gpu` 才是真源。
    /// </summary>
    public JsonObject State()
    {
        static JsonObject Modes(Dictionary<string, List<CurvePoint>> modes)
        {
            var result = new JsonObject();
            foreach (var (key, points) in modes) result[key] = CurveToJson(points);
            return result;
        }

        var snapshot = CaptureState();
        var state = snapshot.Fields;
        // 兼容镜像和真源取自同一次读取，仍然返回互不共享父节点的可编辑 JSON。
        state["curve"] = CurveToJson(snapshot.Cpu);
        state["curve_cpu"] = CurveToJson(snapshot.Cpu);
        state["curve_gpu"] = CurveToJson(snapshot.Gpu);
        state["curve_sys"] = CurveToJson(snapshot.Sys);
        state["mode_curves"] = Modes(snapshot.ModesCpu);
        state["mode_curves_cpu"] = Modes(snapshot.ModesCpu);
        state["mode_curves_gpu"] = Modes(snapshot.ModesGpu);
        state["mode_curves_sys"] = Modes(snapshot.ModesSys);
        return state;
    }

    /// <summary>只取一次各路点列。界面可以直接写入管道，避免逐点构造 JSON 树。</summary>
    public FanCurveSnapshot CaptureState()
    {
        var cfg = ReadCfg(static fan => (Debug: Truthy(fan["debug_sys_curve"]),
            Mode: Str(fan, "mode") ?? "auto", Bind: Truthy(fan["bind_mode"]), Fixed: Str(fan, "fixed_mode")));
        var fields = new JsonObject
        {
            ["running"] = Running,
            // 软件曲线总开关（= `presets.fan.curve_enabled`）。false = 风扇由 EC 固件调速，
            // 界面按它把手动控制与曲线编辑区置灰（2026-11-18 用户定：默认固件控制）。
            ["enabled"] = CurveEnabled,
            // true = FN+1 飓风让位中：duty* 为 null 表示已交回 EC 由固件强冷，
            //       否则是守护强接管场景下我们自己钉到 max_duty
            ["yielded"] = YieldHw,
            // true = 已真正把 UFA 交回 EC，FN+1 期间固件一键强冷曲线在生效（曲线线程停写）
            ["ec_hurricane"] = _ecHurricane,
            // 调试开关：两风扇机型也能编辑 SYS 曲线（只保存，不下发 EC 的第三路）
            ["debug_sys_curve"] = cfg.Debug,
            ["mode"] = cfg.Mode,
            // 非 null = 曲线没在跑、但 EC 里还钉着我们写过的转速（EC 不会接管）。
            ["stuck_duty"] = Running ? null : _hw.DutyApplied,
            // 兼容字段：原厂没有"只听一边"，这个值从此不参与控制
            ["source"] = Source,
            ["duty"] = LastDuty,
            ["duty_cpu"] = LastDuty,
            ["duty_gpu"] = LastDutyGpu,
            ["duty_sys"] = LastDutySys,
            // EC 里我们真写下去的三路目标值（EcHal.AppliedDutyAt）。手动模式下曲线不跑，
            // 引擎的 LastDuty* 不会更新，界面要靠这三个字段显示手动写入的转速。
            ["applied_duty_cpu"] = _hw.AppliedDutyAt(0),
            ["applied_duty_gpu"] = _hw.AppliedDutyAt(1),
            ["applied_duty_sys"] = _hw.AppliedDutyAt(2),
            ["temp"] = LastTemp,
            ["temp_cpu"] = LastTempCpu,
            ["temp_gpu"] = LastTempGpu,
            // 曲线没在跑 / 没有 SYS 曲线时，也从 EC 快照里把当前 SYS 温度吐出去：
            // 界面的 SYS 曲线编辑器只有这一个温度来源（CPU/GPU 另有状态卡），
            // 否则用户还没建 SYS 曲线时只能看到 "--"。读的是 `CachedStatus`，不发 WMI。
            // ⚠️ 这不改变控制：`duty_sys` 仍由 `CurveSys` 是否为空决定（见 Step）。
            // ⚠️ 曲线在跑时，这里给的是 Step 实际用的那条温度：a2 是真传感器时就是 a2，
            //    判定为镜像（或读不到）时是 CPU/GPU 里更热那一路 —— 界面上 SYS 曲线那个
            //    交点必须跟实际算的一样，否则用户会看到"曲线按 A 画、风扇按 B 转"。
            ["temp_sys"] = LastTempSys ?? _hw.SysTemp(TimeSpan.FromSeconds(TempFreshSeconds)),
            // false = 这个数不是 SYS 传感器读数（a2 被判定为镜像，取的是 CPU/GPU 更热那一路）。
            // 界面拿它决定环下面那行要不要标成"SYS xx °C" —— 判成镜像时只留「SYS 风扇」，
            // 不拿 CPU 的温度冒充 SYS 温度（项目铁律：宁慢也不显示错的）。
            ["sys_temp_trusted"] = !SysTempEcho,
            ["min_duty"] = MinDuty,
            ["max_duty"] = MaxDuty,
            ["hysteresis"] = Hysteresis,
            ["min_interval"] = MinInterval,
            ["last_error"] = LastError,
            ["temp_wall"] = (double)Wall,
            ["protecting"] = Protecting,
            ["protect_temp"] = ProtectTemp,
            ["bind_mode"] = cfg.Bind,
            ["perf_mode"] = _perfKey,
            ["fixed_mode"] = cfg.Fixed,
            ["active_mode"] = ActiveMode,
            ["switch"] = _switch?.DeepClone(),
        };
        return new(fields, CurveCpu, CurveGpu, CurveSys, ModeCurvesCpu(), ModeCurvesGpu(), ModeCurvesSys());
    }

    public void Dispose()
    {
        // ⚠️ 走和停止曲线同一套收口（2026-12-10 审查）：以前这里只置 `_stop` + Join，
        //    于是 ① `Running` 永远停在 true（`--ui-actions-selftest` 那类没调 Stop 的退出
        //    路径快照会说谎），② 没有换代际号 —— 已经进了 Step 的那一轮在 Join 超时后
        //    还能继续写 UFA，而 EC 句柄紧接着就被 Dispose 了。
        //    `release:false` = **不在这里交回**：交回由每条退出路径自己按"关机要让路"的
        //    口径先调 `Stop(release:true)`（见 Program.cs 的 ProcessExit / Ctrl+C 分支）。
        try { Stop(release: false); } catch { /* 退出路径不抛 */ }
        _stop = true;
        try { _thread?.Join(1500); } catch { /* 不阻塞退出 */ }
    }

    // ================================================================ 小工具

    private static JsonObject Fail(string error) => new() { ["ok"] = false, ["error"] = error };

    /// <summary>读数值节点。⚠️ 不能用 TryGetValue&lt;double&gt;（不跨 Int32/Double 转换），走 JsonNumbers。</summary>
    private static double Num(JsonObject o, string key, double fallback)
    {
        if (o[key] is not JsonValue v || v.GetValueKind() != System.Text.Json.JsonValueKind.Number)
            return fallback;
        return JsonNumbers.Or(v, fallback);
    }

    private static string? Str(JsonObject o, string key)
        => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool Truthy(JsonNode? n) => Devices.Device.Truthy(n);

    /// <summary>JSON 数组 → 点列表。形状不对的点直接跳过（配置文件是用户可手改的）。</summary>
    public static List<CurvePoint> ParseCurve(JsonNode? node)
    {
        var list = new List<CurvePoint>();
        if (node is not JsonArray arr) return list;
        foreach (var it in arr)
        {
            if (it is not JsonObject o) continue;
            var t = Num(o, "t", double.NaN);
            var d = Num(o, "d", double.NaN);
            if (double.IsNaN(t) || double.IsNaN(d)) continue;
            list.Add(new CurvePoint(t, (int)Math.Round(d, MidpointRounding.ToEven)));
        }
        list.Sort((a, b) => a.T.CompareTo(b.T));
        return list;
    }

    private static JsonArray CurveToJson(IEnumerable<CurvePoint> pts)
    {
        var arr = new JsonArray();
        foreach (var p in pts) arr.Add(new JsonObject { ["t"] = p.T, ["d"] = p.D });
        return arr;
    }

    /// <summary>曲线点 → 配置用的 {t,d} 数组。给只读导入等外部纯转换用（不碰任何状态）。</summary>
    public static JsonArray PointsToJson(IEnumerable<CurvePoint> pts) => CurveToJson(pts);
}
