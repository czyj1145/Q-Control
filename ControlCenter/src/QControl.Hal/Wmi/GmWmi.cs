using System.Diagnostics;
using System.Management;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Core.Model;
using QControl.Core.Localization;

namespace QControl.Hal.Wmi;

/// <summary>EC 传输失败（长度不符 / 回显被抢 / WMI 异常）。</summary>
public sealed class EcTransportException(string message, Exception? inner = null)
    : Exception(message, inner)
{
    /// <summary>
    /// 这次失败是不是「命令**已经发出去了、但一个字节都没回来**」。
    ///
    /// ⚠️ 缺了这个标记，调用方只能靠"是不是 EcTransportException"来判"EC 没应答"，
    /// 于是「原厂在跑」「通道被别的实例占着」「断路器冷却中」「没有管理员权限」
    /// 这些**根本没往通道上发过东西**的失败也会被当成"这条命令在这台机器上不认"
    /// —— `0x0207` 的熔断就是这么被误触发的，一熔断就是整个进程内永久停读（2026-12-10 审查）。
    ///
    /// 默认 false：只有 <see cref="GmWmi"/> 里"Put 之后没拿到应答"那条路才置 true。
    /// </summary>
    public bool NoResponse { get; init; }
}

/// <summary>一次往返的统计（累计值，调用方取差分）。</summary>
public readonly record struct EcStats(long Count, double Seconds);

/// <summary>
/// 广达 `RW_GMWMI` 的传输层 —— **唯一与 EC 直接对话的地方**。
///
/// P0 已经证明的事实（`spike/README.md`）：
/// <list type="bullet">
/// <item>`WSAA` **不是 WMI 方法**。类上只有 `Active` / `BufferBytes` / `InstanceName`
///   三个属性、零方法。写 `BufferBytes` 再 `Put()`，驱动就去调 ACPI 的 `WSAA`。</item>
/// <item>读 EC **不需要管理员**（写才需要）。</item>
/// <item>`BufferBytes` 是**跨进程共享的单槽缓冲区**：写→Put→重取读回 三步非原子，
///   别的进程随时能把命令顶掉，于是回读到的是**别人的应答**。P0 实测撞到过
///   `00 FA 00 03` + 全 0 —— 只看长度就把它当成"0 °C"。</item>
/// </list>
///
/// 所以本类的核心不是"发命令"，而是**识别出这次读到的到底是不是我的应答**：
/// 校验长度 32 + 校验前 4 字节回显 == 我发的 group/sub，不符就丢弃重试。
/// </summary>
public sealed class GmWmi : IDisposable, IEcTransport
{
    public const int BufferSize = 32;

    private readonly WmiSessionCache<WmiSession> _sessions;
    private WmiWorker<byte[]>? _worker;
    private readonly object _lock = new();

    /// <summary>
    /// 一次往返最多等多久。正常 200~500 ms，慢速期也到不了 2 秒 —— 8 秒还没回来，
    /// 说明固件把这条命令卡住了，不是在"慢"。
    /// </summary>
    private const int ExchangeTimeoutMs = 8000;

    /// <summary>
    /// EC 通道的**看门狗闩锁**（`Put` 超过 <see cref="ExchangeTimeoutMs"/> 没回来之后怎么走）。
    ///
    /// <para>
    /// 落下时所有收发一律立即失败，**一个字节都不再发** —— 因为 `Put` 是同步 COM 调用，
    /// 它不返回时 ACPI→EC 那条调用可能仍在跑、仍占着通道，再发一条就是把第二条顶进
    /// "正在处理"的通道，轻则回显被抢、重则固件卡在半条命令上。
    /// </para>
    /// <para>
    /// 为什么必须有（2026-12-09 现场）：固件被拖住时，`Exchange` 里的 `lock (_lock)` 会被那个
    /// 不返回的 `Put` 占住 —— 采样线程、采集线程、HTTP 请求全挂在锁上，界面显示"数据未更新
    /// 580 秒"、采集停在第一段，日志里一个字都没有。看门狗把最坏情况压成"一次 8 秒 + 之后立刻报错"。
    /// </para>
    /// <para>
    /// ⚠️ **不再是一锤定音**（2026-12-09 晚，连续调色现场）：原来一旦判死就永久停发，
    /// 只有重启程序能恢复 —— 而事实上 EC 往往没坏（原厂控制中心同一时刻照常可用），
    /// 用户看到的是「我们的控制中心用不了、原厂的能开」。现在交给 <see cref="EcChannelLatch"/>：
    /// 冷却到点、且被放弃的那次往返已经结束之后，自动放**一条读**探通，通了整段恢复，
    /// 不通就翻倍冷却再来。判定标准仍是"通道上不许压着第二条命令"，只是不再把
    /// "这一发慢了"当成"这条通道死了"。
    /// </para>
    /// <para>
    /// ⚠️ **进程级**：卡住的是固件那一条通道，不是某一只 `GmWmi`。同进程里再 new 一只
    /// （例如按 SKU 重新探档案）绝不能拿到一张"干净的"通道继续发。所以这个判定全进程共享。
    /// </para>
    /// </summary>
    private static readonly EcChannelLatch Channel = new();
    private volatile bool _disposed;
    private readonly Stopwatch _sinceLastCall = Stopwatch.StartNew();

    private long _opsCount;
    private double _opsSeconds;

    public EcSpec Spec { get; }

    /// <summary>
    /// EC 通道的**跨进程唯一主人**（见 <see cref="EcOwner"/>）。
    ///
    /// <para>
    /// 拿不到 ⇒ 这一份进程**一个字节都不发**（读也不发）。为什么连读都挡：读同样是
    /// "写 BufferBytes → Put → 重取读回"，两个进程轮流写同一个单槽缓冲区，谁都不知道
    /// 自己读到的是谁的应答，严重时 EC 卡在半条命令上（关机要长按、拔电 30 秒才清）。
    /// </para>
    /// <para>
    /// 这一层和 <see cref="Gate"/> 不重复：那个是"原厂在跑 / 本机没标定 ⇒ 主动让开"，
    /// 这个是"**我们自己的另一份进程**在跑 ⇒ 后来的让开"。
    /// </para>
    /// </summary>
    private readonly EcOwner _owner;

    /// <summary>这条进程有没有 EC 通道（诊断用；`/api/status` 的 ec 段会带上原因）。</summary>
    public bool OwnsEcChannel => _owner.IsOwner;

    /// <summary>通道闩锁的原因原文（没卡死过 = null）。给 `/api/debug/mem` 的 locks 段用。</summary>
    public string? ChannelReason => Channel.Reason;

    /// <summary>实际用的互斥体名（`Global\…` / `Local\…`），排障时看这个。</summary>
    public string EcOwnerName => _owner.Name;

    /// <summary>没拿到通道时该说的话。</summary>
    public static string OwnerBusyMessage => EcOwner.BusyMessage;

    /// <summary>
    /// 两次写命令之间的最小间隔（秒）。低于机型档案的 <c>min_gap</c> 会被抬上去。
    /// 这是**写**那一侧的间隔 —— 与 <see cref="ReadGap"/> 分开，见 <see cref="Throttle"/>。
    /// </summary>
    public double DefaultGap { get; set; } = 0.45;

    /// <summary>
    /// 两条**读**命令之间的间隔（秒），由机型档案的 `read_gap` 给。
    /// 档案不写这个键时，<see cref="EcSpec.ReadGap"/> 会退回 `min_gap` —— 也就是
    /// **没实测过的机型行为一个字都不变**，别替它们把间隔压下来。
    ///
    /// 为什么读可以比写快一个数量级（2026-11-15 真机实测）：
    /// <list type="bullet">
    /// <item>真实往返只有 ~12 ms（`/api/debug/mem` 的 `snapshot.us.ec` 就是这么量的），
    ///   WSAA 是同步的 —— `Put()` 返回时 EC 已经处理完了，不需要"等它消化"；</item>
    /// <item>0.45 s 来自早先实现的保守值，实测每帧有两发读（status + perf），
    ///   于是每帧白等 0.45 s：`us.perf` = 461 828 µs，占整帧 515 ms 的 90%。
    ///   那 0.45 s **全额**落在"打开窗口 → 首帧出数"和"点开性能页 → 系统模式出数"上。</item>
    /// </list>
    ///
    /// ⚠️ 读间隔能压这么低的前提是**写完之后不许立刻读**：写命令（UFA/APMD/LKB*）
    ///    改的是 EC 的状态机，固件那侧还没落地时再灌一条命令，回帧就不可信了。
    ///    所以 <see cref="Throttle"/> 的规则是「上一次是写 ⇒ 这次仍按写间隔」，
    ///    写路径的时序**一个字都没变**，只把"读→读"这一段放开。
    /// ⚠️ 读间隔不参与 <see cref="Spec"/> 的 <c>min_gap</c> 下限判断 —— 那个下限是给
    ///    写/写之后用的（机型档案里的 0.2 s）。回显可校验的读由 <c>echo_verified</c>
    ///    兜底；回显不可校验的读（0x0202/0x0203/0x0207）本来就不该靠间隔去防抢占。
    /// </summary>
    public double ReadGap { get; set; } = 0.05;

    /// <summary>
    /// 「写批」内部两条写命令之间的间隔（秒），来自机型档案 `burst_gap`；
    /// **0 = 不支持连发**（<see cref="WriteBurst"/> 会拒绝，调用方照旧逐条按写间隔写）。
    /// 含义与放开依据见 <see cref="EcSpec.BurstGap"/>。
    /// </summary>
    public double BurstGap { get; set; }

    /// <summary>单次读失败后的最大尝试次数（含首次）。</summary>
    public int Attempts { get; set; } = 3;

    /// <summary>
    /// 链路断路器：连续几次「整条命令失败」之后停下来（见 <see cref="EcBreaker"/>）。
    /// 生活史：以前只有 <see cref="Attempts"/> 这一层单条重试，EC 一旦被拖住，
    /// 每一发都要等满 15 秒超时，采样线程和写路径一起卡在同一个 EC 上。
    /// </summary>
    public EcBreaker Breaker { get; } = new();

    /// <summary>断路器用的单调时钟（秒）。不读系统时间：115 次 NTP 校时都不会让它跳。</summary>
    private static double NowSec => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    /// <summary>最近一次失败原因（诊断用；成功时清空）。</summary>
    public string? LastError { get; private set; }

    /// <summary>
    /// 发送前的**外部闸门**：返回非 null = 现在一条命令都不许发，值就是给用户看的理由。
    ///
    /// <para>
    /// 目前只有一个用户 —— 「原厂控制中心正在跑」（见 <see cref="QControl.Core.Ec.EcContention"/>）。
    /// 它和本类共用同一条 `RW_GMWMI` 单槽缓冲区，两边同时 Put 会把对方在途的命令顶掉，
    /// 轻则回显不符、重则 EC 卡在半条命令上（关机卡住就是这么来的）。闸门落下时
    /// **读也不发**：读同样是"写缓冲区 → Put → 读回"，一样会踩到对方。
    /// </para>
    /// <para>
    /// ⚠️ 判在断路器**之前**：这不是链路故障，不该累加失败计数、也不该触发探针 ——
    ///    原厂退出后应当立刻照常发，不需要等冷却。
    /// </para>
    /// <para>
    /// ⚠️ 只挡 <see cref="Exchange"/>。<see cref="PeekBuffer"/> 不受影响：它只读共享缓冲区、
    ///    一个字节都不写，而「观察原厂写命令」这个功能本来就要求原厂在跑。
    /// </para>
    /// </summary>
    public Func<string?>? Gate { get; set; }

    /// <summary>
    /// **连"交还风扇"也要尊重**的闸门：原厂占用 EC、正在关机。
    ///
    /// <para>
    /// 为什么要和 <see cref="Gate"/> 分成两道（2026-12-10）：`Gate` 里混着两种完全不同性质的
    /// 拦截 —— 「原厂在跑 / 关机中」（**别人正在用这条通道**，我们再发就是往在途命令上顶）
    /// 和 「这台机型没验证过」（**只是我们不确定，通道本身是空的**）。
    /// 后者对"读"和"扫速"该拦，但对**把风扇还给固件**（<see cref="EcHal.ReleaseToEc"/>）
    /// 绝不能拦：那是唯一能把机器恢复到固件自己控制权的动作。
    /// </para>
    /// <para>
    /// 现场（2026-12-10，隐星 G15 / 未适配机型）：采集里扫速写了 `0x0205 = 100%`，
    /// 采集一结束 `AdoptStep` 归零 ⇒ `Gate` 重新落下 ⇒ 之后任何 `ReleaseToEc` 都被挡回。
    /// 于是风扇钉在 100%、`0x0206` 留在 EC 里，**没有任何合法路径能交还**，
    /// 只能重启或睡眠唤醒。这道闸门就是给那条路开的口子。
    /// </para>
    /// </summary>
    public Func<string?>? GateHard { get; set; }

    /// <summary>
    /// 上一条发出去的命令是不是写（决定这一条要等哪个间隔）。
    /// </summary>
    private bool _lastWasWrite;

    /// <summary>
    /// 上一条命令的子命令号。只用来判"这是不是同一条命令的连续写" ——
    /// 用户拖亮度 / 连点亮度时发的都是 0x0100，那种重复写可以按 `burst_gap` 连发。
    /// </summary>
    private ushort _lastSub;

    [ThreadStatic] private static (object Owner, double Wait, double Delay, double Put, double Get, double Worker)? _lastWrite;

    internal void AddWriteTiming(System.Text.Json.Nodes.JsonObject result)
    {
        if (_lastWrite is not { } t || !ReferenceEquals(t.Owner, _lock)) return;
        _lastWrite = null;
        result["lock_ms"] = Math.Round(t.Wait, 2);
        result["throttle_ms"] = Math.Round(t.Delay, 2);
        result["put_ms"] = Math.Round(t.Put, 2);
        result["get_ms"] = Math.Round(t.Get, 2);
        result["worker_ms"] = Math.Round(t.Worker, 2);
    }

    /// <summary>
    /// 单次 WMI 操作的上限。⚠️ 只设 `ConnectionOptions.Timeout` / `Scope.Options` **不管
    /// `Put()` 和 `GetInstances()`**：它们是同步阻塞调用，返回前一直占着调用线程。
    /// 采样线程一旦卡在这里，`fancurve` 的 `_hwGate`、`AppState` 的 `Lock` 跟着全卡住，
    /// 界面就"整个死了但进程还在"。WMI 正常往返本机 &lt;15 ms，15 s 已经是"绝不可能是慢"。
    /// </summary>
    private static readonly TimeSpan WmiOpTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 复用的 WMI 选项对象（2026-12-07）。
    ///
    /// <para>
    /// ⚠️ 这两个原来是**每次往返 new 一份**：`new EnumerationOptions{…}`（读回实例）和
    ///    `new PutOptions{…}`（写 BufferBytes）。两者都继承 <c>ManagementOptions</c>，
    ///    都持有 `IWbemContext` 这个 COM 对象，而且都实现了 <c>IDisposable</c> ——
    ///    也就是说每发一次 EC 往返就漏一个 COM 引用，只能等**终结器**（= 一次 full GC）
    ///    才还回去。
    /// </para>
    /// <para>
    /// 实测（2026-12-07 18:04~18:09，25 秒一次密集采样）：托盘态私有提交
    /// 82 → 103.8 MB **单调上涨约 5.7 MB/分钟**，每次掉头（103.8 → 83.7）都正好落在
    /// 一发看门狗 Aggressive GC 上；同期 GC 堆恒定 12.46 MB（= 活堆），所以涨的
    /// 全是原生/COM。每拍 2 次往返（status + perf）⇒ 每秒 8~9 个 COM 对象，量级对得上。
    /// </para>
    /// <para>
    /// 改成常驻两份之后，往返路径上**不再产生任何 IDisposable**。
    /// ⚠️ 只在 <c>_lock</c> 里用（所有 Exchange / PeekBuffer 都串行），共享是安全的；
    ///    而且只读 Timeout，没有别的状态会被并发改写。
    /// ⚠️ 故意不 Dispose：它们活到进程结束，比每次新建再等终结器省得多。
    /// </para>
    /// </summary>
    // ⚠️ 必须写全名：`System.IO.EnumerationOptions` 同名（隐式 using 里就有），
    //    只写 EnumerationOptions 会 CS0104。
    private static readonly System.Management.EnumerationOptions InstancesOptions
        = new() { Timeout = WmiOpTimeout };
    private static readonly PutOptions BufferPutOptions = new() { Timeout = WmiOpTimeout };
    /// <summary>按路径重取实例的选项，同样常驻（理由见上面那段）。</summary>
    private static readonly ObjectGetOptions InstanceGetOptions = new() { Timeout = WmiOpTimeout };
    /// <summary>回退枚举只记第一发日志，免得路径真失效时每拍刷屏。</summary>
    private static int _fallbackLogged;

    public GmWmi(EcSpec spec)
    {
        Spec = spec;
        BurstGap = spec.BurstGap;
        // 先抢通道，再连 WMI 命名空间（拿不到通道就没必要连了 —— 只是省点，不改变语义）
        _owner = EcOwner.Start();
        try
        {
            _sessions = new WmiSessionCache<WmiSession>(() => new WmiSession(Spec));
            _sessions.Run(session => { _ = session.Scope; return true; });
        }
        catch
        {
            // 连不上 WMI 就别占着通道：放掉，别的实例还能用。
            _owner.Dispose();
            throw;
        }
    }

    public EcStats Stats => new(Interlocked.Read(ref _opsCount), Volatile.Read(ref _opsSeconds));

    /// <summary>断路器快照。对外只给这个 —— 时钟由本类自己算，外面不需要知道基准。</summary>
    public EcLinkState BreakerState() => Breaker.State(NowSec);

    /// <summary>能不能拿到实例（拿不到 = 这台机器没有 RW_GMWMI，或 WMI 服务异常）。</summary>
    public (bool Ok, string? Detail) Available()
    {
        try
        {
            lock (_lock)
            {
                return _sessions.Run(session =>
                {
                    using var mo = FindInstance(session);
                    return mo is null
                        ? (false, (string?)"未找到 RW_GMWMI 实例")
                        : (true, (string?)null);
                });
            }
        }
        catch (Exception e)
        {
            return (false, e.Message);
        }
    }

    // ================================================================ 交换

    /// <summary>
    /// 下发一条命令并取回 32 字节应答。
    ///
    /// <paramref name="verifyEcho"/> = true 时要求回读的前 4 字节等于我发的
    /// group+sub（小端）。读命令必须开；写命令可以关（写只关心有没有发出去，
    /// 不应答内容用）。
    ///
    /// <paramref name="isWrite"/> = 这条命令走的是不是写组。**只用于定节流间隔**
    /// （写 → 写间隔，读 → 读间隔），不参与任何权限判断。
    /// </summary>
    /// <exception cref="EcTransportException">长度不符 / 回显始终被抢 / WMI 异常。</exception>
    public byte[] Exchange(byte[] request, ushort group, ushort sub,
                           bool verifyEcho, double? gap = null, int? attempts = null,
                           bool isWrite = false, bool escape = false)
    {
        var sw = Stopwatch.StartNew();
        var label = $"{CmdTable.Hex(sub)} {(isWrite ? "写" : "读")}{(escape ? " · 交还" : "")}";
        try
        {
            var resp = ExchangeCore(request, group, sub, verifyEcho, gap, attempts, isWrite, escape);
            QControl.Hal.Sys.EcOpTrace.Record(label, "ok", sw.Elapsed.TotalMilliseconds);
            return resp;
        }
        catch (Exception e)
        {
            QControl.Hal.Sys.EcOpTrace.Record(label, e.GetType().Name, sw.Elapsed.TotalMilliseconds);
            throw;
        }
    }

    private byte[] ExchangeCore(byte[] request, ushort group, ushort sub,
                                bool verifyEcho, double? gap = null, int? attempts = null,
                                bool isWrite = false, bool escape = false)
    {
        if (request.Length != BufferSize)
            throw new ArgumentException($"请求缓冲区必须是 {BufferSize} 字节", nameof(request));

        var tries = Math.Max(1, attempts ?? Attempts);
        var lastReason = "";
        // 这一发有没有真的把命令 Put 上通道（`0x0207` 的熔断判据要靠它，见 EcTransportException.NoResponse）。
        var attempt = new Attempt();

        // 等锁的耗时单独量一把（见下面 NoteLockWait）：界面线程要是卡在这把锁上，
        // 现象就是"窗口与托盘一起无响应"，而日志里只能看到"没有新行"。
        //
        // ⚠️ Monitor.TryEnter 成功就已经**持有**这把锁了，后面绝不能再 Enter 一次：
        //    Monitor 是可重入的，那样递归计数会变成 2，而 finally 只 Exit 一次 ——
        //    锁永久留在这一条线程手里，之后所有来回合永久阻塞（2026-12-09 晚踩过：
        //    采样线程第一发就把锁留住，界面显示"数据未更新"，/api/status 也不出数）。
        var waitedFrom = NowSec;
        double delayMs = 0, workerMs = 0;
        var probeHeld = false;   // 闩锁给了探通名额、但这一发最终没能上通道 ⇒ 必须在 finally 里归还
        var contended = !Monitor.TryEnter(_lock);
        if (contended) Monitor.Enter(_lock);
        var waitMs = (NowSec - waitedFrom) * 1000;
        _holdThread = Environment.CurrentManagedThreadId;
        _holdSince = NowSec;
        try
        {
            if (contended) NoteLockWait(NowSec - waitedFrom, sub, isWrite);

            // 通道所有权先于一切：没拿到（另一个我们自己的进程在跑）⇒ 一个字节都不发。
            // 与 Gate 的区别见 _owner 的注释；这里的失败**不进断路器**（不是链路故障）。
            if (!_owner.IsOwner && !_owner.TryAcquire())
                throw new EcTransportException(_owner.BusyReason);

            // 通道闩锁先于一切：锁死期间一个字节都不发（连 Gate / 断路器都不必问）。
            // 放在最前面：这时候任何一次 Put 都可能把固件再钉一次。
            // 冷却到点后它只放**一条读**探通（probe = true），写要等那条读成功之后才恢复。
            if (_disposed)
                throw new EcTransportException("EC 通道已释放");

            var latchBlock = Channel.Allow(NowSec, isWrite, out var probe);
            if (probe)
            {
                probeHeld = true;
                Console.Error.WriteLine(
                    Loc.T("[ec] 通道闩锁：冷却到点，放一条读往返探通")
                    + (isWrite ? Loc.T("（写仍被挡）") : ""));
            }
            if (latchBlock is not null)
                throw new EcTransportException(latchBlock);

            // 「原厂在跑 / 关机中」先判，**escape 也绕不过**：那时候通道真的被别人占着，
            // 再发一条就是往人家在途的命令上顶第二条。这条没有例外。
            if (GateHard?.Invoke() is { } hard)
                throw new EcTransportException(hard);

            // 外部闸门（原厂占用 EC / 机型未验证）先于断路器：它不是链路故障，不进失败计数、
            // 不触发探针。抛 EcTransportException 是为了让所有调用方走同一条"EC 现在不可用"
            // 的路径 —— 读路径据此整行隐藏、写路径如实回失败，绝不假装成功。
            //
            // escape = true 只给「把风扇还给固件」这一条路（ReleaseToEc）：那是恢复动作，
            // 机型未验证不该成为"永远交不回去"的理由。理由见 GateHard 的注释。
            if (!escape && Gate?.Invoke() is { } blocked)
                throw new EcTransportException(blocked);

            // 断路器先于节流：断开时不光是"别发"，连那 0.45 s 的等待也不该白等 ——
            // 采样线程每秒撞一次，等满就是每秒多睡半秒。
            if (!Breaker.Allow(NowSec, isWrite))
                throw new EcTransportException(Breaker.BlockMessage(NowSec));

            for (var i = 0; i < tries; i++)
            {
                var throttleStart = NowSec;
                Throttle(gap, isWrite, sub);
                delayMs += (NowSec - throttleStart) * 1000;
                var sw = Stopwatch.StartNew();
                byte[] resp;
                try
                {
                    // 从这一行起，探通名额的成败一律由下面的 Channel.Success()/Fail() 收口，
                    // finally 里不必（也不该）再归还它。
                    probeHeld = false;
                    resp = ExchangeOnceTimed(request, attempt);
                    workerMs += sw.Elapsed.TotalMilliseconds;
                }
                catch (Exception e)
                {
                    // ★ 发出去没回来 ⇒ **一律不重试**（2026-12-07，现场「读几秒后读不到 + 关机卡死」）。
                    //
                    // Put 已经把这条命令交给 ACPI 了。客户端这时候超时 / 报 COM 错，只说明
                    // **我们这边**等不下去 —— 服务端（WmiPrvSE → ACPI → EC）那条调用很可能
                    // 还在跑、还占着 EC。此刻再发一条，就是往"正在处理"的通道上顶第二条：
                    // 轻则回显被顶掉，重则固件卡在半条命令上 —— 之后所有 ACPI EC 事务
                    // （含关机那条）一起等超时，只有拔电长按才能清掉。
                    //
                    // 旧写法只对 ManagementException / InvalidOperationException 直抛，
                    // COMException（超时最常见的那只）、TimeoutException、以及本类自己抛的
                    // EcTransportException 全落进重试分支 —— 超时一次就补发两到三条，
                    // 越补越卡。所以这里改成：**只要没拿到应答，就停手交给断路器冷却**。
                    // 唯一允许重试的是「回了帧但帧不可信」（长度不符 / 回显被抢），
                    // 那说明 EC 活着、通道还在，重发一次才是合理的。
                    sw.Stop();
                    CountOp(sw);
                    NoteRoundTrip(sw.Elapsed.TotalSeconds, failed: true, isWrite);
                    var reason = $"{e.GetType().Name}: {e.Message}";
                    LastError = reason;
                    Breaker.Fail(NowSec, reason);
                    NoteFailure(sub, isWrite, sw.Elapsed.TotalSeconds, reason, e);
                    // 探通那条读也失败 ⇒ 闩锁重新锁上、冷却翻倍（只有它处在探通态时才会生效）
                    if (Channel.Fail(NowSec, reason))
                        Console.Error.WriteLine(
                            Loc.T($"[ec] 探通失败：通道仍不可用，{Channel.Cooldown:0} 秒后再试（{reason}）"));
                    // `attempt.Sent` = Put 已经做过却没拿到应答 ⇒ 这才是"这条命令不回话"。
                    // 没 Put 成功的那些（取不到实例 / 写不进缓冲区）不算，见 EcTransportException.NoResponse。
                    throw new EcTransportException(reason, e)
                    {
                        NoResponse = attempt.Sent || e is EcTransportException { NoResponse: true },
                    };
                }

                sw.Stop();
                CountOp(sw);
                NoteRoundTrip(sw.Elapsed.TotalSeconds, failed: false, isWrite);

                if (resp.Length != BufferSize)
                {
                    lastReason = $"EC 返回长度 {resp.Length} 字节（应为 {BufferSize}）";
                    // 半截帧 = 通道不稳。重试前按**写间隔**等一等，别 50 ms 又灌一条：
                    // 同样的道理，固件还在收尾时补发就是给自己挖坑。
                    gap = Math.Max(gap ?? 0, Spec.MinGap);
                    continue;
                }
                if (verifyEcho && !EchoMatches(resp, group, sub))
                {
                    lastReason = $"回显不符（收到 {Hex(resp.AsSpan(0, 4))}，"
                                 + $"期望 {group:X4}/{sub:X4}）——缓冲区被其它进程抢占";
                    gap = Math.Max(gap ?? 0, Spec.MinGap);
                    continue;
                }

                LastError = null;
                Breaker.Success();
                if (Channel.Success())
                    Console.Error.WriteLine(Loc.T("[ec] 通道闩锁已解除：EC 恢复应答，收发全部放行"));
                if (isWrite) _lastWrite = (_lock, waitMs, delayMs, attempt.PutMs, attempt.GetMs, workerMs);
                return resp;
            }
        }
        finally
        {
            // ⚠️ 探通名额必须在"根本没发出去"时归还（2026-12-10 审查）：
            //    上面那些闸门（通道被占 / 已释放 / 关机中 / 原厂在跑 / 断路器冷却）一旦挡掉
            //    那条被允为探针的读，`_probing` 会一直留在 true，而解除它只有
            //    Channel.Success()/Fail() 两条 —— 两者都要求真的发过一趟往返。
            //    于是此后每一条命令都撞「探通往返在途」，通道**永久锁死**，只有重启程序能恢复。
            //    最典型的触发：冷却到点那一刻原厂控制中心正好在跑（GateHard 是**会自己消退**的）。
            if (probeHeld) Channel.CancelProbe();
            _holdSince = 0;
            _holdThread = 0;
            Monitor.Exit(_lock);
        }

        LastError = lastReason;
        Breaker.Fail(NowSec, lastReason);
        NoteFailure(sub, isWrite, 0, lastReason);
        if (Channel.Fail(NowSec, lastReason))
            Console.Error.WriteLine(
                Loc.T($"[ec] 探通失败：通道仍不可用，{Channel.Cooldown:0} 秒后再试（{lastReason}）"));
        // 重试耗尽只发生在「回了帧但帧不可信」（长度不符 / 回显被抢）这条分支；
        // 只要其中任何一发已经 Put 上通道，就仍然属于"命令已发出、结果无法确认"，
        // 必须带 NoResponse，让 0x0207 之类的熔断判据与超时路径一致（否则会继续往
        // 可能仍在处理的通道上补发）。
        throw new EcTransportException($"EC 往返失败（试了 {tries} 次）：{lastReason}")
        {
            NoResponse = attempt.Sent,
        };
    }

    /// <summary>
    /// 一次**失败**往返的主日志（限频 15 秒一条）。
    ///
    /// <para>
    /// 为什么非记不可（2026-12-09 晚现场）：连续调色把 EC 拖慢之后，整个会话里日志
    /// 一个字都没有 —— 只有"6 分钟没有新行"这一个现象。失败原因只存在 `LastError` 与
    /// 断路器状态里，用户导出日志也看不到哪条命令、等了多久、报的什么错，
    /// 只能靠猜。写操作本来就少，限频之后不会刷屏。
    /// </para>
    /// </summary>
    private static void NoteFailure(ushort sub, bool isWrite, double seconds, string reason, Exception? error = null)
    {
        var now = NowSec;
        if (now - _lastFailLogAt < 15) return;
        _lastFailLogAt = now;
        var dir = isWrite ? "写" : "读";
        var spent = seconds > 0 ? $"（本次阻塞 {seconds * 1000:0} ms）" : "";
        Console.Error.WriteLine(Loc.T($"[ec] 往返失败 {CmdTable.Hex(sub)} {dir}{spent}：{reason}"));
        if (error is not null) Console.Error.WriteLine(error);
    }

    /// <summary>上一条失败日志的时刻（限频用，静态：进程级）。</summary>
    private static double _lastFailLogAt;

    /// <summary>
    /// 等 EC 锁超过 1 秒时记一行（限频 5 秒），并带上**等待方自己的**调用栈。
    ///
    /// <para>
    /// 为什么要它（2026-12-09 晚现场）：连续调背光颜色之后，窗口与托盘一起无响应，
    /// 后端却照常应答、EC 也没有失败与慢往返 —— 那种现象只有两种可能：
    /// 界面线程自己阻塞在某一步，或者它排在 EC 锁上等一个很慢的采样帧。
    /// 前者靠界面心跳的步骤标记定位，后者只能在这里量：等待方知道自己在等多久，
    /// 也拿得到自己的栈（<c>Environment.StackTrace</c> 就是当前线程的）。
    /// </para>
    /// <para>
    /// ⚠️ 只在**真的等过**（TryEnter 失败）时调用；正常路径零成本。
    /// </para>
    /// </summary>
    private static void NoteLockWait(double waited, ushort sub, bool isWrite)
    {
        if (waited < 1) return;
        var now = NowSec;
        if (now - _lastLockWaitLog < 5) return;
        _lastLockWaitLog = now;
        Console.Error.WriteLine(
            Loc.T($"[ec] 等 EC 锁 {waited:0.0} 秒才发 {CmdTable.Hex(sub)}（{(isWrite ? "写" : "读")}，")
            + Loc.T($"线程 {Environment.CurrentManagedThreadId}）："));
        // 栈只印前十行：再长就没人看了，足够认出是哪条调用链
        var frames = Environment.StackTrace.Split('\n');
        for (var i = 1; i < Math.Min(frames.Length, 12); i++)
            if (!string.IsNullOrWhiteSpace(frames[i]))
                Console.Error.WriteLine("    " + frames[i].Trim());
    }

    private static double _lastLockWaitLog;

    // ---------------------------------------------------------------- 锁归属（诊断）
    // 与 ModelStore 的同一套用途：界面卡死时 `/api/debug/mem` 的 locks 段要能说出
    // "EC 锁现在在哪个线程手里、拿了多久"，而那个口自己不取锁。
    // ⚠️ 静态字段：进程里只有一条 EC 通道，实例只有一只（见 Channel 的注释）。
    private static int _holdThread;
    private static double _holdSince;

    /// <summary>当前持有 EC 锁的托管线程 id（0 = 没人在持）。</summary>
    public static int LockOwnerThread() => Volatile.Read(ref _holdThread);

    /// <summary>EC 锁已经被持有多少秒（0 = 没人在持）。</summary>
    public static double LockHeldSeconds()
    {
        var since = Volatile.Read(ref _holdSince);
        return since <= 0 ? 0 : NowSec - since;
    }

    /// <summary>一次往返的计数（成功 / 失败都要记，Stats 的差分才准）。</summary>
    private void CountOp(Stopwatch sw)
    {
        Interlocked.Increment(ref _opsCount);
        Interlocked.Exchange(ref _opsSeconds, Math.Round(
            Volatile.Read(ref _opsSeconds) + sw.Elapsed.TotalSeconds, 6));
    }

    // ---------------------------------------------------------------- 慢往返自动降速

    /// <summary>一次往返超过这个秒数就算"EC 忙"（正常本机 &lt;15 ms，慢一档也就几十毫秒）。</summary>
    private const double SlowRoundTripSec = 0.4;

    /// <summary>连续几次慢往返就降速。</summary>
    private const int SlowHitsToThrottle = 3;

    /// <summary>降速保持多久（秒）：期间读间隔抬到 <see cref="SlowReadGap"/>，到期自动回落。</summary>
    private const double SlowHoldSeconds = 60;

    /// <summary>降速期间的读间隔（秒）。</summary>
    private const double SlowReadGap = 0.5;

    /// <summary>一次**写**往返超过这个秒数就算"EC 被写拖住了"（正常写 ~46 ms）。</summary>
    private const double SlowWriteSec = 0.25;

    /// <summary>写降速期间的写/写批间隔（秒）。</summary>
    private const double SlowWriteGap = 0.35;

    private int _slowHits;
    private double _slowReadGapUntil;
    private double _slowWriteGapUntil;

    /// <summary>
    /// 记一次往返的耗时，连着慢就自动把**读**间隔压下来。
    ///
    /// <para>
    /// 为什么要它（2026-12-07 现场）：EC 是一颗 8051，平时一条读 10~15 ms 就回来了；
    /// 一旦它因为别的原因忙起来（固件内部忙等、键盘扫描打断、上一次写还没落地），
    /// 我们还按 50 ms 一拍地灌，只会让它更忙 —— 而"我们灌得越快、它越回不来"这件事
    /// 在日志里看不出来（`us.ec` 只记平均值，慢的那几发被平均掉了）。
    /// 这条规则只做一件事：**连续三发超过 400 ms，就把读间隔抬到 500 ms 并保持 60 秒**。
    /// </para>
    /// <para>
    /// ⚠️ 只降不升：正常时永远按档案的 <c>read_gap</c> 走，不替没实测过的机型提速。
    /// ⚠️ 滑块拖亮度那种连续写不受影响（写有自己的间隔与写批），这里只管"读 → 读"。
    /// </para>
    /// <para>
    /// **写**另有一条（2026-12-09 晚，连续调色现场）：一发**写**超过 600 ms 就说明 EC 的
    /// 状态机没跟上（`0x0100` 要等两次 `LKBE` 握手，LED 引擎被反复重触发时越等越久）。
    /// 这时立刻停掉"写批连发"、把写间隔抬到 350 ms 并保持 60 秒 —— 用户看到的是
    /// "调色稍慢一点"，而不是十条命令背靠背把 EC 拖到看门狗响。
    /// 触发即生效（不需要连三发）：写本来就稀疏，一次 600 ms 已经是异常。
    /// </para>
    /// </summary>
    private void NoteRoundTrip(double seconds, bool failed, bool isWrite = false)
    {
        // 写慢：立刻降速，不参与下面"连续三次"的计数（那套是给每秒几十发的读用的）。
        if (isWrite && seconds >= SlowWriteSec)
        {
            var t = NowSec;
            if (t >= _slowWriteGapUntil)
                Console.Error.WriteLine(
                    Loc.T($"[ec] 一次写往返 {seconds * 1000:0} ms（正常约 46 ms）⇒ 停止写批连发，")
                    + Loc.T($"写间隔临时降到 {SlowWriteGap * 1000:0} ms，{SlowHoldSeconds:0} 秒后恢复"));
            _slowWriteGapUntil = t + SlowHoldSeconds;
        }

        if (!failed && seconds < SlowRoundTripSec)
        {
            _slowHits = 0;
            return;
        }
        if (++_slowHits < SlowHitsToThrottle) return;

        _slowHits = 0;
        var now = NowSec;
        if (now >= _slowReadGapUntil)
            Console.Error.WriteLine(
                Loc.T($"[ec] 连续 {SlowHitsToThrottle} 次往返超过 {SlowRoundTripSec * 1000:0} ms")
                + Loc.T($"（最近一次 {seconds * 1000:0} ms）⇒ 读间隔临时降到 {SlowReadGap * 1000:0} ms，")
                + Loc.T($"{SlowHoldSeconds:0} 秒后恢复"));
        _slowReadGapUntil = now + SlowHoldSeconds;
    }

    /// <summary>当前生效的"慢往返"读间隔（没在降速期就是 0）。只在 <see cref="_lock"/> 内读。</summary>
    private double SlowReadGapNow() => NowSec < _slowReadGapUntil ? SlowReadGap : 0;

    /// <summary>当前生效的"慢写"间隔（没在降速期就是 0）。只在 <see cref="_lock"/> 内读。</summary>
    private double SlowWriteGapNow() => NowSec < _slowWriteGapUntil ? SlowWriteGap : 0;

    private static bool EchoMatches(byte[] resp, ushort group, ushort sub)
        => resp[0] == (byte)(group & 0xFF)
           && resp[1] == (byte)(group >> 8)
           && resp[2] == (byte)(sub & 0xFF)
           && resp[3] == (byte)(sub >> 8);

    private static string Hex(ReadOnlySpan<byte> b)
        => string.Join(" ", b.ToArray().Select(x => x.ToString("X2")));

    /// <summary>
    /// 开一个「写批」：块内的**写**命令用 <paramref name="gap"/> 当间隔（**不受 min_gap 下限约束**），
    /// 块一结束立刻恢复成普通写间隔。
    ///
    /// 用途只有一个 —— 一次用户操作要连发多条写的时候（三区同色 / 神光同步，
    /// 一条 `0x0100` 只能写一个地址）。以前那三条之间各等 0.45s，用户看到的是
    /// 「A 区变红 … 一秒后 B 区变红 … 再一秒 C 区」，而原厂是三条背靠背发出去 ⇒ 同时变。
    ///
    /// 为什么能这么压：`0x0100` 分支内部对 EC 有两次忙等（`While(ECRD(LKBE) ≠ …)`），
    /// 上一条没落地时后一条的 `Put()` 自己会阻塞 —— 节流在这里只是防"我们自己灌太快"，
    /// 不是硬件要求。写完之后的那条**读**仍按写间隔等（`_lastWasWrite` 不动），
    /// 所以「写后别立刻读」这条规矩没被放开。
    ///
    /// <paramref name="gap"/> 由调用方从 <see cref="BurstGap"/> 取；没标定过 `burst_gap` 的机型
    /// 根本没有这个值，<see cref="EcHal"/> 那边会走逐条路径。
    /// </summary>
    public IDisposable WriteBurst(double gap) => new EcWriteBurst(this, gap);

    /// <summary>
    /// 严格串行 + 节流。节流是**人为间隔**，Stats 不计它。
    ///
    /// 等多久取决于**上一条**命令和这一条的方向：
    /// <code>
    ///   在写批里、且是批内点名的那条写 ⇒ 批间隔（burst_gap，标定值 20ms）  ← 一次操作的多条写
    ///   在写批里、但写的是**别的**命令 ⇒ 按普通写间隔（写批不替它开路）
    ///   写 → 写（同一子命令）  ⇒ burst_gap                    ← 用户连着拖/连点同一条命令
    ///   写 → 写（不同子命令）  ⇒ 写间隔（max(DefaultGap, MinGap)）
    ///   读 → 写               ⇒ 0（不等）                      ← 2026-11-15 放开，见下
    ///   写 → 读               ⇒ 写间隔（固件要落地）
    ///   读 → 读               ⇒ ReadGap（本机 0，实测往返 ~10ms）；EC 连续慢时临时抬到 500ms
    /// </code>
    ///
    /// <para>
    /// **为什么「读 → 写」可以不等（2026-11-15）**：0.45 s 这条间隔原本是"发完一条命令
    /// 别急着灌下一条"，它保护的是两种情形 —— **写之后固件还在改状态机**（所以写→读、
    /// 写→写 必须等），以及"我们自己别灌太快"。但"读→写"里上一条只是一次读组查询，
    /// 它不改变任何状态机，`Put()` 返回时 EC 早就处理完了。
    /// </para>
    /// <para>
    /// 而它卡住的恰恰是**用户看得见的那一段**：点一下风扇/背光/亮度的 HTTP 请求会落到
    /// `Throttle`，上一条几乎总是采样线程刚发的那发读 —— 于是每一次单击都要先白等
    /// 0.43 s 才把命令发出去。实测 `/api/ec/fan` 的响应时间 ≈ 450 ms 就是这么来的
    /// （EC 真实往返只有 ~10 ms）。放开之后单击的延迟回到"一次往返"的量级，
    /// 而**写之后那两条规矩一个字都没动**：写完的下一发读照样等写间隔。
    /// </para>
    ///
    /// <para>
    /// **为什么「写 → 写（同一子命令）」可以按 burst_gap**：用户拖亮度滑块 / 连点亮度，
    /// 发的都是同一条 0x0100，写的是同一组寄存器，后一次覆盖前一次。档案里标了
    /// `burst_gap` 的机型（本机 20 ms，原厂连发三个区的实证）才有这个快通道；
    /// 没标定的机型仍然逐条按写间隔走 —— 未知模具的行为一个字都不改。
    /// </para>
    /// </summary>
    private void Throttle(double? gap, bool isWrite, ushort sub)
    {
        double g;
        if (isWrite && EcWriteBurst.GapFor(this, sub) is { } burst)
            // 背靠背发。但 EC 被写拖慢时**取消连发** —— 那一批里的第二条
            // 正好是"往还在等握手的通道上顶命令"（见 NoteRoundTrip 的写降速）。
            g = Math.Max(burst, SlowWriteGapNow());
        else if (isWrite && _lastWasWrite)
            // 写→写：同一条命令的重复写走档案 burst_gap（没标定就退回写间隔）。
            // ⚠️ 调用方显式给了 gap 就不抢它的（诊断/探针要精确控制间隔时用）。
            g = gap is null && _lastSub == sub && Spec.BurstGap > 0
                ? Math.Max(Math.Clamp(Spec.BurstGap, 0.001, 5.0), SlowWriteGapNow())
                : Math.Max(gap ?? DefaultGap, Spec.MinGap);
        else if (isWrite)
            g = gap ?? 0;                                // 读→写：不等人为间隔（显式 gap 照尊重）
        else if (_lastWasWrite)
            g = Math.Max(gap ?? DefaultGap, Spec.MinGap);  // 写→读：等固件落地
        else
            // 读→读：档案 read_gap 是**下限**，调用方显式给了更大的 gap 要照尊重 ——
            // 旧写法 `Math.Max(0, ReadGap)` 把显式 gap 直接丢掉，于是 0x0207 的
            // "串帧重读"（SamePayload 后按 min_gap 再读一次）实际只等了 read_gap(50ms)，
            // 又拿到同一帧 ⇒ sys_replay=true ⇒ 三风扇机型第三路读数这一拍照样被丢。
            g = Math.Max(Math.Max(0, ReadGap), Math.Max(gap ?? 0, SlowReadGapNow()));

        var elapsed = _sinceLastCall.Elapsed.TotalSeconds;
        var wait = g - elapsed;
        if (wait > 0) Thread.Sleep(TimeSpan.FromSeconds(wait));
        _sinceLastCall.Restart();

        // 更新在**发出之前**：哪怕这一条抛了，下一条也该按"刚发过写"来等
        _lastWasWrite = isWrite;
        _lastSub = sub;
    }

    /// <summary>
    /// 一次真实的往返：写 BufferBytes → Put → **重取实例**读回。
    ///
    /// 三个细节都不能省：
    /// 1. 必须重取实例 —— Put 之后原对象的属性不保证刷新（所以每次都重新取，不复用旧对象）；
    /// 2. 不能复用上一次的缓冲区 —— 那正是"读到别人的应答"的来源；
    /// 3. 属性赋值要按实际声明类型试 —— 档案声明是 `UInt8[]`，但不同固件可能是别的。
    ///
    /// ⚠️ **不再每拍枚举**（2026-12-08）：实例路径第一次枚举后缓存，之后按路径定点 Get；
    ///    读回的那只实例留作下一轮写入，上一只当场 Dispose。旧写法每拍都
    ///    `ManagementClass.GetInstances()` 建 COM 枚举器 + ManagementObject + 属性字典，
    ///    是每拍 ~50 KB 托管分配和原生句柄锯齿的主要来源。路径失效会自动回退枚举。
    /// </summary>
    /// <summary>
    /// 带看门狗的 <see cref="ExchangeOnce"/>：`Put` 超过 <see cref="ExchangeTimeoutMs"/>
    /// 没回来就判定通道卡死，**并交给闩锁**（<see cref="EcChannelLatch"/>）决定之后怎么走。
    ///
    /// <para>
    /// 卡住的那次调用会留在后台线程里 —— 它可能永远不返回，这是没法中断的（COM 同步调用）。
    /// 正确性靠两道：闩锁挡住 `Exchange` 入口（后续请求一条都不发），以及
    /// `ExchangeOnce` 自己在动缓冲区**之前**再判一次（挡住被放弃的那条线程继续往下走）。
    /// 少了后一道，"此后一个字节都不再发"就是空话 —— 那条线程会在用户已经去拔电时
    /// 把命令顶进通道（2026-12-09 复核）。
    /// </para>
    /// <para>
    /// ⚠️ 第二道用的是**这一发自己的**放弃标记（<see cref="Attempt"/>），不再是"全进程卡死"
    /// 这个常量：冷却到点后闩锁会放一条读探通，那条读同样走 `ExchangeOnce`，
    /// 用全局标记会把它自己也挡死（2026-12-09 晚，改成可自愈时才允许出现探针）。
    /// </para>
    /// </summary>
    private byte[] ExchangeOnceTimed(byte[] request, Attempt attempt)
    {
        // 必须用独占线程，不能用 Task.Run：
        //    Exchange 是在 lock(_lock) 里同步等这一段的，本进程又到处用 Task.Run 跑 HTTP /
        //    UI 后台活。线程池一旦被占满，新任务可能 8 秒都没轮到执行 —— 那会把"线程池忙"
        //    误判成"EC 卡死"，而且这个任务稍后照样会发 Put（与闩锁的承诺相反）。
        var worker = _worker ??= new WmiWorker<byte[]>();
        var task = worker.Start(() => ExchangeOnce(request, attempt));
        // Preserve the actual COM exception instead of Task.Wait's wrapper.
        try
        {
            if (task.Wait(ExchangeTimeoutMs)) return task.GetAwaiter().GetResult();
        }
        catch (AggregateException)
        {
            worker.Dispose();
            _worker = null;
            return task.GetAwaiter().GetResult();
        }

        // 8 秒是看门狗的判定阈值，不是这一次调用实际等了多久：Put 是同步 COM，
        // 放弃等待后那条线程仍可能阻塞几分钟才抛。两件事分开说，免得日志里出现
        // "往返失败 580720 ms：超过 8 秒没有返回" 这种自相矛盾的结论。
        var reason = $"EC 未响应：超过 {ExchangeTimeoutMs / 1000} 秒未返回（看门狗判定阈值，"
                     + "同步调用实际等待时间可能更长）。固件可能卡在一条命令上。"
                     + "控制中心会在冷却后自动用一条读重试，反复出现时请拔电 30 秒后再启动本程序。";
        attempt.Abandoned = true;                 // 那条线程从此不许再动缓冲区
        // 宽限期后的读探针必须能独立执行，不能排在挂起的调用后面。
        worker.Dispose();
        _worker = null;
        _sessions.Reset(); // 下一条探针独立建连；在途调用持有的对象由它自己收尾释放。
        Channel.Arm(reason, task, NowSec);
        Console.Error.WriteLine(
            Loc.T($"[ec] 看门狗：一次往返超过 {ExchangeTimeoutMs / 1000} 秒未返回 ⇒ 暂停全部收发，")
            + Loc.T($"{(int)EcChannelLatch.FirstCooldownSeconds} 秒后用一条读探通（{Channel.Reason}）"));
        // 那次调用迟早会抛（或被放弃）；不观察它的异常，别让它污染未观察异常回调。
        _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                              TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        // 看门狗超时**一律算"发了没回"**：那条线程还在往下走，命令随时可能顶进通道，
        // 这正是 `0x0207` 熔断要防的情形（`attempt.Sent` 在这里反而不可信 —— Put 阻塞中还没返回）。
        throw new EcTransportException(reason) { NoResponse = true };
    }

    /// <summary>
    /// 一发往返的"遗弃标记"：看门狗超时后把它立起来，被放弃的那条线程在每个
    /// **动缓冲区之前**的检查点看它一眼。
    /// </summary>
    private sealed class Attempt
    {
        public volatile bool Abandoned;

        /// <summary>这一发有没有真的 <c>Put</c> 上通道（由工作线程写、<see cref="Exchange"/> 读）。</summary>
        public volatile bool Sent;
        public double PutMs, GetMs;
    }

    private byte[] ExchangeOnce(byte[] request, Attempt attempt)
        => _sessions.Run(session => ExchangeOnce(session, request, attempt));

    private byte[] ExchangeOnce(WmiSession session, byte[] request, Attempt attempt)
    {
        // ⚠️ 被看门狗放弃的那一轮会**继续往下跑**（同步 COM 调用没法中断）：
        //    这个标记是在这条线程之外立的，这里必须在动缓冲区**之前**再判一次 ——
        //    否则"此后一个字节都不再发"就是一句空话，用户已经按提示去拔电了，
        //    这一条还会在这时把命令顶进去（2026-12-09 复核）。
        if (attempt.Abandoned) throw new EcTransportException("这一发已被看门狗放弃");

        var mo = session.Instance ??= GetFreshInstance(session)
            ?? throw new EcTransportException("未找到 RW_GMWMI 实例（需要管理员权限？）");

        if (!AssignBuffer(mo, request, out var assignDetail))
            throw new EcTransportException($"无法写入 BufferBytes：{assignDetail}");

        // 最后一刻再判一次：AssignBuffer 与 Put 之间是这条线程唯一还能刹住的地方。
        if (attempt.Abandoned) throw new EcTransportException("这一发已被看门狗放弃");

        var putStart = NowSec;
        mo.Put(BufferPutOptions);
        // 命令此刻**已经在通道上了**：此后任何失败（拿不到实例 / 读不回缓冲区）都是
        // "发出去没拿到应答"，而不是"根本没发"。这个区分决定 0x0207 要不要熔断。
        attempt.Sent = true;
        var getStart = NowSec;
        attempt.PutMs += (getStart - putStart) * 1000;
        // Put 之后必须换一只新实例读回（原对象的属性不保证刷新）。
        // 按路径定点 Get；路径失效时 GetFreshInstance 自己会回退到全枚举。
        var fresh = GetFreshInstance(session)
            ?? throw new EcTransportException("Put 之后重取不到实例");
        attempt.GetMs += (NowSec - getStart) * 1000;

        byte[] result;
        try
        {
            var value = fresh["BufferBytes"];
            result = AsBytes(value)
                ?? throw new EcTransportException(
                    $"BufferBytes 类型未识别（{value?.GetType().Name ?? "null"}）");
        }
        catch
        {
            // 读失败就别把它留成下一轮的写入对象
            fresh.Dispose();
            throw;
        }

        // 这只刚读回来的一定是新的，留作下一轮写入用；上一只（已 Put 过）放手。
        // ⚠️ 超时的那一轮会先立遗弃标记、把 Exchange 放掉，而这段仍在后台跑；
        //    Dispose 也可能已经把实例收了。这两种情况下绝不能把 fresh 写回 _instance
        //    （否则复活一只已释放的 COM 对象，并与 Dispose 争抢同一字段）。
        if (attempt.Abandoned || _disposed)
        {
            fresh.Dispose();
            return result;
        }
        if (!ReferenceEquals(session.Instance, fresh))
        {
            session.Instance?.Dispose();
            session.Instance = fresh;
        }
        return result;
    }

    /// <summary>按声明类型依次尝试赋值。见 P0 spike 里的四种兜底。</summary>
    private static bool AssignBuffer(ManagementObject mo, byte[] buf, out string detail)
    {
        detail = "";
        try
        {
            mo["BufferBytes"] = buf;
            detail = "byte[]";
            return true;
        }
        catch (Exception e1)
        {
            try
            {
                mo["BufferBytes"] = buf.Select(b => (ushort)b).ToArray();
                detail = "ushort[]";
                return true;
            }
            catch (Exception e2)
            {
                detail = $"byte[]/{e1.GetType().Name}: {e1.Message}; ushort[]/{e2.GetType().Name}: {e2.Message}";
                return false;
            }
        }
    }

    /// <summary>WMI 数组值 → byte[]。</summary>
    public static byte[]? AsBytes(object? v) => v switch
    {
        null => null,
        byte[] b => b,
        ushort[] u => u.Select(x => (byte)x).ToArray(),
        sbyte[] sb => sb.Select(x => (byte)x).ToArray(),
        int[] i => i.Select(x => (byte)x).ToArray(),
        object[] o => o.Select(Convert.ToByte).ToArray(),
        _ => null,
    };

    /// <summary>
    /// 取（并挑出）`RW_GMWMI` 的实例。
    ///
    /// ⚠️ **两处都必须 Dispose**（2026-11-02 修）：
    ///    · `ManagementClass` 缓存成一份 —— 它只是一条通往 `IWbemServices` 的 RCW，
    ///      内容不会变，每来一次往返新建一份纯属白烧；
    ///    · `GetInstances()` 返回的集合**自己就是 COM 枚举器**，不 Dispose 就只会等
    ///      终结器来收 —— 每秒 2~3 次往返 ⇒ 每秒几个原生对象挂在终结器队列上，
    ///      这就是托盘态工作集"慢慢爬回来"的真因（内存 30 → 60 MB、句柄 745~1050 锯齿）。
    /// </summary>
    private ManagementObject? FindInstance(WmiSession session)
    {
        var mc = session.Class ??= new ManagementClass(session.Scope, new ManagementPath(Spec.Class), null);
        using var all = mc.GetInstances(InstancesOptions);
        ManagementObject? first = null;
        foreach (ManagementObject mo in all)
        {
            var name = mo["InstanceName"] as string;
            if (name == Spec.Instance)
            {
                first?.Dispose();      // 之前留下的"备胎"没人要了
                CachePath(session, mo);
                return mo;
            }
            if (first is null) first = mo;
            else mo.Dispose();
        }
        if (first is not null) CachePath(session, first);
        return first;
    }

    /// <summary>记下实例路径，供后续往返按路径定点 Get（拿不到就继续走枚举）。</summary>
    private static void CachePath(WmiSession session, ManagementObject mo)
    {
        try { session.InstancePath = mo.Path.Path; } catch { /* 路径拿不到就维持原样 */ }
    }

    /// <summary>
    /// Put 之后重取实例：优先按缓存路径定点 Get，**路径失效才退回全枚举**。
    ///
    /// 为什么值得换（2026-12-08）：旧写法每拍都走 <see cref="FindInstance"/>，也就是
    /// `ManagementClass.GetInstances()` —— 它内部建 COM 枚举器 + ManagementObject + 属性字典，
    /// 是每拍 ~50 KB 托管分配和原生句柄锯齿的主要来源。类实例在这台机器上是单例，
    /// 路径稳定；按路径 Get 拿到的是**同一时刻的新快照**（BufferBytes 是共享黑板，
    /// 每次 Get 都重新从 WMI 取值），语义与枚举后取第一个完全一致。
    /// ⚠️ 失败一律回退枚举，绝不拿旧对象冒充新应答 —— 那正是回显校验要防的事。
    /// </summary>
    private ManagementObject? GetFreshInstance(WmiSession session)
    {
        var path = session.InstancePath;
        if (string.IsNullOrEmpty(path)) return FindInstance(session);

        ManagementObject? fresh = null;
        try
        {
            // 选项在构造时给（net10 的 ManagementObject.Get 没有 "只带 options" 的重载），
            // 这样重取仍然受 15 s 上限约束，不会无限期卡住采样线程。
            fresh = new ManagementObject(session.Scope, new ManagementPath(path), InstanceGetOptions);
            fresh.Get();
            return fresh;
        }
        catch (Exception e)
        {
            fresh?.Dispose();
            session.InstancePath = null;      // 实例被重建 / 路径过期：下次重新枚举
            if (Interlocked.Exchange(ref _fallbackLogged, 1) == 0)
                Console.WriteLine(Loc.T("[ec] 按路径重取 WMI 实例失败，已回退枚举：") + e.Message);
            return FindInstance(session);
        }
    }

    /// <summary>
    /// 纯读黑板：只重取实例读 <c>BufferBytes</c>，**不 Put、不触发 WSAA**。
    ///
    /// 观察会话用它高频抓原厂写命令：原厂写 BufferBytes → Put 之后，那 32 字节报文
    /// 残留在跨进程共享的单槽里，直到下一次被覆盖。覆盖来自**任何进程**的写（含我们自己
    /// 读组走的「写 BufferBytes 再 Put」，那一帧会以 0xFA00 开头 —— 调用方要把它过滤掉）。
    ///
    /// 与 <see cref="Exchange"/> 的区别：Exchange 是「写→Put→重取读回」的往返，
    /// 会真的往 EC 发一条命令；这里**一个字节都不写**，只读最后一次 Put 留下的值。
    /// </summary>
    /// <exception cref="EcTransportException">枚举不到实例 / BufferBytes 类型未识别。</exception>
    public byte[] PeekBuffer()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return _sessions.Run(session =>
            {
                var mo = session.Peek ??= FindInstance(session)
                    ?? throw new EcTransportException("未找到 RW_GMWMI 实例（需要管理员权限？）");
                mo.Get();
                var value = mo["BufferBytes"];
                return AsBytes(value)
                    ?? throw new EcTransportException(
                        $"BufferBytes 类型未识别（{value?.GetType().Name ?? "null"}）");
            });
        }
    }

    public void Dispose()
    {
        _disposed = true;
        lock (_lock)
        {
            _worker?.Dispose();
            _worker = null;
            _sessions.Dispose();
        }
        _owner.Dispose();
    }

    // All COM objects belong to one session. A failed or abandoned exchange retires
    // the entire session, including the connection and enumeration class.
    private sealed class WmiSession(EcSpec spec) : IDisposable
    {
        private ManagementScope? _scope;
        public ManagementScope Scope
        {
            get
            {
                if (_scope is not null) return _scope;
                var scope = new ManagementScope(@"\\.\" + spec.Namespace.TrimStart('\\'),
                    new ConnectionOptions
                    {
                        Impersonation = ImpersonationLevel.Impersonate,
                        EnablePrivileges = true,
                        Timeout = TimeSpan.FromSeconds(8),
                    });
                scope.Connect();
                return _scope = scope;
            }
        }

        public ManagementObject? Instance;
        // Observation reuses a dedicated Get-only handle, avoiding enumeration
        // and COM allocation on every high-frequency sample.
        public ManagementObject? Peek;
        public ManagementClass? Class;
        // Stable instance path avoids enumerating the class on each round trip.
        public string? InstancePath;

        public void Dispose()
        {
            // Cleanup must not hide the original transport error.
            try { Instance?.Dispose(); } catch { }
            try { Peek?.Dispose(); } catch { }
            try { Class?.Dispose(); } catch { }
            Instance = null;
            Peek = null;
            Class = null;
            InstancePath = null;
            _scope = null;
        }
    }
}
