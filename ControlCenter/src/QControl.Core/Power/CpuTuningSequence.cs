using QControl.Core.Localization;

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
    /// <summary>硬件此刻是否仍符合这套配置（外部程序改写 / 睡眠后固件重写 ⇒ false）。</summary>
    bool StillApplied(string key);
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
    /// <summary>上一拍因 TS / XTU / 供电暂停等外部占用而被挡住 —— 恢复后必须重新核对硬件。</summary>
    private bool _wasBlocked;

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

    /// <summary>
    /// 在套用配置的同一把串行锁内执行关总开关的固件交回，避免与采样拍 / 切套同时写 MSR。
    /// </summary>
    public void RunSerialized(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        lock (_gate) action();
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
                _wasBlocked = false;
                return CpuTuningResult.Disabled;
            }

            // TS / XTU 在场（或 AMD 供电暂停）时一个字节都不写；它们退出 / 恢复后
            // 立刻清掉「已套用」与退避，让下一拍重新核对硬件 —— 否则 AlreadyApplied
            // 会一直短路，对方留在 MSR 里的值再也回不到我们选中的那套配置。
            if (!_host.WriteAllowed)
            {
                if (!_wasBlocked)
                    Console.WriteLine(Loc.T(_host.IsAmd
                        ? "[cpu] 外部占用或供电暂停：AMD CPU 配置暂停写入；解除后自动恢复"
                        : "[cpu] 外部接管中（ThrottleStop / XTU / 供电暂停），CPU 配置暂停写入；解除后自动恢复"));
                _wasBlocked = true;
                _retryAt = 0;
                return CpuTuningResult.Conflict;
            }
            if (_wasBlocked)
            {
                _wasBlocked = false;
                _retryAt = 0;
                _host.MarkApplied(string.Empty);
                Console.WriteLine(Loc.T("[cpu] 外部接管已解除，重新核对并套用当前 CPU 配置"));
            }

            var key = _host.ActiveKey;
            if (trigger == CpuTuningTrigger.Tick)
            {
                // 不只是 TS/XTU：任何外部程序（BIOS/DPTF、其它调校工具）改过 MSR，
                // 或睡眠后固件重写过，只要硬件不再符合这一套就在退避允许时重放。
                if (_host.AlreadyApplied(key) && _host.StillApplied(key)) return CpuTuningResult.NoChange;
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
