namespace QControl.Core.Power;

/// <summary>
/// CPU 调校的宿主能力：真机由 AppState 接 MSR / EC / 配置，测试用假硬件实现。
/// 编排器只管顺序与串行化，不直接碰任何硬件。
/// </summary>
public interface ICpuTuningHost
{
    bool IsAmd { get; }
    bool Enabled { get; }
    bool WriteAllowed { get; }
    string ActiveKey { get; }
    CpuProfile? IntelProfile(string key);
    AmdCpuProfile? AmdProfile(string key);
    bool AlreadyApplied(string key);
    void MarkApplied(string key);
    void MarkFailed(string error);
    void CaptureFirmwareBaseline();
    void SettleUnconfirmedWrite();
    void MigrateConfiguration();
    void ResetAfterWake();
    void OnDisabledTick();
    bool Write(CpuTuningPlan plan);
}

/// <summary>一次套用的结果（日志 / 自检用）。</summary>
public enum CpuTuningResult
{
    Applied,
    NoChange,
    NoProfile,
    Disabled,
    Conflict,
    NotPrepared,
    Failed,
}

/// <summary>
/// 首次自动调校写入之前的准备，以及开机 / 唤醒 / 切换 / 采样兜底的**唯一串行入口**。
///
/// <para>
/// 顺序是硬要求：① 固件基线（MSR 里的值还是固件写的）→ ② 上次未确认写入的崩溃恢复判定
/// → ③ 老配置迁移与补齐 → ④ 才允许第一次套用当前所选配置。前两步晚一步，读到的就是
/// 我们自己写进去的数 / 会把可疑那笔再写一遍。
/// </para>
/// <para>
/// 开机重放不再读 `cpu-power.json` 里那套旧值直接下发：旧日志只在没有存档配置时兜底，
/// 有配置时一律按所选配置生成计划。「不偏移」的域不写，同步回旧日志时记 0，
/// 于是任何老路径再重放也同样跳过这一路。
/// </para>
public sealed class CpuTuningSequence
{
    private readonly object _gate = new();
    private readonly ICpuTuningHost _host;
    private readonly Func<long> _now;
    private readonly long _retryMs;
    private bool _prepared;
    private long _retryAt;

    public CpuTuningSequence(ICpuTuningHost host, Func<long>? now = null, long retryMs = 30_000)
    {
        _host = host;
        _now = now ?? (() => Environment.TickCount64);
        _retryMs = retryMs;
    }

    /// <summary>准备是否已经完成（成功走过三步）。</summary>
    public bool Prepared { get { lock (_gate) return _prepared; } }

    /// <summary>显式准备（服务启动路径在起采样线程前调用）。失败时不许进入套用。</summary>
    public bool Prepare()
    {
        lock (_gate) return PrepareLocked();
    }

    private bool PrepareLocked()
    {
        if (_prepared) return true;
        try
        {
            _host.CaptureFirmwareBaseline();
            _host.SettleUnconfirmedWrite();
            _host.MigrateConfiguration();
            _prepared = true;
            return true;
        }
        catch (Exception e)
        {
            _host.MarkFailed("CPU 调校准备失败：" + e.Message);
            return false;
        }
    }

    /// <summary>按触发源套用当前所选配置。所有入口共用这一把锁。</summary>
    public CpuTuningResult Apply(CpuTuningTrigger trigger)
    {
        lock (_gate)
        {
            // 准备只能由服务启动路径显式调用：截图 / 自检实例也跑采样拍，
            // 在这里自动补做会冲掉常驻实例的崩溃判定基线与固件基线。
            if (!_prepared) return CpuTuningResult.NotPrepared;

            if (trigger == CpuTuningTrigger.Wake)
            {
                // MSR / MCHBAR 缓存跨睡眠失效；清掉「已套用」标记，强制重写当前那套。
                _host.ResetAfterWake();
                _host.MarkApplied(string.Empty);
                _retryAt = 0;
            }

            if (!_host.Enabled)
            {
                // AMD 关总开关期间仍要把残留 EC 覆盖交回固件，这是安全动作，不是配置重放。
                if (trigger == CpuTuningTrigger.Tick) _host.OnDisabledTick();
                return CpuTuningResult.Disabled;
            }

            if (!_host.WriteAllowed) return CpuTuningResult.Conflict;

            var key = _host.ActiveKey;
            if (trigger == CpuTuningTrigger.Tick)
            {
                if (_host.AlreadyApplied(key)) return CpuTuningResult.NoChange;
                if (_now() < _retryAt) return CpuTuningResult.NoChange;
            }

            var plan = CpuTuningPlan.Build(
                _host.IntelProfile(key), _host.AmdProfile(key), _host.IsAmd, enabled: true);

            if (!plan.HasWrites && plan.ZeroPlanes.Count == 0)
            {
                _host.MarkApplied(key);
                return CpuTuningResult.NoProfile;
            }

            if (!_host.Write(plan))
            {
                _retryAt = _now() + _retryMs;
                return CpuTuningResult.Failed;
            }

            _host.MarkApplied(key);
            _retryAt = 0;
            return CpuTuningResult.Applied;
        }
    }
}
