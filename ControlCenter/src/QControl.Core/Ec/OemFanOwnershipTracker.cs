namespace QControl.Core.Ec;

/// <summary>
/// 原厂 ControlCenter 的 `FanControlStatus` 注册表值（1 = 原厂启用风扇控制）的边沿判定。
///
/// <para>
/// 进程名单检测（<see cref="EcContention"/>）是主判据；这个值是**辅助证据**：
/// 原厂进程名不在已知名单里、却把 `FanControlStatus` 置成 1 时，仍能发现风扇控制权被抢回。
/// </para>
/// <para>
/// 首次读到的值只作为基线，不判定为接管：机器上可能留着上次原厂退出后的余值 1，
/// 若启动即按它封锁，会把正常的 EC 控制永久挡住。只有运行期间从非 1 变成 1 才记为
/// <see cref="Claimed"/>；回到非 1 解除。<c>null</c>（键/值不存在或读失败）不改变状态。
/// 已知原厂进程在跑时传 <c>allowClaim: false</c>：那时进程名单已经拦截，不该让余值在
/// 原厂退出后继续把通道封住。
/// </para>
/// </summary>
public sealed class OemFanOwnershipTracker
{
    private uint? _last;
    private bool _claimed;

    /// <summary>运行期间是否观察到原厂从非 1 切到 1 并尚未解除。</summary>
    public bool Claimed => _claimed;

    /// <summary>
    /// 观察一次当前值，返回更新后的 <see cref="Claimed"/>。
    /// </summary>
    /// <param name="status">FanControlStatus 当前值；null = 读不到。</param>
    /// <param name="allowClaim">进程名单当前是否未拦截（true 才允许把上升沿记为接管）。</param>
    public bool Observe(uint? status, bool allowClaim = true)
    {
        if (status is not { } value) return _claimed;

        if (_last is null)
        {
            // 首个样本只建立基线：启动前遗留的 1 不代表本次原厂接管。
            _last = value;
            return _claimed;
        }

        if (value == 1 && _last != 1)
            _claimed = allowClaim;
        else if (value != 1)
            _claimed = false;

        _last = value;
        return _claimed;
    }
}
