namespace QControl.Core.Ec;

/// <summary>
/// EC 通道的**看门狗闩锁**：一次往返超时没回来之后，决定「还发不发、什么时候发、发什么」。
///
/// <para>
/// 为什么需要它（2026-12-09 现场，两次）：EC 是一颗 8051，`0x0100`（键盘背光）在固件里要
/// 等两次 `LKBE` 硬件握手，连续调色时这条命令会越等越久；某一发超过看门狗时限后，
/// 原来的写法把「通道卡死」立成进程级常量 —— 此后读也不发、写也不发，**只有重启程序才能恢复**。
/// 而事实是 EC 本身没坏（原厂控制中心同一时刻照常可用），被放弃的那次往返到底有没有回来、
/// 通道到底空没空，原来的实现根本不去看。
/// </para>
///
/// <para>
/// 三态（与 <see cref="EcBreaker"/> 同一个思路，但管的是另一件事 —— 那个管「连续失败」，
/// 这个管「上一发还没回来」）：
/// <list type="bullet">
/// <item><b>正常</b>：闩锁没落下，照常收发；</item>
/// <item><b>锁死</b>：一个字节都不发。原因有二 —— 被放弃的那次往返**可能仍在通道上**
///   （此时再发一条就是往正在处理的通道上顶第二条）；或者冷却没到；</item>
/// <item><b>探通</b>：冷却到点、且那次往返已经结束 ⇒ **只放一条读**。成功就整段恢复；
///   失败就重新锁上，冷却翻倍（10 → 20 → 40 → … → 120 秒封顶）。</item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ **只有读能当探针**（<see cref="Allow"/> 的 <c>isWrite=false</c>）：通道刚缓过来时拿一条
/// 写去试，代价是把固件再钉一次；读不改变任何状态机，探不通也不亏。
/// </para>
/// <para>
/// ⚠️ 被放弃的那条往返超过 <see cref="InFlightGraceSeconds"/> 还没返回时**不再无限等它**
/// （那种情况下"程序再也不发"与"通道真死了"没有区别，用户只能重启）：破例放一条读，
/// 结果由探针自己证明。发出去的第二条会被 ACPI EC 驱动串行化，不会与在途那条交错。
/// </para>
/// <para>
/// 时间一律由调用方传入（秒，单调递增）—— 判定器不读时钟，单测可以直接喂假时间。
/// </para>
/// </summary>
public sealed class EcChannelLatch
{
    /// <summary>第一次锁死后的冷却（秒）。</summary>
    public const double FirstCooldownSeconds = 10;

    /// <summary>冷却上限（秒）。</summary>
    public const double MaxCooldownSeconds = 120;

    /// <summary>等被放弃的那次往返返回的宽限期（秒），超时改放一条读探通。</summary>
    public const double InFlightGraceSeconds = 60;

    private readonly object _lock = new();
    private string? _reason;
    private Task? _pending;
    private double _since;
    private double _cooldown = FirstCooldownSeconds;
    private bool _probing;

    /// <summary>闩锁有没有落下（落下 = 现在一个字节都不发，或只放一条读探通）。</summary>
    public bool Armed { get { lock (_lock) return _reason is not null; } }

    /// <summary>此刻是否有一条探通往返在途（诊断用）。</summary>
    public bool Probing { get { lock (_lock) return _probing; } }

    /// <summary>锁死的原因原文（没锁死 = null）。</summary>
    public string? Reason { get { lock (_lock) return _reason; } }

    /// <summary>当前冷却（秒）。 </summary>
    public double Cooldown { get { lock (_lock) return _cooldown; } }

    /// <summary>
    /// 看门狗判定通道卡死：<paramref name="pending"/> 是被放弃的那次往返（可能永远不返回，
    /// 也可能几十秒后才返回 —— 它 <c>IsCompleted</c> 之前不许再往通道里塞命令）。
    ///
    /// 已经锁死时再调（又一次看门狗）不重置冷却：那说明这一轮探通也没成，
    /// 冷却该由 <see cref="Fail"/> 翻倍，不该退回最短。
    /// </summary>
    public void Arm(string reason, Task? pending, double now)
    {
        lock (_lock)
        {
            if (_reason is null) _cooldown = FirstCooldownSeconds;
            _reason = reason;
            _pending = pending;
            _since = now;
            _probing = false;
        }
    }

    /// <summary>
    /// 这条命令现在能不能发。返回 null = 放行；否则返回给用户看的原因。
    /// <paramref name="probe"/> = true 表示放行的这一条是**探通用的读**（调用方据此记日志）。
    ///
    /// ⚠️ 一次只放一条探针：并发进来的第二条仍然被挡（<see cref="_probing"/>）。
    /// </summary>
    public string? Allow(double now, bool isWrite, out bool probe)
    {
        probe = false;
        lock (_lock)
        {
            if (_reason is not { } reason) return null;

            // ① 被放弃的那次往返还没结束：通道上可能仍压着一条命令。
            if (_pending is { IsCompleted: false })
            {
                if (now - _since < InFlightGraceSeconds)
                    return $"{reason}（上一次往返仍未返回，暂不发送新命令）";
                // 过了宽限：当成"可能已经空出"处理，但只放一条读。
                if (isWrite) return $"{reason}（要有一条读往返成功之后才恢复写入）";
                if (_probing) return $"{reason}（探通往返在途）";
                _probing = true;
                probe = true;
                return null;
            }

            // ② 冷却没到：一次都不发，连探针也不放。
            var wait = _since + _cooldown - now;
            if (wait > 0) return $"{reason}（{Math.Ceiling(wait):0} 秒后自动探测）";

            // ③ 到点了：写还要再等一条成功的读（探针只能是读）。
            if (isWrite) return $"{reason}（要有一条读往返成功之后才恢复写入）";
            if (_probing) return $"{reason}（探通往返在途）";
            _probing = true;
            probe = true;
            return null;
        }
    }

    /// <summary>
    /// 被允为探针的那一条**根本没发出去**（被通道所有权 / 关机 / 原厂占用 / 断路器挡在半路）
    /// ⇒ 把探针名额归还，冷却到点后还能再试。
    ///
    /// <para>
    /// ⚠️ 不归还就是一次**永久锁死**（2026-12-10 审查）：解除 <see cref="_probing"/> 只有
    /// <see cref="Success"/> 与 <see cref="Fail"/> 两条路，而两者都要求真的跑过一趟往返。
    /// 于是此后每一条命令都撞「探通往返在途」，只有重启进程能恢复 —— 而触发它的是
    /// 「冷却到点那一刻原厂控制中心正好在跑」这种**自己会消退**的状况。
    /// </para>
    /// <para>
    /// ⚠️ 这里**不动冷却**：命令没上通道，链路没有变差，翻倍冷却只会让恢复更慢。
    /// </para>
    /// </summary>
    public void CancelProbe()
    {
        lock (_lock) _probing = false;
    }

    /// <summary>
    /// 一条往返成功 ⇒ 通道活过来了，闩锁整段复位。
    /// 返回 true = 这一次是**从锁死里恢复**（调用方记一行日志；正常往返返回 false）。
    /// </summary>
    public bool Success()
    {
        lock (_lock)
        {
            if (_reason is null) return false;
            _reason = null;
            _pending = null;
            _probing = false;
            _cooldown = FirstCooldownSeconds;
            return true;
        }
    }

    /// <summary>
    /// 一条往返失败。只有**探通那一条**失败才会重新锁上并翻倍冷却；
    /// 正常收发期间的失败与闩锁无关（那是断路器的活），返回 false。
    /// </summary>
    public bool Fail(double now, string? reason)
    {
        lock (_lock)
        {
            if (!_probing) return false;
            _probing = false;
            _reason = reason ?? _reason;
            _pending = null;
            _since = now;
            _cooldown = Math.Min(_cooldown <= 0 ? FirstCooldownSeconds : _cooldown * 2, MaxCooldownSeconds);
            return true;
        }
    }
}
