using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Core.Lights;
using QControl.Core.Model;
using QControl.Core.Safety;
using QControl.Hal.Sys;
using QControl.Hal.Wmi;
using QControl.Core.Localization;

namespace QControl.Hal.Ec;

/// <summary>写操作被守卫拒绝（权限 / 总闸 / 未授权的高危命令）。</summary>
public sealed class WriteDeniedException(string message) : Exception(message);

/// <summary>
/// 「一键采集」里 `0x0207` 的一拍读数（见 <see cref="EcHal.ReadSysOneShot"/>）。
///
/// <para>
/// 除了按档案偏移解出来的 SYS 温度 / 转速，还带上**同一拍的 CPU / GPU 温度**和**整帧原始字节**：
/// a2 到底是不是一颗独立的 SYS 温度传感器，只能靠"它跟同拍的 GPU 温度是不是一模一样"来判
/// （现场形态：三风扇机上 a2 恒等于 GPU 温度，CPU 更热也不跟）。整帧 hex 则留给作者按
/// 实际字节重推偏移 —— 采集包里宁可多一段证据，也别让下一轮继续猜。
/// </para>
/// </summary>
/// <param name="TempC">按 `ec.sys_layout.sys_temp` 解出来的 SYS 温度。</param>
/// <param name="Rpm">按 `ec.sys_layout.fan3_rpm` 解出来的 SYS 转速。</param>
/// <param name="CpuC">同一拍 `0x0200` 帧里的 CPU 温度；没有参照帧时为 null。</param>
/// <param name="GpuC">同一拍 `0x0200` 帧里的 GPU 温度；没有参照帧时为 null。</param>
/// <param name="Frame">`0x0207` 那一帧的原始字节（hex），供复核偏移。</param>
public readonly record struct SysProbeSample(
    long TempC, long Rpm, long? CpuC, long? GpuC, string Frame);

/// <summary>
/// EC 读写与守卫：读 / 写 / arm / 钳位。
///
/// **安全规矩（三条，缺一条就出过事故）**：
/// <list type="number">
/// <item>判定"这是不是写"看**命令方向**，不看子命令号。0x0203 在读组里只读状态、
///   在写组里才真改显示输出 —— 早期按子命令号判，导致"切换显卡模式"点了既不报错
///   也毫无效果（假成功）。**2026-10-23 起方向直接长在命令对象上**
///   （<see cref="EcCommand.Read"/> / <see cref="EcCommand.Write"/>），
///   连"组号等不等于读组"都不用猜了。</item>
/// <item>所有数值先过 <see cref="Bounds"/> 钳制。风扇 duty 的下限是 30 ——
///   写 0 **不是**"交回自动"，实测是**停转**，EC 并不接管。</item>
/// <item>高危命令（0x0300 / 0x0206 / 0x0203）要先 <see cref="Arm"/>，
///   且授权**命中即消耗**（TTL 内只放行一次）。</item>
/// </list>
///
/// **参数一律按槽名给**（<see cref="EcArgs"/>），不再有 `(sub, d0..d3, a..d)` 裸位置参数：
/// 位置参数下把 UFA2 写进 `d1` 会被 `a` 覆盖（右风扇停转那次事故），编译期看不出来。
/// </summary>
public sealed class EcHal : IDisposable
{
    private readonly IEcTransport _io;
    private readonly EcSpec _ec;
    private readonly Func<Device> _device;
    private readonly ModelStore? _model;

    private readonly object _armLock = new();
    /// <summary>
    /// 高危命令的授权配额：一个子命令对应一组「过期时刻」，**一次 arm = 一个配额**。
    /// 为什么不再是单槽：FN+3（热键线程）与拔插电自动切档（采样线程）可能在同一
    /// TTL 窗口里各自 arm 0x0300，单槽被后一次覆盖，先写的一方消费掉授权后
    /// 另一方就 403 了。多槽仍严格保持「一次确认只允许写一次」。
    /// </summary>
    private readonly Dictionary<ushort, List<double>> _armed = new();

    // 进程内部的写总闸由 HTTP / 热键 / 采样线程共用：volatile 保证关闸后各线程立刻看见。
    private volatile bool _writesEnabled = true;
    private bool? _adminCache;
    private int?[] _duty = [null, null, null];
    private volatile EcStatusSample? _lastStatus;
    /// <summary>
    /// 最后一次**真从 0x0207 读到** SYS 读数的时刻（不是"这一帧 ReadStatus 成功了"）。
    /// 串帧 / 全 0 / 异常时 CarryOverSys 会沿用上次值，但绝不能刷新这个时间戳 ——
    /// 否则 EC 真挂了会被每拍续命，旧转速永远显示下去。
    /// </summary>
    private double _lastRealSysTs;
    private readonly EcWriteLog _writeLog = new();

    /// <summary>
    /// **禁写名单**（`0x0400` / `0x0204` 这类"没有写标定"的命令，见 <see cref="EcWriteShield"/>）。
    /// 与"高危命令要 arm"是**两件事**：那类命令可以写、只是要多一次确认；这类是**不该写**。
    /// </summary>
    private readonly EcWriteShield _shield = new();

    /// <summary>
    /// **写入速率护栏**（见 <see cref="WriteStormGuard"/>）。正常使用离阈值有一个数量级，
    /// 只在写命令失控循环时响；熔断期间写一律拒绝（如实报错，不假装成功）。
    /// </summary>
    private readonly WriteStormGuard _storm = new();

    /// <summary>
    /// `EnvInfo()` 的结果缓存：按「Device 实例 + 提权状态」失效，切换 EC 总闸后
    /// `() => Current` 会返回新 Device，缓存必须跟着换，否则 `write_ok` / `hint`
    /// 会与 `RequireWrite()` 实时读取的写许可相反。返回 DeepClone 以保持单父约束。
    /// </summary>
    private JsonObject? _envInfo;
    private Device? _envDevice;
    private bool _envAdmin;

    /// <summary>型号 SKU 只在进程内探一次（见 <see cref="ProbeSkuOnce"/>）。</summary>
    private readonly object _skuLock = new();
    private bool _skuProbed;
    private uint? _sku;

    /// <summary>
    /// `0x0201` 回包的 `a0` —— 固件自报的**能力等级**（与 SKU 同一次读拿到，不额外发命令）。
    /// null = 还没探到。见 <see cref="FwIface"/>。
    /// </summary>
    private uint? _fwIface;
    /// <summary>SKU 探测失败后的退避：下次允许重试的时刻（秒，见 `ProbeSkuOnce`）。</summary>
    private double _skuNextTry;
    /// <summary>SKU 探测已经失败过几次（只影响退避间隔）。</summary>
    private int _skuFailures;

    /// <summary>
    /// `0x0207` 在这台机器上**一次都没得到应答**时的熔断原因（null = 正常）。
    ///
    /// <para>
    /// 只有「档案自己声明三风扇」的机器才会读这条命令（见 `SysReadPolicy`），SYS 读数是它的
    /// 必要字段。一旦这条命令让 EC 没应答（超时 / 半条帧），继续每拍发就等于每拍再卡一次 ——
    /// 所以一刀切断，宁可少一路，也不把整台机器的 EC 通道（和关机）搭进去。
    /// </para>
    /// </summary>
    private string? _sysBlocked;

    /// <summary>`0x0207` 熔断时给用户看的说明（写进快照的 `sys_error`，字段数不变）。</summary>
    private const string SysBlockedNote =
        "0x0207 在这台机器上没有得到应答，已停止读取 SYS 路（宁可少一路，也不反复触发 EC 卡顿）；"
        + "重启控制中心后会重新尝试一次。";

    /// <summary>
    /// 本次进程是否已经写过 `0x0206 = 1`（把 EC 的风扇控制权标成"软件接管"）。
    /// 写一次就够：这条不是每拍都要发的命令，重复发只会多一次 WMI 往返。
    /// 见 <see cref="EnsureFanControl"/>。
    /// </summary>
    private readonly object _fanCtlLock = new();
    private bool _fanControlTaken;

    /// <summary>
    /// 把"读旧目标 → 算三路 → 写 EC → 记新目标"整体串行化（2026-12-16 审）。
    ///
    /// 曲线线程在引擎的 `_hwGate` 里写，HTTP 的 `/api/ec/fan` 与「最大转速」却直接调
    /// 本类：`GmWmi` 的收发锁只护住单次 Exchange，护不住两端之间的计算与 _duty 回写。
    /// 两条线程同拍进入时，后写的一方用的是对方写入前的旧目标 ⇒ EC 里少一路更新，
    /// 而 _duty 又记着自己算出的值，界面与硬件对不上。这里按**整个动作**占位。
    /// </summary>
    private readonly object _fanOpLock = new();
    // 两个回调都在风扇操作锁内，交回中途抛错时保留保护。
    public Action<bool>? BeforeFanTakeover { get; init; }
    public Action? AfterFanRelease { get; init; }

    /// <summary>
    /// 风扇**目标写入**的统一闸门（唤醒只读守护 / ACPI 13 熔断 / 交还未确认）。
    ///
    /// <para>
    /// 返回非 null 原因即拒绝写入并抛 <see cref="WriteDeniedException"/>，覆盖曲线、手动转速、
    /// 一键满转与 FN+1 全部写 UFA 的路径。<see cref="ReleaseToEc"/>（恢复动作）不经过这道闸门 ——
    /// 任何时刻都必须还能把风扇交回固件，否则"停写"会变成"把转速钉死"。
    /// </para>
    /// </summary>
    public Func<string?>? FanWriteGate { get; init; }

    /// <summary>
    /// 当前是否处于「未开自定义风扇、但用户点了最大转速」的**临时满转**态
    /// （见 <see cref="SetOemFanMax"/>）。
    ///
    /// 只有内存状态：EC 读不回 UFA，重启 / 睡眠唤醒后 EC 本来就回原生自动，
    /// 这个标志随进程一起归零正是对的。它是"这颗按钮该显示最大转速还是恢复自动"
    /// 的唯一真源（`/api/status` 的 `fan_oem_max`）。
    ///
    /// ⚠️ 任何一次正常写 UFA（<see cref="SetFans"/>）或交回（<see cref="ReleaseToEc"/>）
    /// 都要把它清掉 —— 否则曲线一接管、风扇早已不是满转，按钮却还写着"恢复自动"。
    /// <para>volatile：界面（HTTP）与曲线线程都会读，写只在 <see cref="_fanOpLock"/> 内。</para>
    /// </summary>
    private volatile bool _oemFanMax;
    public bool OemFanMax { get => _oemFanMax; private set => _oemFanMax = value; }

    /// <summary>
    /// 本会话内固件是否已经明确拒绝过 UFA（`0x0205`）写入。
    ///
    /// <para>
    /// ZERO NLZE 的个别固件把 `0x0205` 整条写成 WMI「常规故障」；这时继续每拍重试只会
    /// 反复进入「OMCC=1、UFA 没写进去」的半状态并让界面闪“运行中”。检测到 WMI 拒绝后
    /// 标成 true：本会话不再发风扇写命令、曲线立即自停并关闭软件曲线总开关；下次重启
    /// 允许用户重试（固件更新后可能恢复）。
    /// </para>
    /// </summary>
    private volatile bool _fanWriteRejected;
    public bool FanWriteRejected => _fanWriteRejected;

    /// <summary>
    /// 连续 WMI 明确拒绝 UFA 的计数 / 阈值。第一次「常规故障」可能是 EC 瞬时卡住（ZERO 现场），
    /// 先把失败交回固件、下一拍再试；连续 3 次才判本会话固件不认 UFA 并收起入口。
    /// </summary>
    private const int FanWriteRejectThreshold = 3;
    private int _fanWriteRejectStreak;

    /// <summary>
    /// 是否对 `0x0200` 读取做副作用保护（读状态会被固件当成"自定义控制=1"，见
    /// `ReadStatusFrameGuarded`）。默认关闭以保持采集/探针等纯读调用方的只读语义；
    /// AppState 在非采集运行态打开（真机实测 `0x0200` 会把 `0x0206` 置 1）。
    /// </summary>
    public Func<bool>? StatusSideEffectGuard { get; set; }

    private long _statusGuardWarnAt;

    /// <summary>
    /// 状态读取后的副作用恢复是否已经做过一次完整的 UFA 交回（0x0206=0 + 三路 0xFF）。
    /// 首次用来清掉进程崩溃可能留在 EC 里的旧目标；之后每次 0x0200 读仍会把 0x0206 置 1，
    /// 所以照旧清接管标志，但不再每拍重发 0x0205 —— 那只是白压 8051 的 ACPI 邮箱。
    /// </summary>
    private bool _statusGuardUfaCleared;

    /// <summary>
    /// 「采集探针」的临时写授权（见 <see cref="OpenWriteProbe"/>）：
    /// 到期时刻 + 放行的子命令白名单。**只绕过机型/总闸那一道门**，管理员与 arm 照判。
    /// </summary>
    private readonly object _probeLock = new();
    private double _probeUntil;
    private ushort[] _probeSubs = [];

    public EcHal(IEcTransport io, Func<Device> device, ModelStore? model = null)
    {
        _io = io;
        _ec = io.Spec;
        _device = device;
        _model = model;
        // 节流默认值跟 presets.ec.gap 走（早先实现也是）—— 那是**写**间隔，
        // 读间隔由机型档案 read_gap 决定（见 GmWmi.ReadGap）。
        if (model?.Get("ec", "gap") is JsonNode g && Bounds.TryToDouble(g, out var gap) && gap > 0)
            _io.DefaultGap = gap;
        _io.ReadGap = _ec.ReadGap;
    }

    public EcSpec Spec => _ec;
    public IEcTransport Transport => _io;
    public string? LastError => _io.LastError;

    /// <summary>
    /// 最近 40 次**写**尝试（含守门拒绝）。只给「一键采集」抄进采集包用 ——
    /// 采集自己做的写验证、以及用户之前手动试写的，都从这里出去。
    /// 读操作不留痕（每秒几十条，记了也没人看）。
    /// </summary>
    public EcWriteLog WriteLog => _writeLog;

    /// <summary>禁写名单（只读视图 + 配置追加，见 <see cref="EcWriteShield"/>）。</summary>
    public EcWriteShield Shield => _shield;

    /// <summary>写入速率护栏（状态与阈值都在里面，见 <see cref="WriteStormGuard"/>）。</summary>
    public WriteStormGuard Storm => _storm;

    /// <summary>
    /// 把 `presets.guard` 里的写入护栏参数套进本实例（由 App 层在启动与改配置后调）。
    /// 只动阈值与开关，**不碰任何 EC 状态**。
    /// </summary>
    public static void ApplyStormPolicy(WriteStormGuard storm, GuardPolicy policy)
        => storm.Apply(policy.StormMaxWrites, policy.StormWindowSeconds,
                       policy.StormCooldownSeconds, policy.StormEnforce);

    // ================================================================ 权限

    /// <summary>
    /// 机型层 + 用户「EC 控制」开关的最终写许可。
    /// ⚠️ 与 <see cref="WritesEnabled"/> 是两件事：那是进程内部状态（历史上常开），
    /// 这才是用户在设置页能看见的那颗开关。
    /// </summary>
    public bool WritesAllowed => _device().WritesAllowed;

    /// <summary>机型档案声明的风扇路数（0 = 未声明）。给"第三路要不要下发"这类判断用。</summary>
    public int Fans => _ec.Fans;

    /// <summary>
    /// 这台机器**允不允许碰第三路**（读 `0x0207`、给 UFA3 下发目标转速）——
    /// 直接转 <see cref="Devices.Device.SysChannelAllowed"/>。
    ///
    /// <para>
    /// 为什么单独暴露：`Fans >= 3` 不等于"有第三路"（靠 SKU 判上来的三路不算，
    /// 见 2026-12-08 的判定）。曲线引擎要用同一个判据决定 SYS 温度读不到时
    /// 能不能退化成 CPU/GPU 里更热那一路，别让它自己再猜一遍。
    /// </para>
    /// </summary>
    public bool SysChannelAllowed => _device().SysChannelAllowed;

    public bool WritesEnabled => _writesEnabled;

    /// <summary>
    /// 最后一次写进 EC 的转速（三路里第一个非 null）。
    /// 非 null = **EC 里现在钉着一个我们写的值**，固件不会接管；
    /// 实测 7.5 小时纹丝不动，只有 <see cref="ReleaseToEc"/>（`0x0206=0` + UFA=`0xFF`）
    /// 或重启/睡眠唤醒能消掉。
    /// </summary>
    public int? DutyApplied
    {
        get
        {
            foreach (var d in _duty)
                if (d is > 0) return d;
            return null;
        }
    }

    /// <summary>
    /// 第 i 路（0=CPU / 1=GPU / 2=SYS）我们上一次**真写下去**的目标值；没写过 = null。
    ///
    /// 给 <c>POST /api/ec/fan</c> 用：只给一路时必须知道另外几路"我们记不记得"——
    /// 不记得就写不下去（`SetFans` 的兜底是 min_duty，那不是"不动它"，是"钉住它"）。
    /// </summary>
    public int? AppliedDutyAt(int index) => index is >= 0 and < 3 ? _duty[index] : null;

    public bool EnableWrites(bool on)
    {
        _writesEnabled = on;
        if (!on) lock (_armLock) _armed.Clear();
        return _writesEnabled;
    }

    /// <summary>
    /// 打开一个**范围最小化**的写入窗口，给「一键采集」的写验证用。
    ///
    /// 为什么需要它（而不是让用户先去设置页打开「EC 控制」再回来采集）：
    /// 那条路要三跳（开开关 → 自己试写 → 再采集），绝大多数用户走到第二跳就散了，
    /// 于是采集包里永远没有"写"的证据，那台机器就永远适配不了。用户在这里点的是
    /// **一次明确的确认**（界面写明要写哪两条、写什么值、采完恢复），比让他去扳一颗
    /// 全局开关更具体。
    ///
    /// 边界（写死，别放宽）：
    /// <list type="bullet">
    ///   <item>只绕过「机型/总闸」那一道门 —— **管理员照样要判**（非管理员写 WMI 不报错也不生效，
    ///     放过去就变成了最常见的假成功）；arm 也照样要判，所以调用方每次高危写前自己 arm；</item>
    ///   <item>白名单只含调用方列出的子命令（采集目前只有 0x0300 / 0x0100，**不含风扇**）；</item>
    ///   <item>有 TTL，且 <c>Dispose</c> 立刻收回 —— 采集结束、异常、被打断都会走到 finally。</item>
    /// </list>
    /// ⚠️ 不要把它做成 HTTP 端点，也不要让界面拿它包一层"手动写"。它只服务采集这一条路。
    /// </summary>
    public IDisposable OpenWriteProbe(TimeSpan ttl, params ushort[] subs)
    {
        lock (_probeLock)
        {
            _probeUntil = Now() + Math.Max(1, ttl.TotalSeconds);
            _probeSubs = subs;
        }
        return new ProbeScope(this);
    }

    private bool ProbeAllows(ushort sub)
    {
        lock (_probeLock)
        {
            if (Now() >= _probeUntil) return false;
            return Array.IndexOf(_probeSubs, sub) >= 0;
        }
    }

    private void CloseWriteProbe()
    {
        lock (_probeLock)
        {
            // 连带把这几条命令的 arm 授权也收掉：探针里可能刚 arm 完就抛了，
            // 留一条"已授权"的 0x0300 在 TTL 里没有任何理由。
            lock (_armLock)
                foreach (var s in _probeSubs) _armed.Remove(s);

            _probeUntil = 0;
            _probeSubs = [];
        }
    }

    private sealed class ProbeScope(EcHal owner) : IDisposable
    {
        public void Dispose() => owner.CloseWriteProbe();
    }

    /// <summary>高危命令的一次性授权。UI 二次确认后调它，<paramref name="ttl"/> 秒内允许发一次。</summary>
    /// <summary>
    /// 最近一次**我们写成功**的 APMD（值 + 时刻，墙钟秒）。null = 本次进程没写过。
    /// 供"EC 设定被改写"检测用：读回来的 APMD 与它对不上、且这次写已经过去几秒，
    /// 就说明是别人（Fn+3 / 原厂服务）改的。
    /// </summary>
    public (uint Apmd, double At)? LastPerfApmd { get; private set; }

    public JsonObject Arm(ushort cmd, double ttl = 30)
    {
        lock (_armLock)
        {
            if (!_armed.TryGetValue(cmd, out var slots)) _armed[cmd] = slots = new List<double>();
            var now = Now();
            slots.RemoveAll(e => now >= e);          // 顺手清掉过期配额
            slots.Add(now + ttl);                    // 每次确认只加一个配额，不覆盖别人的
        }
        return new JsonObject
        {
            ["ok"] = true,
            ["armed"] = CmdTable.Hex(cmd),
            ["ttl"] = ttl,
        };
    }

    /// <summary>
    /// 一次性授权检查：**命中即消耗**。
    /// ⚠️ 2026-10-14 修过的坑：旧实现命中不消耗，等于 TTL 窗口内无限次通过 ——
    /// docstring 承诺"允许发一次"名不副实，用户确认一次后窗口内连发会反复写 APMD。
    /// </summary>
    public bool Armed(ushort cmd)
    {
        lock (_armLock)
        {
            if (!_armed.TryGetValue(cmd, out var slots)) return false;
            var now = Now();
            slots.RemoveAll(e => now >= e);
            if (slots.Count == 0) { _armed.Remove(cmd); return false; }

            slots.RemoveAt(0);                       // 命中即消耗**一个**配额
            if (slots.Count == 0) _armed.Remove(cmd);
            return true;
        }
    }

    /// <summary>
    /// 非管理员时**写守卫直接拒绝**的理由。
    ///
    /// ⚠️ 这不是"保守起见"：实测非管理员下 WMI 的 `Put()` **不报错、也确实不生效**，
    ///    旧实现照样返回 `ok:true`，界面于是显示「已生效」而风扇一动没动 ——
    ///    正是本项目最忌讳的"假成功"。宁可给一条明确的 403。
    /// </summary>
    public const string AdminWriteDeniedHint =
        "EC 写入需要管理员权限。当前进程不是管理员：写命令会被 WMI 接受但静默不生效，"
        + "所以这里直接拒绝，不再回「已生效」。重启控制中心并同意 UAC 即可（程序会自己"
        + "请求提权），或双击 run-as-admin.cmd / 右键 exe 选「以管理员身份运行」。";

    /// <summary>
    /// 当前进程是否管理员。
    /// <para>
    /// 结果**缓存**：一个进程的令牌在生命周期内不会变（提权只能换新进程），
    /// 而它在每次写守卫上都要判一次，没必要每次去查令牌。
    /// </para>
    /// <para>
    /// 判定本身转调 <see cref="Elevation.IsElevated"/> —— 全项目只留一个判定口，
    /// 免得"自启说你是管理员、EC 说你不是"这种自相矛盾。
    /// </para>
    /// </summary>
    public bool IsAdmin()
    {
        if (_adminCache is bool cached) return cached;
        var isAdmin = Elevation.IsElevated();
        _adminCache = isAdmin;
        return isAdmin;
    }

    public JsonObject EnvInfo()
    {
        var dev = _device();
        var admin = IsAdmin();
        var cached = _envInfo;
        if (cached is not null && ReferenceEquals(_envDevice, dev) && _envAdmin == admin)
            return cached.DeepClone().AsObject();

        cached = new JsonObject
        {
            ["mode"] = "wmi",
            ["admin"] = admin,
            ["write_ok"] = admin && dev.WritesAllowed,
            ["hint"] = admin
                ? (dev.WritesAllowed ? null : dev.DenyHint())
                : AdminWriteDeniedHint,
        };
        _envInfo = cached;
        _envDevice = dev;
        _envAdmin = admin;
        return cached.DeepClone().AsObject();
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    // ================================================================ 守卫

    /// <summary>
    /// 写命令的**五道门**。拒绝原因必须分开说，别都糊成"未验证"。
    ///
    /// 顺序：**禁写名单 → 机型/开关 → 管理员 → 内部总闸 → arm → 写入速率**。
    /// 名单放最前：它和"有没有权限"无关，是"这道命令根本没有写标定"（见 <see cref="EcWriteShield"/>），
    /// 也不该消耗 arm 配额。速率护栏放最后：它只记账放行，不该掩盖上面任何一条"确定性拒绝"。
    /// 管理员放在开关之后，是因为"用户自己把 EC 控制关了"比"没提权"更具体 ——
    /// 前者是他自己的选择（要给他出口），后者才是他需要去解决的事。
    ///
    /// 唯一的例外是**采集探针**（<see cref="OpenWriteProbe"/>）：它只替第一道门开一条缝
    /// （白名单子命令 + TTL），其余几道一个字都不放宽。
    /// </summary>
    private void RequireWrite(EcCommand cmd, bool escape = false)
    {
        // ★ 判定依据是**实际下发的组号**，不是子命令号，也不只是方向标记：
        //   `/api/ec/raw` 允许覆盖组号，`Read` 方向 + 写组一样会发出真实写帧
        //   （2026-12-06 审查 S1）。只要落到非读组，就必须走满这条守卫链。
        if (!cmd.WritesTo(_ec)) return;

        // ① 禁写名单：不管谁调、有没有 arm，一律不发
        if (_shield.DenyReason(cmd.Sub) is { } deny)
            throw new WriteDeniedException(deny);

        var dev = _device();
        // ⚠️ escape 只放这一道（2026-12-10）：交还风扇是**恢复动作**，
        //    "机型未验证"不该变成"永远交不回去"的理由。禁写名单 / 管理员 / 总闸 /
        //    arm 四道门照样要走 —— 那几道是安全边界，不是"不确定"。
        if (!escape && !dev.WritesAllowed && !ProbeAllows(cmd.Sub))
            throw new WriteDeniedException(dev.DenyHint());

        // 非管理员：WMI 会接受但不生效 ⇒ 拒绝（见 AdminWriteDeniedHint 的实测注释）
        if (!IsAdmin())
            throw new WriteDeniedException(AdminWriteDeniedHint);

        if (!_writesEnabled)
            throw new WriteDeniedException(
                $"{CmdTable.Hex(cmd.Sub)} 是写命令，EC 写入未开启。"
                + $"（写入总闸设计上常开，这里是内部状态异常）风险：{CmdTable.Risk(cmd.Sub)}");

        if (CmdTable.NeedsConfirm(cmd.Sub) && !Armed(cmd.Sub))
            throw new WriteDeniedException(
                $"{CmdTable.Hex(cmd.Sub)} 属高危命令（{CmdTable.Risk(cmd.Sub)}），"
                + "需要先二次确认授权（arm）；若刚刚确认过，可能是另一个操作同时用掉了那份授权，请重试。");

        // ⑥ 写入速率：熔断期一律不发（到点自动恢复，不需要人工干预）
        //    ⚠️ escape（交还风扇）不受熔断限制：熔断恰恰是"EC 已经不舒服"的时候，
        //    这时候更需要把风扇还给固件，而不是把它继续钉在我们的值上。
        if (!escape && !_storm.Allow(Now()))
            throw new WriteDeniedException(_storm.BlockMessage(Now()));
    }

    // ================================================================ Win 键锁

    /// <summary>
    /// 锁定 / 解锁 Win 键 —— **走 EC**（`0x0200` 写组，a6 = 1 禁用 / 0 启用）。
    ///
    /// <para>
    /// 依据（2026-11-22 反编译本机 <c>ControlCenter.exe</c> 的 <c>SetWinKey</c>）：
    /// <c>a0=0xFB00, a1=0x0200, a6 = IsEnabled ? 0 : 1</c>，写成功后原厂把同一个值
    /// 记进注册表 <c>WinKey</c>（见 <see cref="OemWinKey"/>）。
    /// </para>
    ///
    /// <para>
    /// ⚠️ **没有读回**：`0x0200` 读侧 offset 24（即 a6）实测**锁前锁后都是 0**
    /// （2026-11-30 真机：写 a6=1 → 读回 0，再写 0 → 仍 0）。也就是说写进去的值不会被回显，
    /// 这条通道无法用来判断"现在到底锁没锁"，更没法镜像固件自己按 Fn 锁的那一下。
    /// 所以这里"写成功"只代表 SMI 发出去且返回成功，EC 接不接受无从校验 ——
    /// 调用方要用注册表 + 内存记住状态（见 `AppState.SetWinKeyLock`），别声称"已验证生效"。
    /// 外接键盘那一半只能靠 `WinKeyLock` 的键盘钩子（见那个类的说明）。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 子命令取 `ec.cmd.win_key`，档案没声明就退回 `ec.cmd.status` —— 两者都是 `0x0200`，
    /// 这样不用为一条命令去改 6 份档案。**不走 `/api/ec/raw`**：`0x0200` 在档案里是
    /// `read_only`（调试口不许写它），这条是派生自用户开关的专用写，与 `SetFanControl` 同理。
    /// </para>
    /// </summary>
    /// <param name="locked">true = 屏蔽 Win 键；false = 恢复。</param>
    /// <param name="persist">是否同步原厂注册表（退出流程里要传 false 之前先想清楚）。</param>
    public JsonObject SetWinKeyLock(bool locked, bool persist = true)
    {
        var sub = _ec.Sub("win_key") >= 0 ? Sub("win_key") : Sub("status");
        var a6 = locked ? 1u : 0u;

        Exchange(EcCommand.Write(sub, EcArgs.Empty.With(EcSlot.D4, a6)));

        var persisted = persist && OemWinKey.Sync(locked);
        Console.WriteLine(Loc.T($"[winkey] EC 0x{sub:X4} 写 a6={a6}（{(locked ? "锁定" : "解锁")}）")
                          + (persist ? Loc.T($"，注册表{(persisted ? "已同步" : "未同步")}") : Loc.T("，未落盘")));
        return new JsonObject
        {
            ["ok"] = true,
            ["locked"] = locked,
            ["cmd"] = $"0x{sub:X4}",
            ["a6"] = a6,
            ["persisted"] = persisted,
        };
    }

    /// <summary>
    /// 原厂注册表里记的 Win 键状态（true = 禁用）。null = 读不到 / 没装原厂。
    /// 只在启动恢复时用一次：决定要不要把 EC 的锁重放一遍。
    /// </summary>
    public static bool? StoredWinKeyLock => OemWinKey.Read();

    /// <summary>
    /// 机型档案里声明的子命令号。**没声明就抛**。
    /// ⚠️ 旧写法 `(ushort)_ec.Sub("xxx")` 在档案缺项时会把 `-1` 转成 **0xFFFF** 发给 EC ——
    /// 一条谁也没标定过的命令。宁可报错让上层"整行隐藏"，也不猜。
    /// </summary>
    private ushort Sub(string name)
        => _ec.Sub(name) is var v && v is >= 0 and <= 0xFFFF
            ? (ushort)v
            : throw new InvalidOperationException(
                $"机型档案没有声明 ec.cmd.{name} 的子命令号，拒绝下发（旧写法会把它当 0xFFFF 发出去）");

    // ================================================================ 底层往返

    /// <summary>
    /// 一条命令的完整往返（含守卫）。
    /// <para>
    /// 读路径**严格**：长度不符或回显被抢一律抛，让上层走"读不到 → 整行隐藏"。
    /// 写路径只对「守卫拒绝」和「传输失败」如实报错；写进去之后 EC 接没接受，
    /// 另有回读校验（SelfTestWrite / 采集探针），不在这里猜。
    /// ⚠️ 传输失败**绝不能吞成全零帧**：那会让 SetFans 照样回 ok:true、还把 _duty
    ///    缓存更新成没写进去的值（界面显示 55%，EC 里其实还是上一次的转速）。
    /// </para>
    /// </summary>
    private EcFrame Exchange(EcCommand cmd, double? gap = null, bool escape = false, bool? takeover = null)
    {
        // 「这条算不算写」与我们实际发出去的组号必须一致（见 RequireWrite 的注释）。
        var isWrite = cmd.WritesTo(_ec);
        try
        {
            RequireWrite(cmd, escape);
            if (takeover is bool maximum) BeforeFanTakeover?.Invoke(maximum);
        }
        catch (WriteDeniedException e)
        {
            // 「点了但硬件没动」最常见的原因就是被守卫拦下，而界面上只留一句提示、关掉就没了。
            // 记一条 denied：采集包里能看出"用户试过，卡在哪一道门"，不用他复述。
            if (isWrite) Record(cmd, EcWriteOutcome.Denied, "", e.Message);
            throw;
        }

        var group = cmd.GroupFor(_ec);
        var req = EcFrame.Build(group, cmd);

        // 回显校验只对**档案标定过会回显**的命令开（本机只有 0x0200）。
        // 写命令一律不校验：Put 期间缓冲区是我们独占的，写完就落盘了，
        // 之后的回读只是附带信息。
        var verifyEcho = !isWrite && _ec.EchoVerified.Contains(cmd.Sub);

        try
        {
            var frame = new EcFrame(_io.Exchange(req.ToArray(), group, cmd.Sub,
                verifyEcho: verifyEcho, gap: gap, isWrite: isWrite, escape: escape));
            if (isWrite) Record(cmd, EcWriteOutcome.Ok, frame.Hex, null);
            return frame;
        }
        catch (EcTransportException e) when (isWrite)
        {
            // 传输失败 = 这条写命令根本没落到 EC。如实往上抛，不谎报成功：
            // 各写方法的调用方都有兜底 —— 曲线循环 catch 后记 err、采集探针记 error、
            // HTTP 的 Guarded 转成 {ok:false, error}。写失败时 _duty / arm 也不该被更新。
            Record(cmd, EcWriteOutcome.Error, "", e.Message);   // LastError 已在 transport 里记下
            throw;
        }
    }

    private void Record(EcCommand cmd, EcWriteOutcome outcome, string reply, string? error)
        => _writeLog.Add(new EcWriteAttempt(DateTimeOffset.Now, cmd.Sub, cmd.Args, outcome, reply, error));

    // ================================================================ 读

    /// <summary>
    /// 固件型号 SKU（`ec.cmd.sku`，本机家族 = `0x0201` 的 DAT2）。null = 没探到 / 档案没声明。
    /// </summary>
    public uint? Sku => _sku;

    /// <summary>
    /// 固件能力等级（`0x0201` 回包的 `a0`，与 SKU 同一次读拿到）。null = 还没探到。
    ///
    /// <para>
    /// **这是个被固件改写过的字段**，不是命令回显：真机读回来是 <c>0x0200</c>（512），
    /// 而如果它是回显，就该是 `0xFA00`（64000）—— 原厂 `ControlCenter` 也正是把它当版本用。
    /// </para>
    /// <para>
    /// 原厂的三段门控（反编译 3.0.0.12 的 <c>CheckBIOSVersion</c> / <c>GetSupportStatus</c>）：
    /// <c>&gt;= 260</c> 给"显示 / 高刷"页、<c>&gt;= 262</c> 才写新性能模式、<c>&gt;= 512</c> 才给
    /// "用户自定义风扇"。判据本身见 <see cref="QControl.Core.Devices.FwIfaceCaps"/>。
    /// </para>
    /// <para>
    /// ⚠️ 我们只用它当**证据**（采集包 + `/api/device`），**不拿它开/关界面**：
    /// 阈值语义只在本机验过（本机 512，三项全真，与"这台确实支持自定义风扇"一致），
    /// 别的固件把 a0 用作什么含义没人保证。
    /// </para>
    /// </summary>
    public uint? FwIface => _fwIface;

    /// <summary>
    /// 探一次型号 SKU，并据此定风扇路数（档案 `ec.fans_by_sku`）。进程内只探一次。
    ///
    /// <para>
    /// **为什么要这条**：三风扇机型（广达 NLY，SKU `0x33`/`0x34`）和两风扇机型共用
    /// 一模一样的命令表，唯一区别是"有没有第三路"。原厂控制台是读 SKU 判的；
    /// 我们原来只认档案里手写的 `ec.fans` —— 换台机器就得手改 json，改错了还会把
    /// SYS 槽写进一个不存在的位置（那一路的风扇就再也不受控）。
    /// </para>
    /// <para>
    /// 只读，**失败不抛**：探不到就退回档案里的 `fans`，行为与今天完全一致。
    /// 第一次失败就置位不再重试 —— 采样是 500ms 一次，固件不认这条命令时
    /// 每分钟多打 120 次往返没有任何意义。
    /// </para>
    /// </summary>
    public uint? ProbeSkuOnce()
    {
        // 锁而不是单纯 bool：采样线程和"一键采集"会同时进来，先置位再读会让后来的那个
        // 拿到 null（采集包里就少了 SKU 这一条证据）。
        lock (_skuLock)
        {
            if (_skuProbed) return _sku;
            if (_ec.Sub("sku") < 0) { _skuProbed = true; return null; }   // 档案没声明 → 不探（别的模具一点不受影响）

            // ⚠️ 失败**不能**结案（2026-11-29 修）：以前不管成没成功都 `_skuProbed = true`，
            //    开机自启时第一次读 `0x0201` 撞上 EC 还没就绪，异常被吞掉后**整个进程
            //    再也不探 SKU** ⇒ 风扇路数永久停在档案那两路，三风扇机（SKU 0x33/0x35）
            //    的 SYS 行再也长不出来，只剩 sys_probe 兜底（冷机风扇不转就永远探不到）。
            //    现在：读成功才结案，失败按退避重试 —— 前 10 次 3 s，之后 60 s，永远可重试。
            var now = Now();
            if (now < _skuNextTry) return _sku;

            try
            {
                var frame = Exchange(EcCommand.Read(Sub("sku")));
                var sku = frame.U32(EcFrame.Dat2);

                // 全 0 帧 / SKU=0 都是"这台还没准备好回话"的形态（EC 刚上电、跨进程
                // 单槽缓冲被顶掉）。没有哪份档案把 0 当有效 SKU，所以按失败重试，
                // 代价只是每 60 s 一次只读往返。
                if (sku == 0) throw new EcTransportException("SKU 读回 0（EC 未就绪）");

                _sku = sku;
                // 同一条回包的 a0 = 固件能力等级（不是回显，见 FwIface 的说明）。
                // 跟 SKU 一起记下来：这条只读一次，不该为它多发一条命令。
                _fwIface = frame.U16(0);
                _skuProbed = true;
                _skuFailures = 0;
                _ec.ApplySku(sku);
            }
            catch
            {
                _sku = null;
                _skuFailures++;
                _skuNextTry = now + (_skuFailures <= 10 ? SkuRetryFast : SkuRetrySlow);
            }
            return _sku;
        }
    }

    /// <summary>SKU 读失败后的密集重试间隔（秒）：覆盖开机那几秒 EC 就绪窗口。</summary>
    private const double SkuRetryFast = 3;

    /// <summary>SKU 读失败多次之后的退避（秒）：一直读不回 SKU 的机器别每拍都敲一次。</summary>
    private const double SkuRetrySlow = 60;

    /// <summary>
    /// **只读一拍 `0x0207`**，取出 SYS 那一路的温度与转速 —— 给「一键采集」用。
    ///
    /// <para>
    /// 为什么需要单独一个入口：采集的转速采样只读 `0x0200` 那一帧，而第三路在另一条子命令里
    /// （a2 = SYS 温度、a3 = SYS 转速）。只数 `0x0200` 的话，三风扇机上永远只能数到两路，
    /// 草案就会把三路写成两路（2026-11-30 查证：草案的 `ec.fans` 恒取 generic 的 2）。
    /// </para>
    /// <para>
    /// 失败 / 这一帧不可信（全 0 = EC 未就绪或单槽被顶掉）一律回 null ——
    /// 采集包里宁可少一段证据，也不能记一条假读数。
    /// </para>
    /// <para>
    /// ⚠️ 这是 `0x0207` 在**未验证档案**上唯一的合法入口（2026-12-07）：常规采样对
    /// <c>verified: false</c> 一条都不发，但"一键采集"要的正是"这台到底认不认这条命令"，
    /// 所以由用户明确发起时放行一次。熔断过（<see cref="_sysBlocked"/>）就不再试。
    /// </para>
    /// </summary>
    public SysProbeSample? ReadSysOneShot()
    {
        if (_ec.SysSub < 0 || _ec.SysLayout.Count == 0) return null;
        if (_sysBlocked is not null) return null;      // 已经证明这台不回话：采集也别再敲

        try
        {
            var tSlot = _ec.SysLayout.TryGetValue("sys_temp", out var ts) ? ts : (EcFrame.Dat2, 1);
            var rSlot = _ec.SysLayout.TryGetValue("fan3_rpm", out var rs) ? rs : (EcFrame.Dat3, 2);

            // 串帧保护（与 ReadStatus 同一套）：`read_gap` 提速之后，连续读两条不同子命令时
            // 固件可能把**上一条**（0x0200）的响应原样返回。那一帧里的数是 CPU 温度 / fan1 转速，
            // 单看数值全都"合理"，记进采集包就是一条假证据（会把两风扇机判成三风扇）。
            // 0x0207 不回显，没法靠回显挡 ⇒ 先读一次 status 当参照：串了就隔一个写间隔重读，
            // 再串就这一拍不要。
            EcFrame? reference = _ec.Sub("status") >= 0
                ? Exchange(EcCommand.Read((ushort)_ec.Sub("status")))
                : null;

            var sf = Exchange(EcCommand.Read((ushort)_ec.SysSub));
            if (reference is { } rf)
            {
                if (SamePayload(sf, rf))
                {
                    sf = Exchange(EcCommand.Read((ushort)_ec.SysSub), _ec.MinGap);
                    if (SamePayload(sf, rf)) return null;
                }
            }

            if (sf.IsAllZero)
            {
                // 全 0 不是"风扇停转"：真停转时 a2 的温度仍在。隔一个写间隔再读一次。
                var again = Exchange(EcCommand.Read((ushort)_ec.SysSub), _ec.MinGap);
                if (again.IsAllZero) return null;
                sf = again;
            }

            // ⚠️ 顺手把**同一拍的 CPU/GPU 温度**和**整帧原始字节**带出去（2026-12-13）：
            //    a2 到底是不是 SYS 温度，只有在采集包里能跟同拍的 CPU/GPU 温度并排比
            //    才判得出来（现场形态：a2 恒等于 GPU 温度）。参照帧本来就读了，不额外发命令。
            long? cpuC = null, gpuC = null;
            if (reference is { } r0)
            {
                if (_ec.Layout.TryGetValue("cpu_temp", out var cs)) cpuC = ValueOf(r0, cs);
                if (_ec.Layout.TryGetValue("gpu_temp", out var gs)) gpuC = ValueOf(r0, gs);
            }

            return new SysProbeSample(ValueOf(sf, tSlot), ValueOf(sf, rSlot), cpuC, gpuC, sf.Hex);
        }
        catch (EcTransportException e) when (e.NoResponse)
        {
            // 采集这一发同样"没应答" ⇒ 熔断（见 _sysBlocked）：这条命令在这台机器上
            // 可能就是会让 EC 停住的那种，别为了补一段证据再敲一次。
            //
            // ⚠️ 只认 NoResponse（2026-12-10 审查）：`EcTransportException` 也用于
            // 「关机中」「原厂在跑」「通道被另一个实例占着」「断路器冷却」「取不到 WMI 实例」
            // —— 那些根本没往通道上发过东西。拿它当"这台不认 0x0207"会一次性永久停读 SYS，
            // 而用户看到的只是"重启控制中心后重试一次"。
            _sysBlocked = e.Message;
            return null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// EC 状态快照（温度 / 转速 / 背光档）。
    /// <para>
    /// ⚠️ 偏移来自机型档案 `ec.layout`。`LayoutVerified=false` 的机型**只回原始字节**，
    /// 不回 cpu_temp/fan*_rpm —— 偏移猜错等于把某个寄存器当温度显示，
    /// 那比"不显示"危险得多（用户定的规矩：宁慢也不显示错的）。
    /// </para>
    /// </summary>
    /// <summary>
    /// `0x0200` 状态读取带固件副作用：本机实测读一次会把 `0x0206`
    /// 从 0 变成 1（进入"自定义接管"状态）。非接管期间读状态后必须恢复自动并复查，
    /// 否则即使用户关掉自定义风扇，轮询又把固件切回接管。接管期间（我们正在写 UFA）保留 1。
    /// 采集/观察/探针调用方（`StatusSideEffectGuard` 返回 false）保持纯读，避免写干扰采样。
    /// </summary>
    private EcFrame ReadStatusFrameGuarded()
    {
        lock (_fanOpLock)
        {
            var canGuard = _ec.Sub("omcc") >= 0
                           && StatusSideEffectGuard?.Invoke() == true;
            var controlling = _fanControlTaken || _oemFanMax
                              || _duty[0] is not null || _duty[1] is not null || _duty[2] is not null;

            uint before = uint.MaxValue;
            if (canGuard && !controlling)
            {
                try
                {
                    var f = Exchange(EcCommand.Read(Sub("omcc")));
                    before = ValueOf(f, (EcFrame.Dat2, 1));
                }
                catch
                {
                    // 读不到原状态就不贸然恢复；按普通读取处理。
                }
            }

            var r = Exchange(EcCommand.Read(Sub("status")));

            if (canGuard && !controlling && before == 0)
            {
                try
                {
                    var action = StatusGuardPolicy.Decide(canGuard, controlling, beforeZero: true,
                                                          _statusGuardUfaCleared, _fanWriteRejected);
                    if (action == StatusGuardAction.ReleaseFanToEc)
                    {
                        ReleaseToEcCore();
                        _statusGuardUfaCleared = true;
                    }
                    else if (action == StatusGuardAction.ClearTakeoverOnly)
                    {
                        SetFanControl(false, escape: true);
                    }
                    var chk = ValueOf(Exchange(EcCommand.Read(Sub("omcc"))), (EcFrame.Dat2, 1));
                    if (chk != 0) WarnStatusGuard($"恢复自动后 0x0206 仍为 {chk}");
                }
                catch (Exception e)
                {
                    WarnStatusGuard(e.Message);
                }
            }

            return r;
        }
    }

    private void WarnStatusGuard(string reason)
    {
        var now = Environment.TickCount64;
        if (now - _statusGuardWarnAt < 60_000) return;
        _statusGuardWarnAt = now;
        Console.Error.WriteLine(
            Loc.T("[ec] 0x0200 状态读取后的自动恢复失败（0x0206 可能保持接管，自定义风扇关闭后需手动交回）：")
            + reason);
    }

    public JsonObject ReadStatus()
    {
        ProbeSkuOnce();       // 顺带定风扇路数（只读、只探一次；档案没声明就什么都不做）

        var r = ReadStatusFrameGuarded();
        var st = new JsonObject { ["raw"] = r.Hex };

        if (_ec.LayoutVerified)
        {
            foreach (var (key, slot) in _ec.Layout)
                st[key] = ValueOf(r, slot);
        }
        else
        {
            st["layout_unverified"] = true;
        }

        // 三风扇机型的 SYS 路：读数**不在这一帧里**，在档案声明的另一条子命令
        // （`ec.cmd.sys_info` = 0x0207 的 a2=温度 / a3=转速）。
        //
        // 依据是 FanControlPortable v3 的 `FanApi.ReadSysInfo`（2026-11-18 反编译核对）：
        //   a0=0xFA00 / a1=519(0x0207) → `sysTemp = (byte)data.a2; sysRpm = (ushort)data.a3;`
        // 原厂只在 SKU 51/52 时读这条。
        //
        // ⚠️ `LayoutVerified` 管的是**偏移表**，与这条命令能不能发是两件事 —— 所以不用它当判据。
        //    判据只有一条（2026-12-08 定）：**验证过有三风扇的那台机器**才发 ——
        //    档案 verified ∧ 型号名命中 `calibrated_for` ∧ 档案自己写了三风扇。
        //    同模具的双风扇机（G16 Pro / G15 / ZERO）一条都不发；靠 SKU 判上来的三路也不发。
        //    理由见 `SysReadPolicy`：这条是原厂"有条件才发"的命令，不认它的固件可能让 EC
        //    等在一条永不完成的命令上，之后整条 ACPI EC 事务链（含关机）一起卡住。
        //    **不再有"探测拍"** —— 靠读 0x0207 反推第三路本身就是拿别人的 EC 去赌。
        // 判据与**写侧**（`SysChannelAllowed` → UFA3）同源：本机可信（含一键采集的档案）
        // ∧ 档案自己声明三风扇 ∧ 命令与布局都在。以前这里多要一条 `calibrated_for`，
        // 于是刚采集完的三风扇机只写 UFA3、不读 0x0207（SYS 圈没温度、曲线不控第三路）。
        var sysWanted = SysReadPolicy.ShouldRead(
            machineTrusted: _device().MachineTrusted,
            profileThreeFans: _device().SysChannelAllowed,
            hasCommand: _ec.SysSub >= 0,
            hasLayout: _ec.SysLayout.Count > 0);

        // 熔断：这条命令一次都没应答过 ⇒ 一拍都不再发（见 _sysBlocked）。
        if (sysWanted && _sysBlocked is not null)
        {
            st["sys_error"] = SysBlockedNote;
            CarryOverSys(st);
            // 下面的读取整段跳过，但 _lastStatus 仍要落盘（见方法末尾）
        }
        else if (sysWanted)
        {
            try
            {
                var sf = Exchange(EcCommand.Read((ushort)_ec.SysSub));

                // 串帧保护（2026-11-18 实测发现）：`read_gap` 提速到 0 之后，连续读两条
                // 不同子命令时固件可能把**上一条**（0x0200）的响应原样返回 ——
                // 现场形态是整条 SYS 帧变成 CPU 温度 / GPU 温度 / fan1 / fan2 转速，
                // 于是 `sys_temp` 变成 CPU 温度、`fan3_rpm` 变成 fan1 转速，全都"看起来合理"。
                // 判据：载荷（偏移 4 起 16 字节）与刚读的 status 帧完全相同且非全零。
                // 发现就隔一个写间隔重读一次；两次都串就这一拍**不给** SYS 读数，
                // 留 `sys_replay` 给排查（宁可少一路，也不显示串来的值）。
                var reuse = false;

                if (SamePayload(sf, r))
                {
                    var again = Exchange(EcCommand.Read((ushort)_ec.SysSub), _ec.MinGap);
                    if (SamePayload(again, r))
                    {
                        reuse = true;
                        st["sys_replay"] = true;
                    }
                    else sf = again;
                }

                // 全 0 帧是"EC 未就绪 / 跨进程单槽缓冲被顶掉"的形态（见 EcFrame.IsAllZero），
                // 不是真的 SYS 停转：真停转时 a2 的温度仍在，整帧不会全零。
                // 0x0207 实测不回显（见 EcEcho 注释），没法靠回显挡，只能这样认。
                if (sf.IsAllZero)
                {
                    reuse = true;
                    st["sys_zero_frame"] = true;
                }

                if (!reuse)
                {
                    // 走到这里的一定是「档案自己声明了三风扇」的那台机器（见 sysWanted），
                    // 不再有"靠读数反推第三路"的探测段 —— 那一段正是把别人 EC 卡住的入口。
                    foreach (var (key, slot) in _ec.SysLayout)
                    {
                        var v = ValueOf(sf, slot);

                        // 物理量程兜底（不是"信不信这条偏移"，是"这个数不可能是它"）：
                        //   SYS 温度 0~125 ℃、转速 0~12000 RPM。
                        // 越界就整条丢掉，让界面画 "--" —— 项目铁律：宁可少一路，不显示错的。
                        // 注意：**不要**因为"它和 GPU 温度一样"就丢（三风扇机上 SYS 贴着 GPU 是正常的）。
                        //
                        // ⚠️ 0 也算越界（2026-12-13）：运行中的机器不会有 0 ℃ 的 SYS 温度，
                        //    那是"这个字节不是温度"的形态（偏移写到别的槽 / 固件没填）。
                        //    与引擎同口径 —— `FanCurveEngine` 只认 `> TempValidLo` 的读数。
                        //
                        // ⚠️ 丢掉必须留证据（2026-12-13 现场）：SYS 温度无效 ⇒ 曲线引擎
                        //    **不控制第三路**（`Step` 要 `temp_sys` 有效才写 UFA3），此时
                        //    `EcHal.SetFans(sys: null)` 让 UFA3 跟 `max(CPU, GPU)` ——
                        //    低负载下 CPU/GPU 都停在曲线首点，于是 SYS 转速恰好等于首点转速，
                        //    界面上表现为「第三个圈有转速、SYS 曲线怎么改都不动」，
                        //    与「这一路没配曲线」长得一模一样，分不出根因。
                        //    原始值记进 `sys_temp_raw`：a2=0 说明偏移错到空字节、a2>125 说明
                        //    这个字节不是温度。**只在越界时出现**，正常机型看不到这个键。
                        if (key is "sys_temp" && (v == 0 || v > 125))
                        {
                            st["sys_temp_raw"] = v;
                            continue;
                        }
                        if (key.Contains("rpm", StringComparison.Ordinal) && v > 12000)
                        {
                            st["fan3_rpm_raw"] = v;
                            continue;
                        }

                        st[key] = v;
                    }
                    _lastRealSysTs = Now();
                }
            }
            catch (Exception e)
            {
                // SYS 读不到不能把整份快照搞掉：CPU/GPU 两路是好的，曲线还要靠它们。
                st["sys_error"] = e.Message;

                // ★ 传输层**且真的没应答** = 这条 `0x0207` 一个字节都没回（超时 / COM 异常）。
                //   这条命令在原厂那里只对自己认得的 SKU 发 —— 别的固件可能压根没实现它，
                //   甚至会在 EC 里等一个永远不来的条件（那就是关机卡住的来源）。
                //   所以第一次没应答就切断：这一轮进程内永久停读 SYS。
                //   ⚠️ 只有"没应答"才熔断：脏帧 / 全 0 帧说明 EC 回了话，照旧沿用。
                //   ⚠️ 「通道被占 / 关机中 / 原厂在跑 / 断路器冷却」也抛 EcTransportException，
                //      但那条命令根本没发出去 —— 拿它熔断等于被别人的活动永久停掉 SYS 路（2026-12-10）。
                if (e is EcTransportException { NoResponse: true })
                {
                    if (_sysBlocked is null)
                        Console.Error.WriteLine(Loc.T($"[ec] 0x{_ec.SysSub:X4} 没有得到应答（{e.Message}）：")
                                                + Loc.T("已停止读取 SYS 路，重启控制中心后重试一次"));
                    _sysBlocked = e.Message;
                }
            }

            // 这一拍没拿到真读数时沿用上次值，别让第三个转速圈闪一下归零。
            CarryOverSys(st);
        }

        _lastStatus = new EcStatusSample(st, Now());
        return st;
    }

    /// <summary>
    /// 按 layout 里的长度取一个值（1 字节 / 2 字节会**掩码**，4 字节走 U32）。
    ///
    /// 为什么不能一律 U32：`0x0207` 的 SYS 温度只占 a2 的低 1 字节、转速只占 a3 的低
    /// 2 字节，高位是固件留的脏数据。按 4 字节整读，脏位会被算进温度/转速里。
    /// 本机 `layout` 里所有项都是 4 字节，走 `_ =>` 那一支，读法与改动前逐字节一致。
    /// </summary>
    private static uint ValueOf(EcFrame f, (int Offset, int Length) slot) => slot.Length switch
    {
        1 => f[slot.Offset],
        2 => (uint)(f[slot.Offset] | (f[slot.Offset + 1] << 8)),
        3 => f.U32(slot.Offset) & 0xFFFFFFu,
        _ => f.U32(slot.Offset),
    };

    /// <summary>
    /// 两张响应帧的**载荷**是否一模一样（偏移 4 起 16 字节 = a2..a5），且不是全零。
    ///
    /// <para>
    /// 用来识别"固件把上一条命令的响应又返回来一次"（串帧）。为什么要排除全零：
    /// 两风扇机型上 SYS 帧本来就是一片 0，全零相等判断不出任何东西，会误判成串帧
    /// 反而把正常的 0 值丢掉。前 4 字节（组号 + 子命令回显）不参与比较 —— 它们本来
    /// 就该不同（0xFA00 00 02 vs 0xFA00 00 07）。
    /// </para>
    /// </summary>
    private static bool SamePayload(EcFrame a, EcFrame b)
    {
        var nonZero = false;
        for (var i = 4; i < 20; i++)
        {
            if (a[i] != b[i]) return false;
            if (a[i] != 0) nonZero = true;
        }
        return nonZero;
    }

    /// <summary>
    /// SYS 路这一拍没拿到真读数（串帧 / 全 0 帧 / 异常）时沿用上次真读数（2026-11-19）。
    /// </summary>
    private void CarryOverSys(JsonObject st)
    {
        // st 里没有 fan3_rpm ⇒ UI 的 SetRpm(null) 把第三个圈归零、数字变 "--"，
        // 下一拍读到真值又扫回来 —— 用户看到的就是"圈突然变 0 又恢复"。
        // 年龄从**最后一次真读到**算起，不能用 普通帧时间戳：那个每拍都会刷新，
        // EC 真挂了会被无限续命，旧转速永远显示下去（宁可 "--"，不显示错的）。
        if (_lastStatus is not { } previous || _lastRealSysTs <= 0) return;
        if (Now() - _lastRealSysTs > 5.0) return;

        foreach (var key in new[] { "sys_temp", "fan3_rpm" })
        {
            if (st[key] is not null) continue;
            if (previous.Reading(key) is { } old) st[key] = old;
        }
    }

    /// <summary>
    /// 上一次 <see cref="ReadStatus"/> 的结果（快照，不发 WMI）。
    /// <para>
    /// ⚠️ <paramref name="maxAge"/> 必须由**控制类**调用方传：EC 读连续失败时
    /// <c>_lastStatus</c> 永远不会被覆盖，旧签名于是把"十分钟前的温度"当真值返回，
    /// 风扇曲线按冻结温度算占空比（45 °C 的旧值 ⇒ 实际 95 °C 还在 30%）。
    /// 超时返回 null，由调用方降级。
    /// </para>
    /// </summary>
    public EcStatusSample? CachedSample(TimeSpan maxAge)
    {
        var sample = _lastStatus;
        return sample is not null && sample.IsFresh(Now(), maxAge) ? sample : null;
    }

    public JsonObject? CachedStatus(TimeSpan? maxAge = null)
        => (maxAge is { } limit ? CachedSample(limit) : _lastStatus)?.ToJson();


    /// <summary>
    /// 按机型档案的 layout 读状态里的单个字段。**长度按档案声明走 <see cref="ValueOf"/>**，
    /// 与 <see cref="ReadStatus"/> 同一个口径：档案把 `backlight_level` 标成 1 字节时，
    /// 整读 4 字节会把固件留在高位的脏数据算进数值（自检于是拿一个假"原档位"去比较，
    /// 报"写入未生效 / 没还原"）。现有档案的 layout 全是 4 字节，两种读法逐字节一致。
    /// ⚠️ 档案没标定就直接抛，让上层走"读不到 → 整行隐藏"。
    /// </summary>
    private uint ReadStatusField(string key)
    {
        if (!_ec.Layout.TryGetValue(key, out var slot))
            throw new InvalidOperationException($"机型档案没有定义 {key} 的读数偏移");
        return ValueOf(Exchange(EcCommand.Read(Sub("status"))), slot);
    }

    /// <summary>
    /// 现读一次 EC 里的键盘背光档位（0/1/2）。机型档案没定义该字段或读失败时抛。
    ///
    /// 为什么要有它（自动熄灯恢复）：恢复前要确认"灯是不是已经被用户自己点亮了"，不能用
    /// 采样快照缓存 —— 快照可能是熄灯写落地之前那一拍读到的旧档位，会把"灯还黑着"误判成
    /// "用户已经点亮"，于是清掉自动熄灯状态一个字节都不写，键盘一直黑着直到重启程序。
    /// </summary>
    public int ReadBacklightLevel()
        => (int)Math.Clamp(ReadStatusField("backlight_level"), 0u, 2u);

    /// <summary>读 EC 的 APMD（当前性能模式值）。读组无副作用。</summary>
    /// <param name="gap">
    /// 显式间隔（秒）。只给"写后读回"用：那时上一条是写，通道按写间隔等，
    /// 传档案 <c>min_gap</c> 就能把"等多久"钉在实测落地时间上。
    /// </param>
    public uint ReadPerfApmd(double? gap = null)
        => Exchange(EcCommand.Read(Sub("perf")), gap).U32(EcFrame.Dat2);

    /// <summary>
    /// 原厂控制中心记录的「插电时最后选的档」（注册表 `ModeBeforeDC`，值同 APMD 0/1/2）。
    /// 本程序 `last_mode` 为空时用来沿用原厂最后档；键/值缺失（非 NL5 或没装原厂）返回 null。
    /// 只读注册表，不碰 EC，不需要原厂在运行。
    /// </summary>
    public uint? ReadOemPerfApmd() => OemModeRegistry.Read();

    /// <summary>把当前 APMD 翻成 presets.perf.modes 的键名（认不出返回 null）。</summary>
    public (string? Key, uint Apmd) PerfModeKey(uint apmd)
    {
        // ⚠️ 必须持模型锁枚举：`JsonObject` 不是线程安全的，而这条读数每 500ms 跑一次，
        //    同时 HTTP 线程可能在 `perf.modes` 上增删键（首次调「自定义」灯效会
        //    `EnsureMode` 加一个 custom 档、背光写入会 Remove/Add `light`）。
        //    不锁就会 `Collection was modified` ⇒ 整帧快照被换成 {"error":…}（界面当帧断线）。
        var store = _model;
        if (store is null) return (null, apmd);
        lock (store.SyncRoot)
        {
            if (store.Presets["perf"]?["modes"] is not JsonObject modes) return (null, apmd);
            foreach (var (k, v) in modes)
            {
                if (v is JsonObject o && o["apmd"] is JsonNode n
                    && Bounds.TryToDouble(n, out var val) && (uint)val == apmd)
                    return (k, apmd);
            }
        }
        return (null, apmd);
    }

    public JsonObject ReadGfxMode()
        => new() { ["gfx_mode"] = Exchange(EcCommand.Read(Sub("gfx"))).U32(EcFrame.Dat2) };

    /// <summary>
    /// 显卡模式的**读探针**：比 <see cref="ReadGfxMode"/> 多留原始帧与 DAT4。
    /// 纯读（读组 0xFA00），不要 arm、不看总闸、不碰写入。
    ///
    /// 用途只有一个：机型适配时把"这台 EC 说不说得出当前模式"当成证据写进采集包
    /// （见 `App/GfxProbe.cs`）。⚠️ 它读的是**上次开机生效**的模式，而且 DSDT 里
    /// 这个值是从 `SAPD` 映射来的 —— 读到 1/2/3 不等于"这台能切"，别拿它开写权限。
    /// </summary>
    public JsonObject ReadGfxProbe()
    {
        var f = Exchange(EcCommand.Read(Sub("gfx")));
        return new JsonObject
        {
            ["raw"] = f.Hex,
            ["gfx_mode"] = f.U32(EcFrame.Dat2),
            ["dat4"] = f.U32(EcFrame.Dat4),
        };
    }

    /// <summary>读 ENTP / AWMI（读组 0x0202）。纯读，无副作用。</summary>
    public JsonObject ReadPerfEntp()
    {
        var r = Exchange(EcCommand.Read(Sub("read_perf")));
        return new JsonObject
        {
            ["entp"] = r.U32(EcFrame.Dat2),
            ["awmi"] = r.U32(EcFrame.Dat3),
        };
    }

    /// <summary>
    /// 读 `0x0202` 的能力位帧（原厂 `GetHardwareStatus` 用的就是这一帧）。纯读。
    ///
    /// 槽位对应（反编译 ControlCenter v3.0.0.25 实证）：`Dat4 == 2` ⇒ 支持高刷、
    /// `Dat5` = **摄像头状态**、`Dat6 == 2` ⇒ 支持独显直连。
    /// ⚠️ 这三位的"支持"语义只在本机验过一半：本机 Dat6 读 1 而机器正跑在独显直连，
    /// 这块 BIOS 没把这位填成 2 —— 所以它们只能当**单向证据**，不能反过来判"不支持"。
    /// </summary>
    public JsonObject ReadHardwareStatus()
    {
        var f = Exchange(EcCommand.Read(Sub("read_perf")));
        return new JsonObject
        {
            ["raw"] = f.Hex,
            ["hsr"] = f.U32(EcFrame.Dat4),
            ["camera"] = f.U32(EcFrame.Dat5),
            ["dds"] = f.U32(EcFrame.Dat6),
        };
    }

    /// <summary>读 VGAT / RPM5（读组 0x0207）。纯读。</summary>
    public JsonObject ReadGpuRpm()
    {
        var r = Exchange(EcCommand.Read(Sub("gpu_info")));
        return new JsonObject
        {
            ["vgat"] = r.U32(EcFrame.Dat2),
            ["rpm5"] = r.U32(EcFrame.Dat3),
        };
    }

    /// <summary>
    /// 读固件的**风扇控制权标志**（`0x0206` 的 a2）。纯读，只用于排查。
    ///
    /// <para>
    /// 语义来自 FanControlPortable v3（`ReadFanControlStatus`）：`1` = 软件接管（UFA 生效），
    /// `0` = 交回固件。我们自己发的那一半在 <see cref="SetFanControl"/>（接管前写 1）。
    /// </para>
    /// <para>
    /// ⚠️ 本机实测（两风扇 NL5，原厂 daemon 在跑）：读回**恒为 1**，写 0 之后也立刻变回 1 ——
    /// daemon 每轮都会把它保持成 1。所以这个值只能当"当前是谁在管"的参考，
    /// 不能拿它判断"我们的 UFA 有没有生效"。
    /// </para>
    /// </summary>
    public JsonObject ReadFanControlFlag()
    {
        if (_ec.Sub("omcc") < 0)
            throw new InvalidOperationException("机型档案没有声明 ec.cmd.omcc，无法读风扇控制权");

        var f = Exchange(EcCommand.Read(Sub("omcc")));
        return new JsonObject
        {
            ["flag"] = ValueOf(f, (EcFrame.Dat2, 1)),   // 低 1 字节；高位是固件留的脏数据
            ["raw"] = f.Hex,
        };
    }

    /// <summary>
    /// 读固件**自己那套默认曲线的编号**（`0x0205` 的 a2）。纯读，只用于采集与旁证。
    ///
    /// <para>
    /// 语义来自反编译原厂 ControlCenter 3.0.0.12 的 <c>GetDefaultFanData()</c>：
    /// 它读这条，`0` 用 NLXB 那套默认曲线、`1` 用 NLZD 的（两套硬编码在它代码里），
    /// **其它值没有分支**。所以这个数字是"固件默认曲线表编号"，不是型号、也不是档位。
    /// </para>
    /// <para>
    /// ⚠️ 本机实测（2026-12-03，隐星 G16 Pro / DP241 BIOS）读回 <b>5</b> —— 原厂那个
    /// `switch (0 / 1)` 落到它的默认分支，说明**别按 0/1 给人家安型号**：
    /// 这只说明"这台用的是第 5 张表"，表里是什么原厂没写、我们也不猜。
    /// 之所以值得记：它和 SKU、风扇路数是互证的第三票，采到别的机型时能一眼看出
    /// "同一块板换了固件表"还是"换了板"。
    /// </para>
    /// <para>
    /// ⚠️ 只写不读的另一半：`0x0205` 的**写**侧是三路 UFA（见 <see cref="SetFans"/>），
    /// 读回来的 a2 与 UFA 无关 —— 别拿它当"当前转速是多少"。
    /// ⚠️ 档案没声明 `ec.cmd.fan` 时不探（别的模具连这条命令都不一定有）。
    /// </para>
    /// </summary>
    public JsonObject ReadFanDefaultCurve()
    {
        if (_ec.Sub("fan") < 0)
            throw new InvalidOperationException("机型档案没有声明 ec.cmd.fan，无法读默认曲线编号");

        var f = Exchange(EcCommand.Read(Sub("fan")));
        return new JsonObject
        {
            ["id"] = ValueOf(f, (EcFrame.Dat2, 1)),
            ["raw"] = f.Hex,
        };
    }

    // ================================================================ 写

    /// <summary>
    /// 把 EC 的风扇控制权标成「软件接管」（`0x0206` 的 a2 = 1）。
    ///
    /// <para>
    /// 依据是 FanControlPortable v3（2026-11-18 反编译核对）：`TakeoverFan()` 在写第一条
    /// UFA **之前**先 `WriteFanControlStatus(1)`；`RestoreAuto()` 则写 `0` 再下发
    /// `255,255,255`。也就是说 `0x0205` 的 UFA 只有在控制权被标成 1 时才稳定生效，
    /// 0 是"交回固件"的那一半。
    /// </para>
    /// <para>
    /// ⚠️ 本机实测（两风扇 NL5）：**原厂 daemon 在跑时** `0x0206` 读回 a2 恒为 1 ——
    /// daemon 每 5 秒会把标志和 UFA 一起刷回去，那时这条写只是**幂等的确认**。
    /// 把 daemon 停掉之后它就是真的开关：写 0 之后紧跟 UFA=0xFF 才会真的交回
    /// （见 <see cref="ReleaseToEc"/>，2026-11-18 实测）。
    /// </para>
    /// <para>
    /// ⚠️ 这里内部调 <see cref="Arm"/> 是刻意的：`0x0206` 在档案里是 confirm_required，
    /// 但这一个 arm 由"用户已经打开了自定义风扇 / 手动转速"这个动作派生，不是裸调试写。
    /// 一次 arm 只够一次写（见 <see cref="Armed"/>），不会留下长期授权。
    /// </para>
    /// </summary>
    public JsonObject SetFanControl(bool takeOver, bool escape = false)
        => SetFanControlCore(takeOver, escape, false);

    private JsonObject SetFanControlCore(bool takeOver, bool escape, bool maximum)
    {
        var sub = Sub("omcc");
        Arm(sub, ttl: 5);
        var f = Exchange(EcCommand.Write(sub, EcArgs.FromD0(takeOver ? 1u : 0u)), _ec.MinGap,
                         escape: escape, takeover: takeOver ? maximum : null);
        lock (_fanCtlLock) _fanControlTaken = takeOver;

        return new JsonObject
        {
            ["ok"] = true,
            ["flag"] = takeOver ? 1 : 0,
            ["resp"] = f.Hex,
        };
    }

    /// <summary>
    /// 第一次下发 UFA 之前，把控制权标成 1（见 <see cref="SetFanControl"/>）。**幂等、失败不致命**。
    ///
    /// <para>
    /// 为什么要"第一次"而不是每拍：这条命令改的是控制权状态，不是转速；重复发只是多一次
    /// WMI 往返 + 多一次 EC 写。曲线每 5 秒一发，绑在里面会让每拍多花 ~0.5 秒。
    /// </para>
    /// <para>
    /// 失败时**只放过标志**，照样去写 UFA：老机器/固件可能不认 0x0206，
    /// 这时 UFA 依然是唯一可用的控制手段（本机历史上就是这么工作的）。
    /// 但"写入被拒（总闸/权限）"要原样抛出去 —— 那是确定性失败，上层必须自停。
    /// </para>
    /// </summary>
    private void EnsureFanControl(bool maximum)
    {
        bool taken;
        lock (_fanCtlLock) taken = _fanControlTaken;
        if (taken || _ec.Sub("omcc") < 0)
        {
            BeforeFanTakeover?.Invoke(maximum);
            return;
        }

        try
        {
            SetFanControlCore(true, false, maximum);
        }
        catch (WriteDeniedException)
        {
            throw;
        }
        catch (EcTransportException)
        {
            throw;      // 已经是"通道这一发没成"，别把它再包一层
        }
        catch (Exception e)
        {
            // ⚠️ **失败就绝不能再写 UFA**（2026-12-10 改；旧写法是 catch 掉之后照样写）。
            //
            // 原厂 2026-12-09 抓包里 5 次接管全是 `0x0206=1` → `0x0205`，顺序是固件状态机
            // 的要求。只写 UFA 不立标志 = 在 EC 里留一个"转速生效了、但没人声明接管"的
            // 半状态：风扇钉在那个值上、原厂控制台启动时以为被第三方接管（风扇页初始化
            // 走不通，表现是白屏）、关机时固件等一个不会来的交还（表现是关机慢）。
            //
            // 旧注释说"老机器可能不认 0x0206，UFA 依然是唯一可用的控制手段" —— 这个前提
            // 站不住：0x0206 和 0x0205 同属 0xFB00 写组，认 UFA 的固件不会单独不认接管标志；
            // 真不认的时候，写进去的 UFA 同样不生效。宁可这一次不接管（上层如实记失败），
            // 也不能留半条状态在 EC 里。
            throw new EcTransportException(
                "风扇接管标志 0x0206=1 写不进去（" + e.Message + "）：已放弃本次下发，"
                + "不在没有接管标志的情况下写转速。", e);
        }
    }

    /// <summary>
    /// 铺一帧三路 UFA（`0x0205` 是一帧三路的命令，少给一路 = 那一路写 0 = **停转**）。
    ///
    /// <para>
    /// 先用通用槽表整体填 **255**（= 这一路别动），再按档案 `ec.fan_slots` 覆盖点名的那几路。
    /// 为什么要这一步：`EcArgs.Empty` 是全 0，而档案的 `fan_slots` 可以被「一键采集」按
    /// 原厂实际写帧改短（<c>AdoptGuide</c> 观察到几路就写几路）—— 少列的那一路于是被写成 0。
    /// 采集报告对用户承诺的正是"没写到的按 255 处理"，写侧必须做同一件事。
    /// </para>
    /// <para>
    /// 档案三路齐全时（现有机型都是），逐字节行为与改动前完全一致。
    /// </para>
    /// </summary>
    private EcArgs FanUfa(params uint[] duties)
    {
        var args = EcArgs.Empty;
        foreach (var slot in EcSpec.GenericFanSlots) args = args.With(slot, 255u);
        var slots = _ec.FanSlots.Take(duties.Length).ToList();
        for (var i = 0; i < slots.Count; i++) args = args.With(slots[i], duties[i]);
        return args;
    }

    /// <summary>
    /// **把风扇交回 EC 固件**（`POST /api/fancurve/enabled {enabled:false}` 的落点）。
    ///
    /// <para>
    /// 两步，**顺序不能反、也不能只做一半**（2026-11-18 本机实证，原厂 daemon 已停、
    /// 曲线引擎停写，逐条对比）：
    /// <list type="number">
    /// <item>`0x0206 = 0` —— 清掉"软件接管"标志；</item>
    /// <item>`0x0205` 三路 UFA = **`0xFF`** —— 清掉目标转速。</item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// 实测三组对照（钉 30% ≈ 1500 RPM，CPU 72~78 ℃）：
    /// <code>
    /// 只写 0x0206=0          → 1500 RPM 纹丝不动    （不清 UFA = 没交回）
    /// 只写 UFA=0xFF          → 5000 RPM 满转        （手动态下 0xFF 是 100%，不是"忽略"）
    /// 0x0206=0 然后 UFA=FF   → 8 秒内 1497 → 3802   （回到 EC 自己的温度曲线）✅
    /// </code>
    /// 第三组就是 CCLite（control-center-lite）`FanService.Enable(false)` 的做法，
    /// 也是 docs/PROTOCOL.md 里「`0xFF` = 忽略、保持原值」那条的**反例** ——
    /// 那条是在"没清标志"的手动态下测的，看到的是 100% 钳位的另一面。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 失败语义：`0x0206` 写不进去（总闸/权限/固件不认）时**绝不写 `0xFF`** ——
    /// 那一刻 `0xFF` 等于把风扇拉到 100%，正是"交回"的反面。宁可停在"我们不再写"，
    /// 由调用方如实报"已停写，但 EC 里还留着上一次的转速"。
    /// </para>
    /// </summary>
    public JsonObject ReleaseToEc()
    {
        lock (_fanOpLock) return ReleaseToEcCore();
    }

    /// <summary>
    /// 接管心跳前清掉「0x0206 已写过」的进程内缓存，让下一次 <see cref="SetFans"/>
    /// 重新走 <see cref="EnsureFanControl"/> 并写 <c>0x0206=1</c>。
    /// 固件或睡眠唤醒可能把接管标志和 UFA 目标一起清掉，只在缓存为真时写 UFA 不会恢复接管。
    /// </summary>
    public void ResetFanControlCache()
    {
        lock (_fanCtlLock) _fanControlTaken = false;
    }

    private JsonObject ReleaseToEcCore()
    {
        var fanSub = Sub("fan");
        if (fanSub < 0)
            throw new InvalidOperationException("机型档案没有声明 ec.cmd.fan，无法交回风扇");

        // ① 先清接管标志。这一步失败就整件事失败（理由见上面的失败语义）。
        //    ⚠️ escape = true：交还是**恢复动作**，机型未验证那道闸门不该挡它，
        //    否则采集一结束就再也没有第二次机会把风扇交回去（见 GmWmi.GateHard）。
        //    「原厂在跑 / 关机中」那道硬闸门照样有效，绕不过。
        SetFanControl(false, escape: true);   // 内部 arm；被拒时抛 WriteDeniedException

        // ② 三路 UFA 全写 0xFF（= 交回值）。按槽名写，与 SetFans 同一个映射。
        var args = FanUfa(0xFF, 0xFF, 0xFF);
        var f = Exchange(EcCommand.Write(fanSub, args), _ec.MinGap, escape: true);

        // 交回后回读接管标志：写命令成功只代表 WMI 收下这一帧，只有明确读到 0 才算固件放手。
        // 三路 UFA 是只写字段（读侧 a2 是默认曲线编号），能读回的确认证据是 0x0206 的 a2。
        // 读到非 0 时不删占用租约、不报"已确认"，交给恢复代理或下次启动继续交回。
        var verify = FanReleaseVerify.Unverifiable;
        if (_ec.Sub("omcc") >= 0)
        {
            try
            {
                var flag = ReadFanControlFlag()["flag"] is JsonValue jv && jv.TryGetValue<int>(out var v)
                    ? v : (int?)null;
                verify = FanReleaseVerifyPolicy.Evaluate(flag);
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(Loc.T("[ec] 交回后读接管标志失败（沿用写命令结果）：") + e.Message);
            }
        }
        if (verify == FanReleaseVerify.NotCleared)
            Console.Error.WriteLine(Loc.T("[ec] 交回后回读接管标志仍立着：EC 未确认交回，保留占用租约待恢复"));

        // 交回之后 EC 里不再有"我们钉的值"，对外别再报 DutyApplied
        _duty = [null, null, null];
        OemFanMax = false;
        if (FanReleaseVerifyPolicy.ReleaseCompleted(verify))
            AfterFanRelease?.Invoke();

        return new JsonObject
        {
            ["ok"] = true,
            ["released"] = true,
            ["release_verified"] = verify == FanReleaseVerify.Confirmed,
            ["duty"] = 0xFF,
            ["resp"] = f.Hex,
        };
    }

    /// <summary>
    /// UFA 写失败后的补救：把控制权交回固件（`0x0206=0` + UFA=`0xFF`），**失败不抛**。
    ///
    /// <para>
    /// ZERO NLZE 的单台采集现场：`0x0206=1` 写成功了，随后每一发 `0x0205` 都是
    /// `ManagementException: 常规故障`。旧写法让异常直接冒出去，EC 里就留着 OMCC=1 却没有任何
    /// 目标转速 —— 固件已经停掉自己的曲线，风扇卡在旧值 / 不再跟随温度，而 `_duty` 是 null，
    /// 退出时的 `Stop(release:true)` 也不会来交回，只能重启。
    /// </para>
    /// <para>
    /// 交回本身也可能失败（固件不认 UFA 时 `0x0205=0xFF` 同样会失败，但 `0x0206=0` 一般能清掉
    /// 接管标志）；无论成败都只记一行日志，**不掩盖原始异常**。档案没声明 `ec.cmd.omcc` 时
    /// 接管标志从未立起来，没有半状态可清，直接返回。
    /// </para>
    /// </summary>
    private void TryReleaseAfterFailedFanWrite()
    {
        if (_ec.Sub("omcc") < 0) return;

        try
        {
            ReleaseToEcCore();
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(
                Loc.T("[ec] UFA 写失败后交回固件也失败（EC 里的接管标志只能靠重启/睡眠唤醒复位）：") + e.Message);
        }
    }

    /// <summary>
    /// UFA 写失败是否是固件/驱动层明确拒绝（WMI ManagementException），而不是偶发超时。
    /// 固件把 `0x0205` 写分支留空或直接报「常规故障」属于前者，继续重试没有意义。
    /// </summary>
    private static bool IsWmiFanWriteRejected(Exception e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
            if (x is System.Management.ManagementException) return true;
        return false;
    }

    /// <summary>
    /// 手动风扇百分比。
    /// <para>
    /// ⚠️ **写 0 是停转，不是交回自动**（2026-10-13 二次实证：3500 RPM → 0，EC 不接管）。
    /// 所以所有 0 / null 一律钳到 `presets.fan.min_duty`（默认 30）。
    /// 但钳到 30 也只是"不停转"，EC 拿到非零 UFA 后会一直照这个值转
    /// （实测 84 °C 下 30% ≈ 1500 RPM 锁死数小时）。
    /// 「恢复自动」有两条：切到软件曲线（曲线接管），或 **<see cref="ReleaseToEc"/>**
    /// （`0x0206=0` + 三路 UFA=`0xFF`，几秒内真回到固件自己的温度曲线 —— 2026-11-18 实测）。
    /// </para>
    /// </summary>
    public JsonObject SetFans(int? cpu = null, int? gpu = null, int? sys = null)
    {
        lock (_fanOpLock) return SetFansCore(cpu, gpu, sys);
    }

    private JsonObject SetFansCore(int? cpu, int? gpu, int? sys)
    {
        if (FanWriteGate?.Invoke() is { } fanGate)
            throw new WriteDeniedException(fanGate);
        if (_fanWriteRejected)
            throw new WriteDeniedException("本机固件已拒绝风扇写入（0x0205），本会话不再重试；重启控制中心后可重试");

        var lo = Bounds.Clamp("fan_duty",
            _model?.Get("fan", "min_duty") is JsonNode n && Bounds.TryToDouble(n, out var v) ? v : 30);

        int Pick(int? x, int i)
        {
            if (x is null)
            {
                var prev = _duty[i];
                return prev is > 0 ? prev.Value : lo;
            }
            var rounded = (int)Math.Round((double)x.Value, MidpointRounding.ToEven);
            return Math.Max(lo, Math.Min(100, rounded));
        }

        var d0 = Pick(cpu, 0);
        var d1 = Pick(gpu, 1);
        var d2 = Pick(sys, 2);

        // SYS 槽（UFA3）只有「档案自己声明三风扇」的那台机器才给目标转速（见
        // `Device.SysChannelAllowed`）；其余一律 255。
        //
        // ① 三风扇机型：软件曲线只算 CPU / GPU 两路，SYS 不能被动挨写 ——
        //    传 null 时 `Pick` 会取"上一次的值，没有就 min_duty(30%)"，等于把系统风扇
        //    钉在 30%。给它一条明确的规则：**跟最热的那一路**。
        // ② 双风扇 / 靠 SKU 判上来的三路（同模具的别的型号）：写 **255**（= 忽略）。
        //    原厂非三风扇分支就是 `SetFanSpeedWMI(CPU, GPU, 255)`。
        //    ⚠️ `0x0205` 是**一帧三路**的命令，没法只发两路；255 就是固件语义里的
        //    "这一路别动"。绝不能少给一个槽位 —— 那一位是 0，而 0 = 停转。
        // ⚠️ 判据只看**机器**，不看调用方有没有传 sys（2026-12-10 审查）：
        //    `POST /api/ec/fan` 直接调本方法，绕过了 `EcFanHardware` 那句
        //    `if (ec.Fans < 3) sys = null`。只在 `sys is null` 时才套这条规则，
        //    等于给未验证的机器留了一个"显式传个转速就能往 UFA3 写真值"的后门。
        var sysAllowed = SysChannelAllowed;
        if (!sysAllowed) d2 = 255;
        else if (sys is null) d2 = Math.Max(d0, d1);

        // ⚠️ 三个 UFA 落在哪个参数槽由机型档案 `ec.fan_slots` 决定
        //    （通用表 = ["d0","a","d2"]，换机型只改 json，不动代码）。
        //    按槽名写入，而不是按位置传参 —— 位置参数下 d1 会被 a 覆盖，
        //    表现为"左风扇满转、右风扇不动"，编译期发现不了。
        var args = FanUfa((uint)d0, (uint)d1, (uint)d2);

        // 先把子命令号取出来：档案没声明 ec.cmd.fan 时在这里就抛，别等接管标志立完才发现写不出去。
        var fanSub = Sub("fan");

        // 先标控制权再写 UFA（参考实现 TakeoverFan 的顺序：0x0206=1 → 0x0205）。
        // 这一步只在本次进程**第一次**下发时真发一次，之后是纯内存判断。
        EnsureFanControl(maximum: false);

        try
        {
            Exchange(EcCommand.Write(fanSub, args));
        }
        catch (Exception e)
        {
            // 接管标志已经立起来、UFA 却没写进去 ⇒ 不能把 EC 留在「OMCC=1 但没有目标转速」
            // 的半状态：固件已经停掉自己的曲线，风扇会卡在旧值或不再跟随温度
            // （ZERO NLZE 的单台采集：0x0206=1 写进去了，0x0205 每次都是「常规故障」）。
            // WMI 明确拒绝（ManagementException）说明该固件不认 UFA：本会话标死，
            // 曲线立即自停并关闭总开关，不再每拍重试；超时类异常保留原有重试语义。
            if (IsWmiFanWriteRejected(e)
                && ++_fanWriteRejectStreak >= FanWriteRejectThreshold)
                _fanWriteRejected = true;
            // 尽力把控制权交回固件；交回也失败就不管了 —— 原始异常更重要，残留只能靠重启复位。
            TryReleaseAfterFailedFanWrite();
            throw;
        }

        // 成功一次就清零连续拒绝计数（EC 瞬时卡住恢复后不该被累计成"不认 UFA"）。
        _fanWriteRejectStreak = 0;
        // ⚠️ 只有**写成功之后**才更新 _duty：先记后写会让 WMI 瞬时故障时的
        //    DutyApplied 对外撒谎（界面显示"风扇停在 55%"，EC 里其实是上一次的值）。
        // ⚠️ UFA3 的 255 是「这一路别动」，不是 255% 转速：不允许碰第三路时记 null，
        //    免得 applied_duty_sys / 状态胶囊把它当成手动写入的转速显示出来。
        _duty = [d0, d1, sysAllowed ? d2 : null];
        OemFanMax = false;          // 正常手动/曲线接管了，临时满转态结束
        return new JsonObject { ["ok"] = true, ["fan1"] = d0, ["fan2"] = d1, ["fan3"] = d2 };
    }

    /// <summary>
    /// 睡眠唤醒后**重置进程内的风扇状态**，**不写 EC**。
    ///
    /// <para>
    /// S3 醒来 EC 会重新初始化，`0x0205` 钉的转速不会被保留 —— 所以那些"我们以为 EC 里还钉着"
    /// 的内存状态必须作废：
    /// <list type="number">
    /// <item><b>临时满转</b>：留着 `OemFanMax` / `_duty=100`，界面会继续写「恢复自动」
    /// 「最大转速（临时）」，而风扇早在按固件曲线跑了 —— 显示假话（用户对这条零容忍）。</item>
    /// <item><b>接管标志</b>：`0x0206` 也可能跟着被清成 0（PROTOCOL 只验证过"原厂 daemon 在场时
    /// 恒为 1"，唤醒后的真实值没有实测）。这里**无条件**让它下次写 UFA 前重标一次 1 ——
    /// 幂等，代价只是唤醒后曲线第一笔多一条命令（约 0.5 s 往返）；不重标的后果是
    /// "曲线显示运行中、风扇却不跟"（实测 OMCC=0 时写 100 只维持约 8 秒）。</item>
    /// </list>
    /// </para>
    ///
    /// <para>
    /// ⚠️ 别拿它替代 <see cref="ReleaseToEc"/>：主动交回必须真的发 `0x0206=0` + UFA=0xFF。
    /// ⚠️ `_duty` 只在临时满转时清：曲线还在跑时那笔值仍代表 EC 里的现状（下一拍就会刷新），
    /// 提前清掉会让 `Stop(release:true)` 误判"没写过、不用交回"。
    /// </para>
    /// </summary>
    public void OnSystemResume()
    {
        lock (_fanOpLock) OnSystemResumeCore();
    }

    private void OnSystemResumeCore()
    {
        if (OemFanMax)
        {
            OemFanMax = false;
            _duty = [null, null, null];
        }
        lock (_fanCtlLock) _fanControlTaken = false;
    }

    /// <summary>
    /// 「最大转速」在**未开启自定义风扇**时的那一半：临时接管 + 三路满转。
    ///
    /// <para>
    /// 2026-11-25 本机实测（固件模式、原厂 daemon 未跑），"原厂 max"不能只写 UFA：
    /// <code>
    /// 只写 0x0205 = 0xFF          → 3348 RPM 纹丝不动，随后随温度走（EC 当成"保持/忽略"）
    /// 只写 0x0205 = 100           → 冲到 5002，约 8 秒后自己回落到 3648（固件拿回去了）
    /// 0x0206=1 + 0x0205 = 100     → 持久 5002 / 4845 满转 ✅
    /// </code>
    /// 结论：不接管就拉不到满转 —— EC 只在 `0x0206=1` 时认 UFA。所以这里跟
    /// <see cref="SetFans"/> 走同一条接管前置（<see cref="EnsureFanControl"/>），
    /// 区别只在**不动曲线开关、不动 `presets.fan.mode`、不动滑块**：
    /// 用户关着自定义风扇时点一下 = 借一下控制权拉满，再点一下交回。
    /// </para>
    /// <para>
    /// ⚠️ `_duty` 必须记成 100：`FanCurveEngine.Stop(release:true)` 只在
    /// `DutyApplied is not null` 时交回，否则退出程序后风扇会一直满转。
    /// </para>
    /// <para>
    /// ⚠️ 第三槽照 <see cref="SetFans"/>：只有「档案自己声明三风扇」的机器才写 100，
    /// 其余写 255（原厂语义 = 这一路别动）。
    /// </para>
    /// </summary>
    public JsonObject SetOemFanMax()
    {
        lock (_fanOpLock) return SetOemFanMaxCore();
    }

    private JsonObject SetOemFanMaxCore()
    {
        if (FanWriteGate?.Invoke() is { } fanGate)
            throw new WriteDeniedException(fanGate);
        if (_fanWriteRejected)
            throw new WriteDeniedException("本机固件已拒绝风扇写入（0x0205），本会话不再重试；重启控制中心后可重试");
        var fanSub = Sub("fan");
        if (fanSub < 0)
            throw new InvalidOperationException("机型档案没有声明 ec.cmd.fan，无法下发最大转速");

        var sysAllowed = SysChannelAllowed;
        int[] duties = sysAllowed ? [100, 100, 100] : [100, 100, 255];
        var args = FanUfa((uint)duties[0], (uint)duties[1], (uint)duties[2]);

        // ⚠️ 顺序与参考实现一致：先标接管，再写 UFA（见 EnsureFanControl）。
        EnsureFanControl(maximum: true);
        EcFrame f;
        try
        {
            f = Exchange(EcCommand.Write(fanSub, args));
        }
        catch (Exception e)
        {
            // 同 SetFans：接管标志立了、UFA 没写进去，必须尽力交回，不留半状态。
            if (IsWmiFanWriteRejected(e)
                && ++_fanWriteRejectStreak >= FanWriteRejectThreshold)
                _fanWriteRejected = true;
            TryReleaseAfterFailedFanWrite();
            throw;
        }

        // 只有写成功之后才记状态（同 SetFans 的理由）。UFA3 的 255 是忽略槽位，不是转速。
        _fanWriteRejectStreak = 0;
        _duty = [duties[0], duties[1], sysAllowed ? duties[2] : null];
        OemFanMax = true;

        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = "oem-max",
            ["fan1"] = duties[0],
            ["fan2"] = duties[1],
            ["fan3"] = duties[2],
            ["resp"] = f.Hex,
        };
    }

    /// <summary>写 APMD 后等 EC 落地再读回（与 MachineProbe 的 SettleMs 同口径）。</summary>
    private const int PerfSettleMs = 450;
    /// <summary>
    /// 性能模式（索引 1/2/3）。
    /// <para>
    /// ⚠️ 下发的是 **APMD 值**，不是索引 —— BIOS 把 GWD0 原样透传到 APMD 寄存器。
    /// 早期发索引导致 APMD=2/3（不是有效档位），表现为"游戏模式功耗比办公还低"。
    /// 取值来自 `presets.perf.modes[*].apmd`，兜底回 DEFAULT_PRESETS，
    /// **绝不另写字面量**（两处各写一份必然对不上，已经错过一次）。
    /// </para>
    /// <para>
    /// 2026-11-18：写 EC 只是半件事。原厂 ControlCenter 把当前系统模式存在
    /// `HKLM\...\NL5\ControlCenter\ModeBeforeDC`，启动时按它重放 `0x0300` ——
    /// 我们不同步，用户一打开原厂就被旧档覆盖（CCLite 之所以没事就是它写了这个键）。
    /// 所有用户主动切档路径（界面 / `/api/ec/perf` / FN 热键）都过这里，
    /// 所以镜像放在**读回校验通过**之后，一处覆盖三条路径。
    /// `mirrorOem:false` 只给「拔电自动切办公」用：那个键同时是原厂插电恢复的基准，
    /// 原厂自己在 DC 模式下也不写它，详见 <see cref="OemModeRegistry"/>。
    /// </para>
    /// </summary>
    /// <param name="value">界面索引 1=office / 2=game / 3=beast。</param>
    /// <param name="mirrorOem">是否把新 APMD 同步进原厂 ModeBeforeDC；自动切档传 false。</param>
    public JsonObject SetPerfMode(int value, bool mirrorOem = true)
    {
        var key = value switch { 1 => "office", 2 => "game", 3 => "beast", _ => null };
        int? apmd = null;

        if (key is not null && _model?.Get("perf", "modes", key, "apmd") is JsonNode n
            && Bounds.TryToDouble(n, out var v))
            apmd = (int)v;

        if (apmd is null && key is not null
            && PresetDefaults.Defaults["perf"]?["modes"]?[key]?["apmd"] is JsonNode fn
            && Bounds.TryToDouble(fn, out var fv))
            apmd = (int)fv;

        if (apmd is null)
            return new JsonObject { ["ok"] = false, ["error"] = $"无效的性能模式索引：{value}" };

        var written = SetPerfApmd((uint)apmd.Value);
        written["mode"] = value;
        if (written["ok"]?.GetValue<bool>() != true) return written;

        // ⚠️ WMI 的 Put 被接受 ≠ APMD 真的变了。界面 / FN+3 只看 ok 就会落
        //    last_mode、切电源计划、排功耗墙；自动切档路径本来自己读回，手动路径
        //    却没有 —— 统一在这里做，三条路径一个口径。读不回来说 ok:false，绝不假成功。
        //
        // 2026-11-15：不再"闭眼睡满 450 ms 再读一发"。EC 落地通常在 200 ms 上下，
        // 固定睡满等于每次切档都多等半秒（叠加写间隔，原来一次切档 ≈ 0.9 s）。
        // 改成**命中即返回**：先等档案 min_gap（实测落地的最短间隔）读一发，对了立刻走；
        // 没落地才继续每 120 ms 补读，**总上限仍是 PerfSettleMs**，行为的下界没变。
        var settleStep = (int)Math.Round(Math.Max(0.05, _ec.MinGap) * 1000);
        var waited = 0;
        uint got;
        try
        {
            while (true)
            {
                var step = waited == 0 ? settleStep : Math.Min(120, PerfSettleMs - waited);
                if (step > 0) Thread.Sleep(step);
                waited += step;
                got = ReadPerfApmd(_ec.MinGap);
                if (got == (uint)apmd.Value || waited >= PerfSettleMs) break;
            }
        }
        catch (Exception e)
        {
            return new JsonObject
            {
                ["ok"] = false, ["mode"] = value,
                ["error"] = "写后读回 APMD 失败：" + e.Message,
            };
        }
        if (got == (uint)apmd.Value)
        {
            // 只有 EC 真的落地了才动原厂注册表：写失败却把 ModeBeforeDC 改掉，
            // 下次打开原厂会按一个我们根本没切成的档位重放 EC。
            if (mirrorOem) OemModeRegistry.Sync((uint)apmd.Value);
            return written;
        }

        return new JsonObject
        {
            ["ok"] = false, ["mode"] = value,
            ["wrote"] = apmd.Value, ["readback"] = got, ["waited_ms"] = waited,
            ["error"] = $"写后读回 APMD 是 {got}，不是要写的 {apmd.Value} —— EC 没接受这条命令",
        };
    }

    /// <summary>
    /// 直接下发 **APMD 值**（0x0300 的 d0），不经过"档位索引 → apmd"的映射。
    ///
    /// 只有「一键采集」的写验证用它：那边要证明的是"写什么值、EC 就读回什么值"，
    /// 走 <see cref="SetPerfMode"/> 会被配置里的映射绕一圈，读回对上了也说不清
    /// 是映射对还是写对。**界面/接口一律继续走 <see cref="SetPerfMode"/>**
    /// （它负责把索引翻成 APMD，那是 2026-10-13 踩过坑的地方）。
    /// </summary>
    public JsonObject SetPerfApmd(uint apmd)
    {
        var sub = Sub("perf");
        Exchange(EcCommand.Write(sub, EcArgs.FromD0(apmd)));
        // 记下"我们要的值 + 时刻"：硬件防护用它判"EC 里的档位被别的程序改掉了"
        // （只在写成功之后记 —— 失败时 EC 里是什么我们并不知道）。
        LastPerfApmd = (apmd, Now());
        // 授权已由 RequireWrite → Armed() 命中即消耗；这里不能再整键清空，
        // 否则会把同时在跑的另一方（FN+3 / 拔插电自动切档）的配额一起顶掉。
        return new JsonObject { ["ok"] = true, ["apmd"] = apmd };
    }

    /// <summary>
    /// 显卡模式（GFXT）。
    /// <para>
    /// ⚠️ 这条命令是「双面」的，**必须显式走写组**：读组只 `Store(SAPD,_T_3)` 把状态
    /// 映射进 DAT2，不写任何东西。合法取值只有 1/2/3（0 不匹配任何分支 = 空操作）。
    /// 1=混合输出 2=独显直连 3=集显输出；写入后**必须重启**才由固件应用。
    /// </para>
    /// </summary>
    public JsonObject SetGfxMode(int mode)
    {
        // ⚠️ 枚举量要**拒绝**，不能像 duty 那样钳制（2026-11-23 审查发现）：
        //    `Clamp` 会把 0 夹成 1（混合）、9 夹成 3（集显），命令真的写进写组，
        //    用户只是发了个错参数，**下次开机**才发现显示输出变了。
        if (mode is < 1 or > 3)
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"无效的显卡模式：{mode}（只接受 1=混合 / 2=独显直连 / 3=集显）",
            };

        var v = mode;
        var sub = Sub("gfx");
        Exchange(EcCommand.Write(sub, EcArgs.FromD0((uint)v)));
        // 同 SetPerfApmd：授权由 Armed() 消费，不清掉别的调用方那一份
        return new JsonObject { ["ok"] = true, ["mode"] = v };
    }

    /// <summary>
    /// 键盘背光（0x0100）。
    /// <para>
    /// 字段含义（两次原厂抓包 + DSDT 实证）：
    /// <c>d0 = LED 地址（分区）</c>、<c>d(offset 11) = (effect&lt;&lt;4) | level</c>、
    /// <c>a/b/c = B/G/R</c>。⚠️ 地址 0 = **整条灯带**：2026-12-02 真机实测（三区先逐条涂红，
    /// 再一条命令写 `addr=0` 纯绿，三区同时变绿）。旧注释里「写 0 会灭灯」不成立 ——
    /// 灭灯是**参数全 0**（地址 0 + 亮度 0 + 全黑）的结果，不是地址 0 本身。
    /// 它是否连带 Logo/尾灯**未验证**（本机没有独立灯珠），业务路径仍只放 1~255。
    /// 255 也不是有效分区。
    /// </para>
    /// </summary>
    public JsonObject SetBacklight(int level, int r = 255, int g = 255, int b = 255,
                                   int? addr = null, int? effect = null, double? gap = null)
    {
        // ⚠️ 这台机器的键盘背光不归我们写（机型档案没声明 `0x0100`）⇒ 一个字节都不发。
        //    现场（2026-12-10 隐星 G15）：发一条 `0x0100` 之后那条 ACPI EC 事务 8 秒不返回，
        //    此后整条 EC 收发链（含关机）一起超时，只能拔电 30 秒复位。两次卡死都是这一条。
        //    挡在**下发口**而不是各个调用点：采集的背光写验证、探针、自检都从这里发，
        //    漏掉任何一个调用点就是一台机器卡死。
        if (!_device().BacklightWritable)
            throw new WriteDeniedException(
                "这台机器的键盘背光不接管（机型档案没有声明背光命令 0x0100）："
                + "0x0100 会让它的 EC 卡在半条命令上，只能拔电复位");

        // 灯光总开关（`presets.backlight.enabled`，缺键 = 开）：关闭时所有写入强制变成
        // 「档位 0 + 灯效码 0 + 黑色」，FN 亮度键改不动灯效码、任何重放 / 自愈也点不亮。
        var masterOn = !(_model?.Get("backlight", "enabled") is JsonValue ev
                         && ev.TryGetValue<bool>(out var on) && !on);
        var lvl = masterOn ? Bounds.Clamp("backlight_level", level) : 0;
        var ledAddr = Bounds.Clamp("backlight_alpha",
            addr ?? (_model?.Get("backlight", "addr") is JsonNode an && Bounds.TryToDouble(an, out var av) ? av : 6));
        var eff = masterOn ? ResolveEffect(effect) : 0;
        var dt3d = (byte)((eff << 4) | (lvl & 0x0F));

        // ⚠️ 返回的 rgb 必须是**钳制后**的值：server 会把它原样落进
        //    presets.backlight.rgb，返回未钳制的输入会让越界值持久化到配置里。
        var rb = masterOn ? Bounds.Clamp("backlight_rgb", r) : 0;
        var gb = masterOn ? Bounds.Clamp("backlight_rgb", g) : 0;
        var bb = masterOn ? Bounds.Clamp("backlight_rgb", b) : 0;

        // 槽位按 DSDT：d0 = LED 地址，a/b/c = B/G/R，d = (effect<<4)|level
        var args = EcArgs.Empty
            .With(EcSlot.D0, (uint)ledAddr)
            .With(EcSlot.A, (uint)bb)
            .With(EcSlot.B, (uint)gb)
            .With(EcSlot.C, (uint)rb)
            .With(EcSlot.D, dt3d);

        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        Exchange(EcCommand.Write(Sub("backlight"), args), gap);
        var exchangeMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;

        // 记下"EC 里现在这个地址是什么颜色"—— 下一次批量下发靠它跳过没变的区（见 SetBacklightZones）
        RememberZone(ledAddr, rb, gb, bb, lvl, eff);

        var result = new JsonObject
        {
            ["ok"] = true,
            ["level"] = lvl,
            ["rgb"] = new JsonArray(rb, gb, bb),
            ["addr"] = ledAddr,
            ["exchange_ms"] = Math.Round(exchangeMs, 2),
            ["effect"] = eff,
            ["dt3d"] = $"0x{dt3d:X2}",
        };
        if (_io is GmWmi wmi) wmi.AddWriteTiming(result);
        return result;
    }

    /// <summary>灯效码：显式参数 &gt; `presets.backlight.effect` &gt; 1，钳到 [0,15]。</summary>
    private int ResolveEffect(int? effect)
        => Math.Clamp(
            effect ?? (_model?.Get("backlight", "effect") is JsonNode en && Bounds.TryToDouble(en, out var ev)
                ? (int)ev : 1), 0, 15);

    /// <summary>
    /// 「整条灯带」地址：**配置优先于档案**。
    ///
    /// 档案里那个 `ec.kb_trunk_addr` 是出包时写死的（本机 6），而别的机型要到手才试得出来；
    /// 试出来的值写在 `presets.backlight.trunk_addr` 里，本机立刻生效，不用等新档案。
    /// 配置里没有就退回档案 —— 没标定过的机器仍然是"逐区写"，行为一个字都不变。
    ///
    /// 为什么单拎一个口：这个值决定"一条命令还是三条"，写错会让灯亮错分区，
    /// 所以校验只在这里做一次（0 与 &gt;0xFF 都当没标定，和档案那边的口径一致）。
    /// </summary>
    private int? TrunkAddr
    {
        get
        {
            if (_model?.Get("backlight", "trunk_addr") is JsonNode n
                && Bounds.TryToDouble(n, out var v) && v is > 0 and <= 0xFF)
                return (int)v;
            return _ec.KbTrunkAddr;
        }
    }

    /// <summary>
    /// 开一个「写批」：块内的多条**写**按 <paramref name="gap"/> 连发，绕过 <c>min_gap</c> 下限。
    ///
    /// 业务代码用不到它 —— <see cref="SetBacklightZones"/> 自己会按档案 <c>burst_gap</c> 开。
    /// 暴露出来只为**采集期标定**：`burst_gap` 这个键此前只能作者手工试（逐档写三条看耗时），
    /// 而它决定神光同步是"三个区同时变"还是"一个一个爬"。
    ///
    /// ⚠️ 只对写有效：写完之后的第一条**读**仍按完整写间隔等（`_lastWasWrite` 不动），
    ///    「写后别立刻读」这条规矩没有被放开。
    /// </summary>
    public IDisposable Burst(double gap) => _io.WriteBurst(gap);

    /// <summary>
    /// 「EC 里现在是什么颜色」的镜像 —— **只由成功的写更新**，用来决定下一次能不能跳过某个区。
    ///
    /// 为什么需要它：联动关着时用户只调一个区，另外两个区的颜色一个字都没变。
    /// 以前三条一起重发，用户看到的是"灯闪三下"（每条 `0x0100` 都会让 EC 重刷 LED 引擎），
    /// 而原厂只发一条 ⇒ 直接变。有了这份镜像，没变的区就不发命令。
    ///
    /// ⚠️ 它会失真：EC 被**别的进程**改过色（原厂软件）、或 EC 掉电丢了颜色，镜像还是旧的。
    ///    失真时表现为"某个区不跟着变"，点一次「全部同色」/「恢复默认」（`force`）就能刷回来 ——
    ///    这比"每次都闪三下"划算。`WriteBacklightLevel`（自动熄灯恢复）也走无条件全写。
    /// </summary>
    /// <summary>某地址上次成功写入的 (颜色, 亮度, 灯效) —— 按地址各记一份，各路灯可不同档位。</summary>
    private readonly Dictionary<int, (int Color, int Level, int Effect)> _ecZoneColor = new();

    private void RememberZone(int addr, int r, int g, int b, int level, int effect)
    {
        lock (_ecZoneColor)
            _ecZoneColor[addr] = ((r << 16) | (g << 8) | b, level, effect);
    }

    /// <summary>分区颜色补齐成三元组（协议里缺色按白色，与 SetBacklight 的兜底一致）。</summary>
    private static int[] Normalize(int[] rgb) => rgb.Length >= 3 ? rgb : [255, 255, 255];

    /// <summary>RGB 压成一个 int —— 只用于"颜色变没变"的比较，不进 EC。</summary>
    private static int Pack(int[] c) => (c[0] << 16) | (c[1] << 8) | c[2];

    /// <summary>
    /// 忘掉镜像（下一次批量下发无条件全写）。传输失败 / 写后读回不符时调用 ——
    /// 这时候"EC 里是什么颜色"已经不可知了，凭旧镜像跳过某个区就是拿假状态骗用户。
    /// </summary>
    private void ForgetZones()
    {
        lock (_ecZoneColor)
            _ecZoneColor.Clear();
    }

    /// <summary>
    /// EC 里这个地址**已经是**这份颜色 + 档位 + 灯效了吗（判据就是成功写维护的镜像）。
    ///
    /// <para>
    /// 为什么要这一问（2026-12-09 晚现场）：一次键盘调色原本要发**三条** `0x0100`
    /// —— 键盘（整条地址一条）+ Logo + 尾灯。后两条的颜色压根没变，纯粹是把
    /// 「亮度/灯效变化要带上灯珠」那条规矩顺带执行了。而每条 `0x0100` 在固件里都要
    /// 等两次 `LKBE` 握手，连续调十次色就是一秒里灌十几条这样的命令 —— 这正是把
    /// EC 拖到看门狗响的那条路。颜色没变就不发，是这里唯一正确的最小化。
    /// </para>
    /// <para>
    /// ⚠️ 与键盘分区的 `skipUnchanged` 同一套口径（同一个镜像、同样会失真）：
    ///    别的进程（原厂）动过灯、或 EC 掉电丢了颜色时，镜像会偏旧 —— 那种情况
    ///    走 `force` 的全写（恢复默认 / 全部同色 / 切档重放）刷回来。
    /// </para>
    /// </summary>
    public bool AlreadyApplied(int addr, int r, int g, int b, int level, int effect)
    {
        lock (_ecZoneColor)
            return _ecZoneColor.TryGetValue(addr, out var prev)
                   && prev.Level == level
                   && prev.Effect == effect
                   && prev.Color == ((r << 16) | (g << 8) | b);
    }

    /// <summary>
    /// 多分区染色。
    ///
    /// 三种走法，按优先级：
    /// <list type="number">
    /// <item><b>整条地址</b>（档案标了 `kb_trunk_addr`，且**所有分区要同一个颜色**）——
    ///   发**一条**命令。2026-11-15 真机标定：`addr=6` 一条就让三个区同时变，
    ///   这正是原厂「神光同步」能做到"同时"的机制（不是批量写）。</item>
    /// <item><b>只写变了的区</b>（<paramref name="skipUnchanged"/>）—— 每条 `0x0100` 都会让
    ///   EC 重刷一次 LED 引擎，没变的区一起重发，肉眼看到的是"闪几下"。</item>
    /// <item><b>逐条连发</b>（写批）—— 分区异色时必须三条，间隔按 `burst_gap`（本机 20ms）。</item>
    /// </list>
    ///
    /// ⚠️ 写批只解决"三条之间的间隔"，整条地址才是"完全同时"。两者不冲突：
    /// 分区异色时没有整条地址可用，只能三条背靠背。
    ///
    /// <paramref name="gap"/> 显式给了就尊重它（诊断/探针要精确控制时用），不再套写批。
    /// </summary>
    public JsonObject SetBacklightZones(int level, IEnumerable<(int Addr, int[] Rgb)> zones,
                                        int? effect = null, double? gap = null,
                                        bool skipUnchanged = false, string? systemProduct = null,
                                        bool brightnessOnly = false)
    {
        var list = zones.ToList();
        if (list.Count == 0)
            return new JsonObject { ["ok"] = false, ["error"] = "没有分区数据" };

        var lvl = Bounds.Clamp("backlight_level", level);
        var eff = ResolveEffect(effect);

        // 全部分区同一个颜色 + 标定了整条地址 ⇒ 一条命令。
        var uniformColor = list.All(z => Pack(Normalize(z.Rgb)) == Pack(Normalize(list[0].Rgb)))
            ? Normalize(list[0].Rgb)
            : null;
        var trunk = list.Count > 1 && uniformColor is not null ? TrunkAddr : null;

        var work = new List<(int Addr, int[] Rgb)>();
        var modeOnly = false;
        if (skipUnchanged && trunk is null && list.Count == 3)
        {
            var device = _device();
            lock (_ecZoneColor)
                modeOnly = device.KbZones == 3 && BacklightEffectSwitch.CanUseRightZone(
                    device.Id, systemProduct, lvl, eff, list, _ecZoneColor);
        }
        if (brightnessOnly && trunk is null)
        {
            if (list.FirstOrDefault(z => z.Addr == 4 && z.Rgb is { Length: 3 }) is not { Rgb: { } mid })
                return new JsonObject { ["ok"] = false, ["error"] = "分区表缺少地址 0x0104，无法只写亮度" };
            work.Add((4, mid));
        }
        else if (modeOnly)
        {
            if (list.FirstOrDefault(z => z.Addr == 3 && z.Rgb is { Length: 3 }) is not { Rgb: { } right })
                return new JsonObject { ["ok"] = false, ["error"] = "分区表缺少地址 0x0103，无法只写灯效" };
            work.Add((3, right));
        }
        else if (trunk is { } trunkAddr)
        {
            // 整条：要不要发，看三个地址的镜像是不是都已经等于这个颜色
            var packed = Pack(uniformColor!);
            var already = false;
            if (skipUnchanged)
            {
                lock (_ecZoneColor)
                {
                    already = list.All(z => _ecZoneColor.TryGetValue(z.Addr, out var prev)
                                            && prev.Color == packed
                                            && prev.Level == lvl
                                            && prev.Effect == eff);
                }
            }
            if (!already) work.Add((trunkAddr, uniformColor!));
        }
        else if (!skipUnchanged)
        {
            // 补齐成三元组再下发：下面按 rgb[0..2] 取值，而调用方的分区颜色来自
            // HTTP 请求体（`/api/ec/backlight` 的 zones），短数组在这里直接越界抛。
            work = list.Select(z => (z.Addr, Normalize(z.Rgb))).ToList();
        }
        else
        {
            // 档位或灯效变了 ⇒ 每条都得重写（EC 按最后一组参数重刷整条灯）；
            // 只有"同一档位/灯效、只是某个区换了颜色"才允许按区跳过。
            lock (_ecZoneColor)
            {
                foreach (var (addr, rgb) in list)
                {
                    var c = Normalize(rgb);
                    if (_ecZoneColor.TryGetValue(addr, out var prev)
                        && prev.Level == lvl && prev.Effect == eff && prev.Color == Pack(c))
                        continue;
                    work.Add((addr, c));
                }
            }
        }

        var results = new JsonArray();

        // 一次用户操作 = 一个写批，**哪怕只有一条**：单条命令如果照旧等写间隔（0.45s），
        // 用户点完颜色要愣半秒才看见灯动 —— 那半秒正是"慢"的体感来源，跟 EC 无关。
        // 档案没标定 burst_gap 的机型仍老老实实逐条写（老行为）。
        IDisposable? burst = work.Count > 0 && gap is null && _io.BurstGap > 0
            ? _io.WriteBurst(_io.BurstGap)
            : null;
        try
        {
            foreach (var (addr, rgb) in work)
                results.Add(SetBacklight(level, rgb[0], rgb[1], rgb[2], addr, effect, gap));
        }
        catch
        {
            // 批量写中途失败 ⇒ EC 里的颜色已经不可知，镜像作废（下一次全写）
            ForgetZones();
            throw;
        }
        finally
        {
            burst?.Dispose();
        }

        // 单次切换全局灯效或亮度成功后，三区各自的颜色保持不变。
        if (modeOnly || (brightnessOnly && trunk is null))
            foreach (var (addr, c) in list) RememberZone(addr, c[0], c[1], c[2], lvl, eff);

        // 用整条地址写成功 ⇒ **每个分区**都变成这个颜色了，镜像要跟着更新，
        // 否则下一次调色会以为三个区还是旧色（多发一条整条命令，多闪一下）。
        if (trunk is not null && work.Count > 0)
        {
            var c = uniformColor!;
            foreach (var (addr, _) in list) RememberZone(addr, c[0], c[1], c[2], lvl, eff);
        }

        return new JsonObject
        {
            ["ok"] = true,
            ["level"] = level,
            ["effect"] = eff,
            ["via"] = trunk is null ? "zones" : "trunk",
            ["wrote"] = work.Count,
            ["skipped"] = list.Count - work.Count,
            ["zones"] = results,
        };
    }

    // ================================================================ 诊断

    /// <summary>
    /// 直接下发任意参数的命令（逆向调试用）。走与正式写入完全相同的守卫。
    /// <para>
    /// 命令仍是**强类型对象**（子号 + 方向 + 槽位参数），只是槽位来自 HTTP 的
    /// args 数组而不是业务常量 —— 调试口不例外，因为它同样会把字节发给 EC。
    /// </para>
    /// </summary>
    public JsonObject Raw(EcCommand cmd, double? gap = null)
    {
        var outBuf = Exchange(cmd, gap);

        // ⚠️ 全 0 buffer 不能当数据用：逆向调试拿着 DAT2@4 = 0 去下协议结论，
        //    2026-10-13 就这么误判过"APMD 变成了 0"。如实附注。
        var note = outBuf.IsAllZero
            ? "EC 返回全 0 buffer（长度异常或 EC 未就绪），resp/u32 不可信，勿据此下结论"
            : null;

        var req = new JsonArray();
        foreach (var v in cmd.Args.ToSequence()) req.Add(v);

        return new JsonObject
        {
            ["ok"] = true,
            ["sub"] = CmdTable.Hex(cmd.Sub),
            ["group"] = CmdTable.Hex(cmd.GroupFor(_ec)),
            ["req"] = req,
            ["resp"] = outBuf.Hex,
            ["u32"] = new JsonObject
            {
                ["DAT2@4"] = outBuf.U32(EcFrame.Dat2),
                ["DAT3@8"] = outBuf.U32(EcFrame.Dat3),
                ["DAT4@12"] = outBuf.U32(EcFrame.Dat4),
                ["DAT5@16"] = outBuf.U32(EcFrame.Dat5),
                ["DAT6@20"] = outBuf.U32(EcFrame.Dat6),
                // 数据区最后两个 u32（@24/@28）：本机用不到，别的模具可能把温度/转速放这里。
                // 加上它们只是让采集能看到整段数据区，不改任何既有字段。
                ["DAT7@24"] = outBuf.U32(EcFrame.Dat7),
                ["DAT8@28"] = outBuf.U32(EcFrame.Dat8),
            },
            ["note"] = note,
        };
    }

    /// <summary>
    /// 写一次背光档位并立刻读回，判断写命令是否真的落到 EC。
    /// 这是把「点了没反应」这种静默失败变成明确结论的唯一办法。
    ///
    /// ⚠️ 自检**只许改档位**：颜色/灯效/分区地址必须从当前生效的灯效档案原样带过去
    ///    （2026-12-08 用户报「写入自检的背光灯没有恢复」）。旧实现直接
    ///    `SetBacklight(level)`——默认白色 + `presets.backlight.addr`（本机 6 = 整条灯带），
    ///    测试档和还原档各写一次白，档位读回是原值、界面也报「已还原」，
    ///    但用户原本三区的配色（本机青色）已经被刷成白色，肉眼就是没恢复。
    ///    这里改成按 `BacklightModes.Snapshot` 的当前配色下发，只把 level 换成测试值/原值。
    ///
    /// ⚠️ 回包必须带 `ok`（2026-11-28 修）：`ok` = **自检这个动作本身做成了**
    ///    （读到原档位 → 写命令下发 → 读回拿到），`effective` = **写入到底落没落进 EC**。
    ///    这两件事分开说，界面才能分别给出"写入生效 ✓ / 写入未生效 ✗ / 自检没做成"三种结论。
    ///    以前这里不写 `ok`，而界面（UiActions.Post）只认 `ok` ⇒ 一次都判成
    ///    「自检失败（后端没给原因）」，连"写入生效"那条路都走不到（2026-11-28 用户报障）。
    /// </summary>
    public JsonObject SelfTestWrite(bool restore = true)
    {
        var res = new JsonObject
        {
            ["ok"] = false,
            ["before"] = null, ["wrote"] = null, ["readback"] = null, ["effective"] = false,
            ["restored"] = false,
        };

        // 背光不接管的机器（档案没有声明 `0x0100`，现场机型：隐星 G15）⇒ 这台机器上
        // 这个自检不适用：它本来要"读一次当前档位 + 写两次 0x0100"，而那条命令会让它的 EC
        // 卡在半条命令上（8 秒不返回，之后关机要长按、拔电 30 秒才能复位）。
        // 明确返回"不适用"而不是走下面的 `error`：那会被界面说成"自检失败"，让人以为
        // EC 写入坏了（其实是这台机器的键盘亮度归固件自己管，走 Fn 键）。
        if (!_device().BacklightWritable)
            return new JsonObject
            {
                ["ok"] = false,
                ["skipped"] = "backlight_none",
                ["note"] = "这台机器的键盘背光不接管：0x0100 会让它的 EC 卡在半条命令上，"
                         + "所以写入自检不适用（键盘亮度由 Fn 键交给固件自己调）。",
            };

        int before;
        try
        {
            before = (int)ReadStatusField("backlight_level");
            res["before"] = before;
        }
        catch (Exception e)
        {
            res["error"] = $"读状态失败：{e.Message}";
            return res;
        }

        // 当前生效的配色（分区颜色 / 灯效 / 老结构的 addr+rgb）。自检只换 level，
        // 其它参数一律照抄 —— 否则还原的只是"白色档位"，不是用户原来的灯。
        BacklightProfile? current = null;
        if (_model is not null)
        {
            lock (_model.SyncRoot)
                current = BacklightModes.Snapshot(_model.Presets["backlight"] as JsonObject, before);
        }
        void WriteLevel(int level)
        {
            if (current is { Zones.Length: > 0 } p)
                SetBacklightZones(level, p.Zones, p.Effect);
            else
                SetBacklight(level);   // 没有分区档案的机型：保持原来的单条整带写法
        }

        var target = before != 2 ? 2 : 1;        // 挑一个不同的合法档位
        var was = _writesEnabled;
        EnableWrites(true);
        try
        {
            res["wrote"] = target;
            WriteLevel(target);
            Thread.Sleep(800);                   // 给 EC 一点时间落地

            var readback = (int)ReadStatusField("backlight_level");
            res["readback"] = readback;
            res["effective"] = readback == target;
            // 三步都走完了：这个结论可信，剩下的分歧交给 `effective` 表达
            res["ok"] = true;
        }
        catch (Exception e)
        {
            res["error"] = e.Message;
        }
        finally
        {
            // 恢复必须在 finally：写测试档 / 读回任何一步抛异常时，原档位也要还回去，
            // 否则用户点一次「写入自检」键盘灯就永远停在测试档位上了。
            // ⚠️ 要在 EnableWrites(was) 之前做 —— 恢复本身也是一次 EC 写。
            if (restore)
            {
                try
                {
                    WriteLevel(before);
                    // 还回去也要读回确认：以前只写不查，EC 没接受时界面照样说"已还原"。
                    Thread.Sleep(200);
                    var back = (int)ReadStatusField("backlight_level");
                    res["restored"] = back == before;
                    if (back != before)
                        res["restore_error"] = $"写回 {before} 后读到 {back}";
                }
                catch (Exception e)
                {
                    // ⚠️ 不翻 `effective`：写入确实生效了，没还回去是另一件事（下面用 note 明说），
                    //    混成一个"未生效"会让用户以为写不进去，跑去重装驱动。
                    res["restore_error"] = e.Message;
                }
            }
            EnableWrites(was);
        }

        if (res.ContainsKey("restore_error"))
        {
            // 不管 effective 是真是假，只要没还回去就必须单独说 —— 界面不能再说"已还原"。
            res["note"] = "写入已经测完，但**原档位没能还回去**（"
                          + res["restore_error"]!.GetValue<string>() + "）：键盘背光停在测试档位 "
                          + $"{res["wrote"]}，请手动切回原来的 {res["before"]}。";
        }
        else if (!res["effective"]!.GetValue<bool>() && !res.ContainsKey("error"))
        {
            res["note"] = IsAdmin()
                ? "命令已下发但 EC 未接受。0x0100 是含 APMD/PERM/LKB* 的大分支，"
                  + "需再确认 DT3D 高半字节选择子的取值。"
                : "需要管理员权限才能写 EC。请用 run-tray.cmd 启动（会请求 UAC）。";
        }
        return res;
    }

    public void Dispose() => _io.Dispose();
}
