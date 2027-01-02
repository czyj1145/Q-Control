using QControl.Core.Localization;
using QControl.Core.Safety;

namespace QControl.App;

/// <summary>
/// AppState 分片：**启动保护**（2027-01-02，R16 Pro 反馈"集显切换后的开机自启卡死 →
/// 断电重启 → 循环重启"之后加的）。
///
/// <para>
/// 开机那一下是我们碰 EC 最密集的时刻：SAPD 验证、AMD 固件基线、CPU 配置与档位重放、
/// 风扇接管，全都排在采样第一拍前后。如果固件还在忙别的（显卡模式刚切完在重新初始化
/// 显示链路），这些事务就有争用风险 —— 而且一旦真的卡死，自启动会把它变成循环。
/// 运行中的闸门拦不住"开机那一下"，所以把防线上移到启动判定：
/// </para>
///
/// <para>
/// ① **静默窗口**：上次写过 GFXT（gfx-switch 账本有待验证的一笔）⇒ 本次是切换后的
///    第一次开机，启动期序列整体推后 90 秒；② **异常连击**：上次会话没正常退出且心跳
///    新鲜 ⇒ 推后 45 秒；③ **安全模式**：连续 3 次异常结束 ⇒ 本次开机不碰任何硬件，
///    等用户打开界面再恢复 —— 保证机器至少能开机，用户能拿日志、关自启、卸载。
/// </para>
///
/// 推后的序列在 <see cref="RunDeferredStartup"/> 里按原顺序补跑，与直接启动等价。
/// </summary>
public sealed partial class AppState
{
    internal BootGuard? _bootGuard;
    private int _guardTick;

    /// <summary>只有服务实例记账：截图 / 自检实例的退出不能把常驻实例的异常连击抹掉。</summary>
    public bool BootGuardActive { get; private set; }

    private bool _bootDeferred;
    private int _deferredSeconds;
    private string _deferReason = "";
    private int _deferredExecuted;

    /// <summary>账本与 _gfxSwitch 同目录（state\boot-guard.json），随配置目录走。</summary>
    internal void InitBootGuard(string? cfgDir)
        => _bootGuard = cfgDir is { Length: > 0 }
            ? new BootGuard(Path.Combine(cfgDir, "state", "boot-guard.json"))
            : null;

    /// <summary>
    /// 服务路径的开机判定（必须在 <see cref="CheckGfxSwitchResult"/> / 采样之前调）。
    /// 读完 gfx-switch 账本（纯文件，不碰 EC）就定下本次开机的形态。
    /// </summary>
    public void BeginBootGuard()
    {
        if (_bootGuard is null) return;
        BootGuardActive = true;

        var freshBoot = TimeSpan.FromMilliseconds(Environment.TickCount64) <= BootGuard.FreshBootWindow;
        var session = _bootGuard.StartSession(freshBoot);
        var gfxPending = _gfxSwitch?.Pending is not null;

        if (session.SafeMode)
        {
            _bootDeferred = true;
            _deferredSeconds = -1;
            _deferReason = $"连续 {session.AbnormalStreak} 次开机异常断电（疑似循环重启）";
            Console.WriteLine(Loc.T($"[boot] 启动保护（{_deferReason}）：本次开机不碰任何硬件，") +
                              Loc.T("打开界面后自动恢复"));
            _guardLog.Add(new GuardAlert(
                GuardCodes.BootSafeMode,
                GuardSeverity.Warn,
                "启动保护已生效",
                "检测到连续多次开机在几分钟内异常断电。为避免跟着循环重启，本次开机没有访问任何硬件"
                + "（风扇交回固件策略、读数暂缺）。打开本界面即恢复；如果恢复后机器再次异常重启，"
                + "建议先退出本软件并检查最近改过的设置。",
                0), DateTimeOffset.Now);
        }
        else if (gfxPending)
        {
            _bootDeferred = true;
            _deferredSeconds = 90;
            _deferReason = "上次切换了显卡模式，这次开机是切换后的第一次开机";
            Console.WriteLine(Loc.T($"[boot] 启动静默（{_deferReason}）：") +
                              Loc.T("90 秒内不做任何 EC 事务，之后按原顺序补跑启动期序列"));
        }
        else if (session.AbnormalStreak >= 1)
        {
            _bootDeferred = true;
            _deferredSeconds = 45;
            _deferReason = $"上次运行异常结束（连续第 {session.AbnormalStreak} 次）";
            Console.WriteLine(Loc.T($"[boot] 启动静默（{_deferReason}）：") +
                              Loc.T("45 秒内不做任何 EC 事务，之后按原顺序补跑启动期序列"));
        }
    }

    /// <summary>启动期序列是否要推后（以及静默秒数；-1 = 安全模式，等到界面打开）。</summary>
    public bool ShouldDeferStartup(out int seconds, out string reason)
    {
        seconds = _deferredSeconds;
        reason = _deferReason;
        return _bootDeferred;
    }

    /// <summary>
    /// 按需起后台线程：静默窗口到期后补跑启动期序列。安全模式（秒数 &lt;= 0）不起线程，
    /// 等用户打开界面（<see cref="OnUiSessionOpened"/>）再跑。
    /// </summary>
    public void DeferStartupInBackground(int seconds)
    {
        if (!_bootDeferred || seconds <= 0) return;
        if (Interlocked.Exchange(ref _deferredExecuted, 1) == 1) return;
        new Thread(() =>
        {
            try
            {
                for (var i = 0; i < seconds; i++)
                {
                    if (_disposed) return;
                    Thread.Sleep(1000);
                }
                RunDeferredStartup("启动静默窗口结束");
            }
            catch { /* 补跑路径不抛 */ }
        })
        { IsBackground = true, Name = "boot-quiet" }.Start();
    }

    /// <summary>界面进程首帧就绪（$ready）时调。安全模式在这里解除。</summary>
    public void OnUiSessionOpened()
    {
        if (!_bootDeferred || _deferredSeconds > 0) return;   // 静默窗口自己会跑；只有安全模式等这里
        RunDeferredStartup("用户打开了界面");
    }

    /// <summary>
    /// 推后的启动期序列：与直接启动**同一条顺序**（SAPD 验证 → CPU 调校准备（含 AMD
    /// 固件基线）→ 开机重放 → 采样与风扇接管），只是整体延后。幂等。
    /// </summary>
    private void RunDeferredStartup(string why)
    {
        if (Interlocked.Exchange(ref _deferredExecuted, 1) == 1) return;
        Console.WriteLine(Loc.T($"[boot] 启动保护解除（{why}）：按原顺序补跑启动期序列"));
        try { CheckGfxSwitchResult(); }
        catch (Exception e) { Console.Error.WriteLine(Loc.T("[gfx] 启动保护解除后验证切换失败：") + e.Message); }
        try
        {
            if (!PrepareCpuTuning())
                Console.Error.WriteLine(Loc.T("[cpu] 准备阶段未完成：本次不套用 CPU 调校配置（硬件维持当前值）"));
        }
        catch (Exception e) { Console.Error.WriteLine(Loc.T("[cpu] 启动保护解除后准备失败：") + e.Message); }
        try { ApplyCpuConfigOnBoot(); }
        catch (Exception e) { Console.Error.WriteLine(Loc.T("[cpu] 启动保护解除后重放失败：") + e.Message); }
        try { Start(); }
        catch (Exception e) { Console.Error.WriteLine(Loc.T("[boot] 启动保护解除后拉起采样失败：") + e.Message); }
        // GPU 超频补写与看护（默认关，用户显式开了才写）：与 Program 直启路径同一批动作
        try { ScheduleBootGpuOcReplay(); }
        catch (Exception e) { Console.Error.WriteLine(Loc.T("[gpu] 启动保护解除后排补写失败：") + e.Message); }
        try { StartGpuOcKeeper(); }
        catch (Exception e) { Console.Error.WriteLine(Loc.T("[gpu] 启动保护解除后看护失败：") + e.Message); }
    }

    /// <summary>正常退出（quit / Windows 关机钩子）：异常连击清零。仅服务实例有效。</summary>
    internal void MarkBootGuardCleanExit()
    {
        if (!BootGuardActive) return;
        try { _bootGuard?.MarkCleanExit(); } catch { /* 退出路径不抛 */ }
    }
}
