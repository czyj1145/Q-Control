namespace QControl.Core.Ec;

/// <summary>
/// EC 链路的一次状态快照（给界面 / 接口用，纯数据）。
/// </summary>
/// <param name="Open">true = 断路器已断开：现在不发任何写命令，读也只放探针。</param>
/// <param name="Fails">当前这一段连续失败次数（成功一次即归零）。</param>
/// <param name="Opens">本次进程累计断开过几次（诊断用，成功不会清零）。</param>
/// <param name="RetryInSeconds">还要等多久才放下一发探针（断开时 &gt; 0）。</param>
/// <param name="LastError">最后一次失败的原文（给用户看"到底哪儿不通"）。</param>
public readonly record struct EcLinkState(
    bool Open, int Fails, int Opens, double RetryInSeconds, string? LastError)
{
    public static EcLinkState Healthy => new(false, 0, 0, 0, null);
}

/// <summary>
/// EC 链路的**断路器**：连续往返失败到一定次数就停下来，别继续往一个不说话的
/// 8051 上灌命令。
///
/// <para>
/// 为什么需要它（现场形态）：EC 本身是一颗 51 单片机，一条命令在固件内部要忙等
/// 几百毫秒（`0x0100` 里那两次 `While(ECRD(LKBE))`）。一旦固件被拖住（上一个进程
/// 留了半条命令、或我们自己连着发），之后每一发都要等到超时才返回 —— 采样线程
/// 被一条条 15 秒的 WMI 调用钉住，界面看着像死了；风扇曲线还在每拍重试，于是
/// 「失败 → 重试 → 更忙 → 更失败」自己转起来。原来的代码只有**单条命令**级别的
/// 重试（`GmWmi.Attempts`），没有"这一段时间 EC 整体不响应"的概念。
/// </para>
///
/// <para>
/// 三态（和常见的断路器一致）：
/// <list type="bullet">
/// <item><b>闭合</b>（正常）：所有命令照发，失败计数一直累加；</item>
/// <item><b>断开</b>：**写命令一条都不发**（返回带原因的失败，不谎报成功），
///   读命令也不发 —— 让采样线程立刻返回，界面显示"EC 无响应"而不是每拍卡 15 秒；</item>
/// <item><b>半开</b>：冷却到点后只放**一条读**当探针。探针成功 ⇒ 闭合；
///   失败 ⇒ 重新断开，冷却翻倍（15 → 30 → 60 → 120 秒封顶）。</item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ 断开期间**只挡读写，不改任何配置**：用户的曲线开关、写入总闸、档位全部原样。
///    冷却结束后探针一通，`HealFanCurve` 会在下一次自愈窗口把曲线重新拉起来 ——
///    恢复是"自动回到原状态"，不需要用户动手，也不假装已经恢复。
/// </para>
/// <para>
/// ⚠️ 时间由调用方传进来（秒，单调递增即可）：判定器本身不读时钟，
///    这样单测能直接喂假时间，不靠 Sleep 等真时间。
/// </para>
/// </summary>
public sealed class EcBreaker
{
    /// <summary>连续失败到几次就断开。一次 Exchange 内部本来已经重试过 <c>attempts</c> 次，
    /// 所以这里的"一次"是**一整条命令彻底失败**（3 次往返都没成）。</summary>
    public int Threshold { get; set; } = 3;

    /// <summary>第一次断开的冷却（秒）。EC 被拖住通常几秒就缓过来了。</summary>
    public double FirstCooldownSeconds { get; set; } = 15;

    /// <summary>冷却上限（秒）。封顶是为了"EC 真死了"时也别永远不再试 —— 插拔/唤醒后能自己好。</summary>
    public double MaxCooldownSeconds { get; set; } = 120;

    private readonly object _lock = new();
    private int _fails;
    private bool _open;
    private int _opens;
    private double _openedAt;
    private double _cooldown;
    private bool _probing;
    private string? _lastError;

    /// <summary>现在是不是断开状态。</summary>
    public bool IsOpen { get { lock (_lock) return _open; } }

    /// <summary>当前这一段连续失败次数。</summary>
    public int Fails { get { lock (_lock) return _fails; } }

    /// <summary>本次进程累计断开次数（诊断）。</summary>
    public int Opens { get { lock (_lock) return _opens; } }

    /// <summary>
    /// 这条命令现在能不能发。<paramref name="now"/> 单位秒。
    ///
    /// 返回 false 时调用方**必须**直接失败（抛 <c>EcTransportException</c>），
    /// 不要"再试一下看看" —— 断路器存在的意义就是别再往里面灌。
    /// 半开状态下第一次调用会占住探针位，并发进来的第二条仍然被挡。
    /// </summary>
    public bool Allow(double now, bool isWrite)
    {
        lock (_lock)
        {
            if (!_open) return true;
            if (isWrite) return false;                       // 断开期间写一律不发
            if (_probing) return false;                      // 一次只放一条探针
            if (now - _openedAt < _cooldown) return false;    // 还没到点
            _probing = true;
            return true;
        }
    }

    /// <summary>一发成功（含探针）⇒ 归零、闭合、冷却恢复到最短。</summary>
    public void Success()
    {
        lock (_lock)
        {
            _fails = 0;
            _probing = false;
            _open = false;
            _cooldown = FirstCooldownSeconds;
        }
    }

    /// <summary>
    /// 一发彻底失败（<c>Exchange</c> 已经用完自己的重试）。
    /// </summary>
    public void Fail(double now, string? reason)
    {
        lock (_lock)
        {
            _fails++;
            if (!string.IsNullOrWhiteSpace(reason)) _lastError = reason;

            if (_probing)
            {
                // 探针也失败 ⇒ 重新断开，冷却翻倍（EC 还是不理人，别 15 秒敲一次）
                _probing = false;
                _open = true;
                _openedAt = now;
                _cooldown = Math.Min(Math.Max(_cooldown, FirstCooldownSeconds) * 2, MaxCooldownSeconds);
                _opens++;
                return;
            }

            if (_open) return;                    // 断开期间不会有正常命令走到这里
            if (_fails >= Threshold) Open(now);
        }
    }

    private void Open(double now)
    {
        _open = true;
        _openedAt = now;
        _cooldown = FirstCooldownSeconds;
        _opens++;
    }

    /// <summary>距离下一发探针还有几秒（没断开 = 0）。</summary>
    public double RetryIn(double now)
    {
        lock (_lock)
            return _open ? Math.Max(0, Math.Round(_openedAt + _cooldown - now)) : 0;
    }

    /// <summary>给界面 / `/api/status` 用的快照。</summary>
    public EcLinkState State(double now)
    {
        lock (_lock)
            return new EcLinkState(_open, _fails, _opens,
                _open ? Math.Max(0, Math.Round(_openedAt + _cooldown - now)) : 0,
                _lastError);
    }

    /// <summary>
    /// 断开发出去的那条失败文案 —— **必须**说清"是我们主动停的"，别让用户以为写成功了。
    /// </summary>
    public string BlockMessage(double now)
    {
        var st = State(now);
        var why = string.IsNullOrWhiteSpace(st.LastError) ? "" : $"，最近原因：{st.LastError}";
        return $"EC 无响应（连续 {st.Fails} 次往返失败），已暂停写入，{st.RetryInSeconds:0} 秒后重试{why}";
    }
}
