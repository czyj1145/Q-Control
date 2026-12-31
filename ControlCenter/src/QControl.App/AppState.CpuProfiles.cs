using System.Text.Json.Nodes;
using QControl.Core.Power;
using QControl.Core.Safety;
using QControl.Hal.Sensors;

namespace QControl.App;

/// <summary>
/// AppState 分片：**三套 CPU 调校配置，用户自己选**（2026-11-29 用户定）。
///
/// 为什么不再跟随系统模式：
///   原来 CPU 调校绑在办公 / 游戏 / 狂暴上（`presets.perf.modes[档].cpu`）—— 切档就换一套，
///   用户没法"办公模式下用游戏那套欠压"。现在拆开：系统模式只管风扇 / 灯效 / 电源计划；
///   CPU 调校独立成 c1 / c2 / c3 三套，在二级界面里自己选当前用哪套。
///
/// 存储：`presets.cpu = { enabled: false, active: "c1", profiles: { c1: {...}, c2: {...}, c3: {...} } }`
///   （字段名与 `/api/power/cpu-limit` 一字不差，见 <see cref="CpuProfile"/>）
///   **enabled 缺键即关**（默认态，2026-11-29 用户定）；active 缺键即 c1 = 配置 1（高功耗）。
///
/// ⚠️ 三套与档位**没有任何映射**：切系统模式不写 MSR、不动配置；只有用户点选才套用。
/// ⚠️ 实际生效 = min(所选配置, 当前系统模式下固件给的上限)。后者读 MCHBAR 那份
///    （办公约 30 / 游戏 55 / 狂暴 110），界面用「· 实际 XX W」说清。
/// </summary>
public sealed partial class AppState
{
    /// <summary>三套配置的键（顺序即界面顺序）。</summary>
    public static readonly string[] CpuConfigKeys = ["c1", "c2", "c3"];

    /// <summary>键 → 界面叫法（日志 / 提示用）。</summary>
    public static string CpuConfigLabel(string key) => key switch
    {
        "c1" => "配置 1",
        "c2" => "配置 2",
        "c3" => "配置 3",
        _ => key,
    };

    /// <summary>已经套用的是哪一套（null = 还没套过 ⇒ 首次读到就套一次，等于开机重放）。</summary>
    private string? _cpuApplied;

    /// <summary>套用 / 存盘的串行锁：采样线程与 HTTP 都会进。</summary>
    private readonly object _cpuGate = new();

    /// <summary>开机 / 唤醒 / 切套 / 采样共用的串行入口（准备阶段也在同一把锁里）。</summary>
    private readonly CpuTuningSequence _cpuTuning;

    /// <summary>上一次报给界面的"为什么不可用"（只在变化时写一行日志，避免每秒刷屏）。</summary>
    private string? _msrReasonLogged;

    /// <summary>
    /// MCHBAR 那份 PL2 的最近一次读数（W；0 = 还没读到）。
    /// 给 <see cref="InitialCpuConfig"/> 兜底：档案没有 `power.firmware_pl` 的机型，
    /// "恢复默认"也要能回到固件那份墙，而不是只归零欠压。由 <see cref="CpuLimitState"/> 每拍刷新。
    /// </summary>
    private int _mmioPl2;

    /// <summary>上一次失败的原因 —— 同一条原因只打一行日志。</summary>
    private string? _cpuLastError;

    /// <summary>
    /// ThrottleStop 是否在跑 —— **只用于界面提示**（它守着同一批 MSR，我们写进去会被它改回）。
    /// 不参与写入决策：真写了仍按"写后读回"照实报错，不靠猜是谁改的（2026-11-29 定的口径）。
    ///
    /// ⚠️ 必须走 <see cref="ThrottleStopGuard.IsRunning"/>，别再自己 `GetProcessesByName("ThrottleStop")`
    ///    （2026-11-29 用户报「怎么还是识别不到我开了 TS」）：那条是**精确名**匹配，而汉化版
    ///    进程名是 `ThrottleStop v9.6.0 Chs` ⇒ 明明开着也永远报"没在跑"。
    ///    守卫那边按**前缀**匹配（Toolhelp 快照 + 1 秒缓存），功耗墙写入侧用的也是它 —— 两处必须同一份判断。
    /// </summary>
    public bool TsRunning => QControl.Hal.Msr.ThrottleStopGuard.IsRunning();

    /// <summary>
    /// Intel XTU 程序是否在跑 —— 同样**只用于界面提示**（服务进程不算，见 XtuGuard）。
    ///
    /// 它与我们写同一批 MSR（0x150 / 0x610），在应用配置 / 系统恢复时重写自己那份；
    /// 写入侧已在 `SetCpuLimit` 里拒绝（不靠界面置灰兜底）。
    /// ⚠️ 只认 XTU 程序进程：`XTU3SERVICE` / `XtuService` 是装好就常驻的 Automatic 服务，
    ///    开不开界面都在跑，算进来标签就永远摘不掉（2026-12-16 用户反馈）。
    /// </summary>
    public bool XtuRunning => QControl.Hal.Msr.XtuGuard.IsRunning();

    /// <summary>
    /// CPU 配置总开关（**默认关**，2026-11-29 用户定：「CPU 配置应该默认关闭，默认配置一」）。
    ///
    /// AMD 仅在确认交流电输入时启用；电池/供电未知期间暂停，保存的开关与三套参数不变。
    /// 关着时**一个字节都不往 MSR 写**：采样线程直接返回、开机 / 唤醒重放也不跑
    /// （见 Program.cs 与 <see cref="WatchWakeGap"/>），界面那三套只读。
    /// 打开后才按选中的那套写 —— 没选过就是 <see cref="ActiveCpuConfig"/> 的默认值「配置 1」（高功耗）。
    ///
    /// ⚠️ 缺键 = 关。别把默认态改回开：默认开会被读成"装完就在改硬件"，那是本项目最忌讳的。
    /// </summary>
    public bool CpuConfigEnabled
        => CpuConfigPowerPolicy.IsEnabledForPlatform(IsAmdPlatform, CpuConfigRequested,
            IsAmdPlatform ? SystemSensors.AcPlugged() : null);

    /// <summary>
    /// 用户保存的总开关偏好（`presets.cpu.enabled`，缺键 = 关）。
    /// AMD 电池供电暂停期间仍为 true：界面要显示暂停原因、开机日志与蓝屏降级也要按偏好处理。
    /// </summary>
    public bool CpuConfigRequested
        => _model.Get("cpu", "enabled") is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>
    /// `presets.perf.follow_cpu_config`：切系统模式时同步切到对应的 CPU 配置（**默认关**）。
    /// 2026-11-29 起三套配置与档位脱钩；这个键是把联动做成用户可选 —— 映射固定为
    /// 配置 1/2/3 = 狂暴/游戏/办公（<see cref="CpuConfigMigration.ConfigKeyForMode"/>）。
    /// 关着时档位与配置互不相干（原行为）。
    /// </summary>
    public bool FollowCpuConfig
        => Truthy(_model.Get(JsonValue.Create(false), "perf", "follow_cpu_config"));

    /// <summary>上次喂进 <see cref="ObserveCpuMode"/> 的档位（只在采样线程访问，不需要锁）。</summary>
    private string? _cpuFollowMode;

    /// <summary>
    /// 采样拍喂进来的 EC 档位（与 <see cref="ObserveBacklightMode"/> 同一个观测点：
    /// 外部改档 / Fn 键 / 原厂软件一样生效）。「跟随系统模式」开着且总开关也开着时，
    /// 档位变化就切到对应的 CPU 配置 —— 走 <see cref="SetActiveCpuConfig"/>：
    /// 写盘 + 套用，TS / XTU 在场或供电暂停时它自己记住选择、解除后自动重放。
    ///
    /// 首拍只记基线不切：开机按 `perf.last_mode` 重放 0x0300 后采样才第一次读到档位，
    /// 那时 <see cref="ApplyCpuConfigOnBoot"/> 已按保存的选择套用过，再切一遍是无意义的二次写入。
    /// 总开关关着同样只记基线 —— 脱钩状态下一个字节都不写。
    /// </summary>
    public void ObserveCpuMode(string? modeKey)
    {
        if (modeKey is null || modeKey == _cpuFollowMode) return;
        var first = _cpuFollowMode is null;
        _cpuFollowMode = modeKey;
        if (first) return;
        // AMD：切到新档且当前没有 EC 覆盖时，读一次 SMU 把该档真实固件限值记下来，
        // 并更新还没改过的对应 CPU 配置（放后台线程，SMU 互斥最多等 2 秒，别卡采样）。
        if (IsAmdPlatform) _ = Task.Run(() => TryObserveAmdModeFirmware(modeKey));
        if (!FollowCpuConfig || !CpuConfigEnabled) return;
        if (CpuConfigMigration.ConfigKeyForMode(modeKey) is not { } target || target == ActiveCpuConfig) return;
        Console.WriteLine(Loc.T($"[cpu] 跟随系统模式：{ModeLabelOf(modeKey)} → {CpuConfigLabel(target)}"));
        SetActiveCpuConfig(target);
    }

    /// <summary>切总开关：开 = 立刻套用当前那套；关 = 交回固件墙，偏移电压不写（「不偏移」= 不干预）。返回最新状态。</summary>
    public JsonObject SetCpuConfigEnabled(bool enabled)
    {
        if (enabled && IsAmdPlatform && AmdCpuPowerState().BlockReason is { } powerBlocked)
        {
            var denied = CpuLimitState();
            denied["ok"] = false;
            denied["error"] = powerBlocked;
            return denied;
        }
        if (!_model.Set(["cpu", "enabled"], JsonValue.Create(enabled)).Ok)
            return new JsonObject { ["ok"] = false, ["error"] = "CPU 配置开关保存失败，未改变硬件。" };

        if (IsAmdPlatform)
        {
            var applied = SetAmdCpuConfigEnabled(enabled);
            var state = CpuLimitState();
            // 开关打开却被原厂 / 外部调校工具 / 供电挡住时，明确回报"已记住、解除后自动套用"，
            // 避免界面显示开关已开、硬件却一直没生效且没有任何原因。
            if (enabled && applied == CpuTuningResult.Conflict
                && AmdWriteBlockedReason() is { } blocked)
            {
                state["pending"] = true;
                state["pending_reason"] = blocked;
            }
            return state;
        }

        if (enabled)
        {
            lock (_cpuGate)
            {
                _cpuRestorePending = false;
                _cpuRestoreClearVoltages = false;
                _cpuRestoreRetryAt = 0;
                _cpuRestoreLastError = null;
            }
            _cpuTuning.Apply(CpuTuningTrigger.Enable);
        }
        else
        {
            _cpuTuning.RunSerialized(() => RestoreFirmwareOnDisable(retry: false));
        }
        return CpuLimitState();
    }

    /// <summary>关总开关 / 恢复出厂时因 TS / XTU 接管没交回成功 ⇒ 等它们退出后自动补交（安全动作，不重放配置）。</summary>
    private bool _cpuRestorePending;

    /// <summary>待补交的那次是否是「恢复出厂」（要连同六路偏移一起清零）。</summary>
    private bool _cpuRestoreClearVoltages;

    private long _cpuRestoreRetryAt;
    private string? _cpuRestoreLastError;

    /// <summary>关总开关后补交的检查间隔：外部接管期间只查进程，不打硬件。</summary>
    private const long CpuRestoreRetryMs = 5_000;

    /// <summary>
    /// 把硬件交回固件侧（Intel 关闭配置 / 恢复出厂 / 被 TS·XTU 挡住后的补交）。
    ///
    /// <para>
    /// 交回目标 = 完整固件墙 + 当刻 MCHBAR 动态墙 + 当前 MSR 取上包（<see cref="FirmwareRestorePair"/>）；
    /// 动态墙读不到时退回只交回 MCHBAR 固件 PL2、不猜 PL1。普通关总开关不写电压
    /// （0 = 不偏移 = 不干预），只有恢复出厂（<paramref name="clearVoltages"/>）才真的把六路清成 0 mV。
    /// </para>
    /// <para>
    /// ⚠️ TS / XTU 在场时 SetCpuLimit 会拒绝写入：不能只报一句失败就完 —— 用户已经关了总开关 /
    ///    点了恢复出厂，对方退出后硬件还留着它的值。记下待办，采样拍在对方退出后自动补交；
    ///    期间不会重放 CPU 配置。其他失败（无 MSR 通道 / 配对非法 / 被固件锁）如实报错即止。
    /// </para>
    /// </summary>
    private void RestoreFirmwareOnDisable(bool retry, bool clearVoltages = false)
    {
        if (retry)
        {
            // 补交排到采样拍与总开关切换之间，实际写 MSR 前必须复核：
            // 用户已重新开启总开关时不能再写固件墙，否则会覆盖刚套用的配置。
            lock (_cpuGate)
            {
                if (!_cpuRestorePending || CpuConfigRequested)
                {
                    _cpuRestorePending = false;
                    _cpuRestoreClearVoltages = false;
                    _cpuRestoreRetryAt = 0;
                    return;
                }
            }
        }
        // 交回固件：机器级墙来自档案或开机观测；没有就用当刻 MCHBAR 动态一对，再没有只交回 PL2。
        // ⚠️ 这里的 0 是「不偏移」= **不写电压**（2026-12-13 用户定）：以前发 0 会把
        //    BIOS / XTU / TS 设的偏移抹掉，而 BIOS 里的设置本身还在 —— 于是每次开机
        //    都清一遍。现在一个字节都不发，用户要清偏移只能去 BIOS 里清（恢复出厂除外）。
        // 不会把机器写崩 ⇒ 不落"待确认"日志（否则关个总开关也留一个 pending，
        // 60 秒内重启又被当成崩溃）。
        var fw = FirmwarePl();
        var restore = FirmwareRestorePair();
        var pl2 = fw?.Pl2 ?? FirmwarePl2();
        // 只有 PL2 证据时，当前 MSR 的 PL1 若高于它就得一并压到 PL2，
        // 否则 SetCpuLimit 的 PL2≥PL1 配对校验会把整笔交回（含恢复出厂的清零）拒掉。
        var pl1Ceil = restore is null && pl2 is { } p2
            ? CpuFirmwarePl.Pl1CeilingForPl2Only(
                QControl.Hal.Msr.PkgPowerLimitMsr.Read()?.Pl1Watts, p2)
            : null;
        var r = restore is { } w
            ? PowerPlans.SetCpuLimit(w.Pl1, w.Pl2, 0, 0, 0, 0, 0, 0,
                recordWrites: false, clearVoltages: clearVoltages)
            : PowerPlans.SetCpuLimit(pl1Ceil, pl2, 0, 0, 0, 0, 0, 0,
                recordWrites: false, clearVoltages: clearVoltages);
        var ok = r["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        // 清零请求里电压被固件拒收时 SetCpuLimit 仍会交回功耗墙（ok 按墙是否写成回报），
        // 欠压未清零的原因单独带出，日志不能写成「已清零」。
        var voltFailed = Truthy(r["volt_failed"]);
        var voltErr = r["volt_error"] is JsonValue vev && vev.TryGetValue<string>(out var ves) ? ves : null;
        // 那几路是「不偏移」⇒ 本来就没有写入（不是失败）。
        var voltKept = !(r["volt_written"] is JsonValue vw && vw.TryGetValue<bool>(out var wrote) && wrote);

        if (ok)
        {
            // 记实际写进去的一对（回包是钳制 / 补齐后的真值），别拿旧固件墙或动态读数去猜日志。
            var done = WrittenWallPair(r) ?? restore;
            lock (_cpuGate)
            {
                _cpuApplied = null;      // 下次再开时强制重放
                _cpuLastError = null;
                _cpuRestorePending = false;
                _cpuRestoreClearVoltages = false;
                _cpuRestoreRetryAt = 0;
                _cpuRestoreLastError = null;
            }
            if (retry && clearVoltages)
                QControl.Hal.Msr.CpuPowerBoot.CommitNow("[cpu] 恢复出厂：提交电压清零与固件墙");
            if (retry)
                Console.WriteLine(Loc.T("[cpu] 外部接管已解除，已补交固件功耗墙：")
                                  + (done is { } d ? $"{d.Pl1} / {d.Pl2} W" : Loc.T("功耗墙维持当前值"))
                                  + (clearVoltages
                                      ? voltFailed
                                          ? Loc.T("；六路偏移电压未能清零：")
                                            + (voltErr ?? Loc.T("固件拒绝写入"))
                                          : Loc.T("；六路偏移电压已清零")
                                      : Loc.T("；偏移电压不写入") + (voltKept ? Loc.T("；硬件维持当前偏移") : "")));
            else if (restore is { } target)
            {
                var shown = done ?? target;
                Console.WriteLine((fw is not null
                        ? Loc.T($"[cpu] 总开关已关闭：交回固件功耗墙 {shown.Pl1} / {shown.Pl2} W；偏移电压不写入（「不偏移」表示不干预）")
                        : Loc.T($"[cpu] 总开关已关闭：无完整固件墙记录，交回当前档位 MCHBAR 动态功耗墙 {shown.Pl1} / {shown.Pl2} W；偏移电压不写入"))
                    + (voltKept ? Loc.T("；硬件维持当前偏移") : ""));
            }
            else if (pl2 is { } onlyPl2)
                Console.WriteLine(Loc.T($"[cpu] 总开关已关闭：无完整固件墙记录，交回 MCHBAR 固件 PL2 {onlyPl2} W，PL1 维持当前值；偏移电压不写入")
                                  + (voltKept ? Loc.T("；硬件维持当前偏移") : ""));
            else
                Console.WriteLine(Loc.T("[cpu] 总开关已关闭：偏移电压不写入（无固件功耗墙记录，功耗墙维持当前值）")
                                  + (voltKept ? Loc.T("；硬件维持当前偏移") : ""));
            return;
        }

        var err = r["error"] is JsonValue ev && ev.TryGetValue<string>(out var s) ? s : r.ToJsonString();
        // 只有「TS / XTU 接管」值得等对方退出后自动重试；其余失败如实报错即止。
        var conflict = Truthy(r["ts_running"]) || Truthy(r["xtu_running"]);
        string? toLog = null;
        lock (_cpuGate)
        {
            _cpuApplied = null;
            _cpuLastError = null;
            _cpuRestorePending = conflict;
            _cpuRestoreClearVoltages = conflict && clearVoltages;
            _cpuRestoreRetryAt = conflict ? Environment.TickCount64 + CpuRestoreRetryMs : 0;
            if (_cpuRestoreLastError != err)
            {
                _cpuRestoreLastError = err;
                toLog = err;
            }
        }
        if (toLog is null) return;
        Console.Error.WriteLine(Loc.T("[cpu] 总开关已关闭，交回固件失败：") + toLog
            + (conflict
                ? Loc.T("（外部接管解除后自动重试，期间不重放配置）")
                : Loc.T("（硬件维持当前值；总开关关闭期间不会重放）")));
    }

    /// <summary>从 SetCpuLimit 回包取实际写进 0x610 的一对；只改电压没动墙（walls_untouched）时返回 null。</summary>
    private static (int Pl1, int Pl2)? WrittenWallPair(JsonObject r)
    {
        if (Truthy(r["walls_untouched"])) return null;
        if (r["pl1_w"] is JsonValue a && a.TryGetValue<int>(out var p1)
            && r["pl2_w"] is JsonValue b && b.TryGetValue<int>(out var p2))
            return (p1, p2);
        return null;
    }

    /// <summary>总开关关着时采样拍调用：补交被 TS / XTU 挡住的固件墙（外部接管期间只查进程不碰硬件）。</summary>
    private void RetryIntelRestoreIfPending()
    {
        bool clear;
        lock (_cpuGate)
        {
            if (!_cpuRestorePending) return;
            if (Environment.TickCount64 < _cpuRestoreRetryAt) return;
            clear = _cpuRestoreClearVoltages;
            _cpuRestoreRetryAt = Environment.TickCount64 + CpuRestoreRetryMs;
        }
        if (QControl.Hal.Msr.ThrottleStopGuard.IsRunning() || QControl.Hal.Msr.XtuGuard.IsRunning())
            return;
        RestoreFirmwareOnDisable(retry: true, clearVoltages: clear);
    }

    /// <summary>
    /// 恢复出厂时把 CPU 调校交回固件（Intel）：六路偏移清零 + 交回固件墙。
    /// 被 TS / XTU 挡住时留下待办，对方退出后由采样拍自动补做（连同清零偏移）。
    /// </summary>
    public JsonObject RestoreCpuOnFactoryReset()
    {
        // 恢复出厂写同一批 MSR（墙 + 六路偏移清零），与采样拍套用 / 交回补做共用一把串行锁。
        JsonObject cpu = null!;
        _cpuTuning.RunSerialized(() => cpu = RestoreCpuOnFactoryResetLocked());
        return cpu;
    }

    private JsonObject RestoreCpuOnFactoryResetLocked()
    {
        var fw = FirmwarePl();
        // 功耗墙交回顺序：完整固件墙（档案 / 开机观测，机器级一对）→ 当刻 MCHBAR 动态一对
        // → 只有 MCHBAR 固件 PL2（PL1 维持当前值、不猜）。动态值不作固件墙观测存档，
        // 只在这交回那一刻用，让实际限制立刻回到 DPTF 手里，不必等一次干净开机。
        var restore = FirmwareRestorePair();
        var pl2 = fw?.Pl2 ?? FirmwarePl2();
        var pl1Ceil = restore is null && pl2 is { } p2
            ? CpuFirmwarePl.Pl1CeilingForPl2Only(
                QControl.Hal.Msr.PkgPowerLimitMsr.Read()?.Pl1Watts, p2)
            : null;
        // 恢复出厂是用户显式要回到默认：六路 0 mV 必须真的写进 MSR（clearVoltages），
        // 不能走普通应用的「0 = 不偏移 = 不写」——否则界面说已归零、寄存器里还是旧欠压。
        // 只交回 PL2 且当前 MSR 的 PL1 更高时，用 pl1Ceil 一起压到 PL2，避免配对校验
        // 把整笔交回（连同电压清零）拒掉。
        var cpu = PowerPlans.SetCpuLimit(
            restore is { } full ? full.Pl1 : pl1Ceil,
            restore?.Pl2 ?? pl2, 0, 0, 0, 0, 0, 0, clearVoltages: true);
        var cpuOk = cpu["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        cpu["wall_written"] = cpuOk && (restore is not null || pl2 is not null);
        cpu["wall_partial"] = cpuOk && restore is null && pl2 is not null;
        if (cpuOk)
            QControl.Hal.Msr.CpuPowerBoot.CommitNow("[cpu] 恢复出厂：提交电压清零与固件墙");
        if (restore is null)
            cpu["wall_reason"] = pl2 is not null
                ? "本机还没有完整的固件功耗墙记录，也读不到 MCHBAR 动态墙：只交回 MCHBAR 固件 PL2，PL1 维持当前值"
                : "本机还没有固件墙的记录（档案没记、也没观测到，MCHBAR 动态墙也不可用）："
                  + "功耗墙保持当前值，重启一次会自动采集";

        var conflict = !cpuOk && (Truthy(cpu["ts_running"]) || Truthy(cpu["xtu_running"]));
        lock (_cpuGate)
        {
            _cpuApplied = null;
            _cpuLastError = null;
            _cpuRestorePending = conflict;
            _cpuRestoreClearVoltages = conflict;
            _cpuRestoreRetryAt = conflict ? Environment.TickCount64 + CpuRestoreRetryMs : 0;
            _cpuRestoreLastError = conflict ? Str(cpu["error"]) : null;
        }
        return cpu;
    }

    /// <summary>当前选中的配置键（配置树里没有 / 写坏 ⇒ 退回 c1）。</summary>
    public string ActiveCpuConfig
    {
        get
        {
            var k = Str(_model.Get("cpu", "active"));
            return k is not null && CpuConfigKeys.Contains(k) ? k : "c1";
        }
    }

    /// <summary>
    /// 改一套配置的显示名（1~16 字，前后空格去掉）。**只影响显示**，不参与任何判定。
    /// </summary>
    public bool SetCpuConfigName(string key, string name)
    {
        if (!CpuConfigKeys.Contains(key)) return false;
        var n = name?.Trim() ?? "";
        if (n.Length is 0 or > 16) return false;
        return _model.Set(["cpu", "names", key], JsonValue.Create(n)).Ok;
    }

    /// <summary>该套的配置（null = 还没存过 ⇒ 用初始值，见 <see cref="InitialCpuConfig"/>）。</summary>
    public CpuProfile? CpuConfigFor(string key)
        => CpuProfile.Parse(_model.Get("cpu", "profiles", key));

    /// <summary>
    /// 这套配置的**显示名**：用户改过的优先（`presets.cpu.names[key]`），否则"配置 1/2/3"。
    /// 只影响显示与日志，不参与任何判定。
    /// </summary>
    public string CpuConfigName(string key)
    {
        var n = Str(_model.Get("cpu", "names", key));
        return string.IsNullOrWhiteSpace(n) ? CpuConfigLabel(key) : n.Trim();
    }

    /// <summary>
    /// 该套的**初始值 / 复位值**：**配置 1 = 高功耗档**（2026-11-29 用户定：「默认高功耗的配置 1」），
    /// 依次 c1 / c2 / c3 取机型档案里 beast / game / office 三档的实测 PL1（本机 110 / 55 / 35），
    /// PL2 取机器级固件墙。没有档案实测值就退回固件墙（三套会一样）；都没有 ⇒ null（不猜）。
    ///
    /// ⚠️ 六路欠压给的是 0，含义是「不偏移」= **不写这一路**（BIOS 里设的偏移照旧生效），
    ///    不是清零也不是回写（见 <see cref="CpuVoltageLimit.ResolveWrite"/>）。
    ///
    /// ⚠️ 三套与档位**只是"初始值"同源**，之后互不相干：切模式不会改动它们。
    /// ⚠️ 顺序是**固定的 1→2→3（功耗从高到低）**，不按当前值动态排 —— 用户明确要"默认高功耗在上"，
    ///    不是"谁调高了谁上去"（那样一改数值整个列表就跳，鼠标还在上面）。
    /// </summary>
    public CpuProfile? InitialCpuConfig(string key)
    {
        // AMD 平台走自己的初始值来源（AmdCpuProfile / 固件默认），不套 Intel 的 DPTF / 固件墙。
        if (IsAmdPlatform) return null;
        var mode = CpuConfigModeKey(key);
        var fw = FirmwarePl();

        // PL2 兜底：档案/开机观测 → MCHBAR 那份（BIOS/DPTF 的固件副本，TS 不改它）。
        // 两边都没有才是 null（这时"恢复默认"只归零欠压，不猜墙）。
        var pl2 = fw?.Pl2 ?? MmioPl2Fallback();

        // 按档 PL1 顺序：档案实测 → 本机按档观测（MCHBAR）→ 机器级固件墙。
        // 没有前两项时三套会退回同一个固件墙，游戏档「复位」就会写入高于 DPTF 上限的值。
        var dptfPl1 = mode is not null
            ? Current.DptfPl1For(mode) ?? ObservedDptfPl1(mode)
            : null;
        if (dptfPl1 is { } pl1)
            return new CpuProfile(pl1, pl2, 0, 0, 0, 0, 0, 0);
        return fw is { } w ? new CpuProfile(w.Pl1, pl2, 0, 0, 0, 0, 0, 0) : null;
    }

    /// <summary>配置键 → 对应的系统模式键（配置 1/2/3 = 狂暴 / 游戏 / 办公）。</summary>
    private static string? CpuConfigModeKey(string key)
        => Array.IndexOf(CpuConfigKeys, key) switch { 0 => "beast", 1 => "game", 2 => "office", _ => null };

    /// <summary>这套配置对应的档位是否有明确依据的 DPTF PL1 默认值（档案实测或本机按档观测）。</summary>
    private bool HasMeasuredDptfPl1(string key)
    {
        var mode = CpuConfigModeKey(key);
        return mode is not null
               && (Current.DptfPl1For(mode) is not null || ObservedDptfPl1(mode) is not null);
    }

    /// <summary>
    /// 直接读 MCHBAR 的固件 PL2，不依赖 <see cref="CpuLimitState"/> 先跑过一拍。
    /// 启动阶段补齐三套配置走的是 Prepare → EnsureCpuConfigs，那时缓存还是 0；
    /// 以前只认缓存，开机观测又缺失，补齐出来的三套就只有 PL1，切套全部报「没有可写入的项」。
    /// </summary>
    private int? MmioPl2Fallback()
    {
        // 与 FirmwarePl2() / CpuLimitState() 同一条判据：别的机型 MCHBAR 偏移不同时解出的值
        // 不能当作固件 PL2 固化进三套配置；缓存本身也只由这条判据写入。
        if (PlausibleLiveMmioPl2() is { } mmioP2)
        {
            _mmioPl2 = mmioP2;
            return mmioP2;
        }
        return _mmioPl2 > 0 ? _mmioPl2 : null;
    }

    /// <summary>
    /// 一次性迁移（2026-11-29）：把旧的按档配置 `perf.modes.{office,game,beast}.cpu`
    /// 搬成 c1 / c2 / c3，`active` 取当前系统模式对应的那套；搬完删掉旧键，
    /// 免得以后出现"两套配置各说各话"。
    /// ⚠️ 幂等：`presets.cpu` 已经存在就直接返回，不动任何东西。
    /// </summary>
    public void MigrateLegacyCpuProfiles(string? currentMode)
    {
        CpuMigrationResult result = default;
        var saved = _model.UpdateAtomic(p =>
        {
            result = CpuConfigMigration.MigrateLegacy(p, IsAmdPlatform, currentMode);
            return result.Changed;
        });
        if (!saved.Ok)
        {
            Console.Error.WriteLine(Loc.T("[cpu] 迁移失败：")
                                    + (saved.Error ?? "配置我没能写进去")
                                    + Loc.T("（旧配置保持原样，下次启动再试）"));
            return;
        }
        if (result.Changed)
            Console.WriteLine(Loc.T($"[cpu] 已把按档配置迁到三套 CPU 配置：搬了 {result.Moved} 套，")
                              + Loc.T($"当前选「{CpuConfigLabel(result.Active ?? ActiveCpuConfig)}」"));
    }

    /// <summary>
    /// 一次性重排键位（2026-11-29 用户：「默认高功耗的配置 1」）：
    /// 旧口径是 **c1 = 办公 35 W / c2 = 游戏 55 W / c3 = 狂暴 110 W**（低功耗在上），
    /// 新口径反过来 —— 配置 1 就是高功耗那套。
    ///
    /// 已经存过三套的机器（本机就是）：**整套对调 c1 ↔ c3**，值 / 名字 / 当前选中一起搬，
    /// 这样"配置 1"才是原来那套 110 W 的，用户不用自己重调一遍。
    ///
    /// ⚠️ 幂等靠 `cpu.layout_rev >= 1`：写成一次就再不动，否则每次启动左右横跳。
    /// ⚠️ 必须在 <see cref="EnsureCpuConfigs"/> **之前**跑：搬完空出来的套交给 Ensure 按新口径
    ///    （c1 = 110 W）补上；跑在其后就等于"默认值先填好又被对调一次"，反而把 110 挪到 c3。
    /// </summary>
    public void NormalizeCpuConfigOrder()
    {
        CpuMigrationResult result = default;
        var saved = _model.UpdateAtomic(p =>
        {
            result = CpuConfigMigration.NormalizeOrder(p);
            return result.Changed;
        });
        if (!saved.Ok)
        {
            Console.Error.WriteLine(Loc.T("[cpu] 键位归位失败：")
                                    + (saved.Error ?? "配置我没能写进去")
                                    + Loc.T("（两套原配置保持原样，下次启动再试）"));
            return;
        }
        if (result.Swapped)
            Console.WriteLine(Loc.T("[cpu] 三套配置键位已按「高功耗 = 配置 1」对调：c1 ↔ c3（值 / 名字 / 当前选中一起搬）"));
    }

    /// <summary>
    /// 启动时补齐三套的初始值（**只写配置，不碰硬件**）。
    /// 空着的套按 <see cref="InitialCpuConfig"/> 填上；已经存过的一律不动 —— 用户调过的值不能被覆盖。
    /// `active` 缺键 / 写坏时落成 **c1 = 配置 1**（2026-11-29 用户定：「默认配置一」）。
    /// </summary>
    public void EnsureCpuConfigs()
    {
        var active = ActiveCpuConfig;

        // 「默认配置一」也写成实体，别只靠 getter 兜底：别的读路径 / 采集包看到的就是空。
        if (Str(_model.Get("cpu", "active")) is not { } saved || !CpuConfigKeys.Contains(saved))
        {
            if (_model.Set(["cpu", "active"], JsonValue.Create(active)).Ok)
                Console.WriteLine(Loc.T($"[cpu] 当前配置没存过 ⇒ 记为「{CpuConfigLabel(active)}」"));
        }

        var filled = 0;
        if (IsAmdPlatform)
        {
            EnsureAmdCpuConfigs();
            return;
        }
        foreach (var key in CpuConfigKeys)
        {
            if (CpuConfigFor(key) is not null) continue;
            if (InitialCpuConfig(key) is not { } p) continue;
            if (!_model.Set(["cpu", "profiles", key], p.ToJson()).Ok) continue;
            filled++;
            Console.WriteLine(Loc.T($"[cpu] 补齐「{CpuConfigLabel(key)}」的初始配置：{p.Summary()}"));
        }
        if (filled > 0) Console.WriteLine(Loc.T($"[cpu] 本次补齐 {filled} 套；当前选「{CpuConfigLabel(active)}」"));
    }

    /// <summary>
    /// 采样拍 / 切套的入口。开机与唤醒走 <see cref="ApplyCpuConfigOnBoot"/> /
    /// <see cref="ApplyCpuConfigOnWake"/>；四条路共用 <see cref="_cpuTuning"/> 的串行锁。
    /// </summary>
    public void ApplyActiveCpuConfig(bool force = false)
        => _cpuTuning.Apply(force ? CpuTuningTrigger.Switch : CpuTuningTrigger.Tick);

    /// <summary>
    /// 进程启动路径：起采样线程之前调 <see cref="PrepareCpuTuning"/>，起完再调本方法。
    /// 记下此刻的短暂起点，免得启动耗时被 <see cref="WatchWakeGap"/> 当成一次唤醒。
    /// </summary>
    public void ApplyCpuConfigOnBoot()
    {
        var result = _cpuTuning.Apply(CpuTuningTrigger.Boot);
        if (result == CpuTuningResult.Disabled)
            Console.WriteLine(IsAmdPlatform && CpuConfigRequested
                ? Loc.T("[cpu] 电池供电或供电未确认：AMD CPU 配置暂停写入，接入交流电后按当前选中的配置套用")
                : Loc.T("[cpu] 总开关关着：跳过开机重放（不写 MSR / EC）"));
        _lastLoopEnd = Environment.TickCount64;
    }

    /// <summary>墙钟长空档：按当前所选配置强制重放一次（含「不偏移」语义）。</summary>
    public void ApplyCpuConfigOnWake() => _cpuTuning.Apply(CpuTuningTrigger.Wake);

    /// <summary>
    /// 首次自动调校写入之前必须做完的三件事：固件基线采集 → 崩溃恢复判定 → 配置迁移。
    /// 只在服务路径调用；截图 / 自检实例与常驻实例同进程共存，在那里跑会误伤。
    /// </summary>
    public bool PrepareCpuTuning() => _cpuTuning.Prepare();

    /// <summary>在 CPU 调校的同一把串行锁内执行硬件写入，避免与采样拍 / 切套交叉写 MSR。</summary>
    public void RunCpuTuningSerialized(Action action) => _cpuTuning.RunSerialized(action);

    /// <summary>迁移顺序与幂等规则沿用原三条入口；集中在这里保证准备阶段不可拆。</summary>
    private void MigrateCpuConfigurationBeforeFirstWrite()
    {
        var lastMode = _model.Get("perf", "last_mode") is JsonValue lv
                       && lv.TryGetValue<string>(out var lm) ? lm : null;
        MigrateLegacyCpuProfiles(lastMode);
        NormalizeCpuConfigOrder();
        BackfillMissingCpuWalls();
        EnsureCpuConfigs();
    }

    /// <summary>给只有一头墙的旧存档补回另一头（初值与 <see cref="InitialCpuConfig"/> 同源）。</summary>
    private void BackfillMissingCpuWalls()
    {
        CpuMigrationResult result = default;
        var saved = _model.UpdateAtomic(p =>
        {
            result = CpuConfigMigration.BackfillMissingWalls(p, key =>
            {
                var init = InitialCpuConfig(key);
                return (init?.Pl1W, init?.Pl2W);
            });
            return result.Changed;
        });
        if (result.Changed)
            Console.WriteLine(saved.Ok
                ? Loc.T($"[cpu] 补齐 {result.Moved} 套配置缺失的功耗墙（已存的 PL1 与电压保持不变）")
                : Loc.T("[cpu] 补齐缺失的功耗墙失败：")
                  + (saved.Error ?? "配置我没能写进去"));
    }

    /// <summary>
    /// Intel 侧真正下发计划。重放的是已保存且已确认过的配置 ⇒ 不记 pending；
    /// 成功后再同步旧日志，把「不偏移」的域记成 0，避免老路径重放回旧欠压。
    /// </summary>
    private bool WriteIntelPlan(CpuTuningPlan plan)
    {
        var key = ActiveCpuConfig;
        if (!plan.NeedsMsrWrite)
        {
            // 六路全「不偏移」且没有墙：本来就一个字节都不发。以前仍把 null×8 送进
            // SetCpuLimit，回一句「没有可写入的项」⇒ 切套失败、每 30 秒重试，
            // RecordReplay 也跑不到（旧欠压留在 cpu-power.json，重放路径可能写回来）。
            QControl.Hal.Msr.CpuPowerBoot.RecordReplay(plan);
            // 但上一套由本程序写进硬件的欠压残留仍要清（自己写的自己清）：
            // 已确认提交记录里有负偏移才进写入通道核对，没有就不必白读 MSR。
            if (QControl.Hal.Msr.CpuPowerBoot.CommittedValues.HasNegativeVoltages)
            {
                var cr = PowerPlans.SetCpuLimit(null, null, 0, 0, 0, 0, 0, 0,
                    recordWrites: false, clearOwnedZero: true);
                if (cr["ok"] is JsonValue cv && cv.TryGetValue<bool>(out var cok) && cok)
                {
                    if (cr["volt_zero_cleared"] is JsonArray cl && cl.Count > 0)
                        Console.WriteLine("[cpu]" + Loc.T("；已把上一套写入的欠压残留清回不偏移：")
                                          + string.Join(" / ", cl.Select(n => n?.ToJsonString() ?? "?")));
                    return true;
                }
                // TS / XTU 在场或通道不可用：如实失败，交给序列退避重试（AlreadyApplied 未标记）。
                var cwhy = cr["error"] is JsonValue ce && ce.TryGetValue<string>(out var ces)
                    ? ces : cr.ToJsonString();
                LogCpuApplyError(cwhy);
                return false;
            }
            Console.WriteLine(Loc.T($"[cpu] 「{CpuConfigLabel(key)}」的六路偏移均为「不偏移」，不执行写入；")
                              + Loc.T("功耗墙维持当前值（本次未写入任何 MSR）"));
            return true;
        }

        var r = PowerPlans.SetCpuLimit(
            plan.Pl1W, plan.Pl2W,
            plan.Mv(CpuVoltagePlane.Core), plan.Mv(CpuVoltagePlane.Cache),
            plan.Mv(CpuVoltagePlane.Gt), plan.Mv(CpuVoltagePlane.GtUnslice),
            plan.Mv(CpuVoltagePlane.Sa), plan.Mv(CpuVoltagePlane.ECache),
            recordWrites: false, clearOwnedZero: true);

        var ok = r["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
        if (!ok)
        {
            var why = r["error"] is JsonValue ev && ev.TryGetValue<string>(out var s)
                ? s
                : r.ToJsonString();
            LogCpuApplyError(why);
            return false;
        }

        // 墙被写入通道钳过之后，日志里记实际写下去的那对，不记配置里的原始值。
        var recorded = plan with
        {
            Pl1W = plan.Pl1W is null ? null
                : r["pl1_w"] is JsonValue p1 && p1.TryGetValue<int>(out var w1) ? w1 : plan.Pl1W,
            Pl2W = plan.Pl2W is null ? null
                : r["pl2_w"] is JsonValue p2 && p2.TryGetValue<int>(out var w2) ? w2 : plan.Pl2W,
        };
        QControl.Hal.Msr.CpuPowerBoot.RecordReplay(recorded);
        // 「不偏移」的路若清掉了上一套的写入残留，日志要单独点名 —— Summary 里它只是"不偏移"。
        var clearedNote = r["volt_zero_cleared"] is JsonArray zc && zc.Count > 0
            ? Loc.T("；已把上一套写入的欠压残留清回不偏移：")
              + string.Join(" / ", zc.Select(n => n?.ToJsonString() ?? "?"))
            : null;
        Console.WriteLine(
            (plan.Pl1W is null
                ? plan.Voltages.Count == 0
                    ? Loc.T($"[cpu] 「{CpuConfigLabel(key)}」的六路偏移均为「不偏移」，不执行写入；")
                      + Loc.T("功耗墙维持当前值（本次未写入任何 MSR）")
                    : Loc.T($"[cpu] 已套用「{CpuConfigLabel(key)}」的电压偏移：功耗墙维持当前值（{plan.Summary()}）")
                : Loc.T($"[cpu] 已套用「{CpuConfigLabel(key)}」：{plan.Summary()}"))
            + clearedNote);
        return true;
    }

    /// <summary>AMD 侧真正下发计划（EC 覆盖；没有配置时交回固件默认）。</summary>
    private bool WriteAmdPlan(CpuTuningPlan plan)
    {
        var key = ActiveCpuConfig;
        if (plan.ReleaseAmdOverrides)
        {
            lock (_cpuGate)
            {
                if (!ReleaseAmdOverrides(out _)) return false;
                QControl.Hal.Msr.CpuPowerBoot.SaveAmd(null, null, null);
                QControl.Hal.Msr.CpuPowerBoot.CommitNow("[cpu] 当前配置跟随固件默认：清除待确认写入标记");
                InvalidateAmdLive();
                Console.WriteLine(Loc.T($"[cpu] 「{CpuConfigLabel(key)}」还没配过 ⇒ 跟随固件默认（AMD EC 覆盖已释放）"));
                return true;
            }
        }

        if (plan.Amd is not { } p) return false;
        var (ok, error) = ApplyAmdProfileToHardware(p, recordJournal: false);
        if (!ok)
        {
            LogCpuApplyError(error ?? "AMD EC 写入未确认");
            return false;
        }

        QControl.Hal.Msr.CpuPowerBoot.SaveAmd(p.SplW, p.SpptW, p.FpptW);
        lock (_cpuGate) InvalidateAmdLive();
        Console.WriteLine(Loc.T($"[cpu] 已套用「{CpuConfigLabel(key)}」：{p.Summary()}（AMD EC）"));
        return true;
    }

    /// <summary>同一原因只打一行；30 秒退避由串行入口负责。</summary>
    private void LogCpuApplyError(string why)
    {
        lock (_cpuGate)
        {
            if (why == _cpuLastError) return;
            _cpuLastError = why;
        }
        Console.Error.WriteLine(Loc.T($"[cpu] 套用「{CpuConfigLabel(ActiveCpuConfig)}」失败：{why}")
                                + Loc.T("（30 秒后再试；界面上的值仍是从硬件读回来的真值）"));
    }

    /// <summary>AMD 总开关关着时残留覆盖的交回重试（安全动作，不重放配置）。</summary>
    private void RetryAmdReleaseIfPending()
    {
        lock (_cpuGate)
        {
            if (!_amdOffChecked)
            {
                _amdOffChecked = true;
                _amdReleasePending = AmdPptSupported;
                _amdReleaseRetryAt = 0;
                _amdReleaseLastLog = null;
            }
            if (_amdReleasePending && Environment.TickCount64 >= _amdReleaseRetryAt)
                RetryAmdReleaseLocked();
        }
    }

    /// <summary>真硬件适配器：Core 只认接口，测试用假硬件替换。</summary>
    private sealed class CpuTuningHost : ICpuTuningHost
    {
        private readonly AppState _s;
        public CpuTuningHost(AppState state) => _s = state;

        public bool IsAmd => _s.IsAmdPlatform;
        public bool Enabled => _s.CpuConfigEnabled;
        public bool WriteAllowed => IsAmd
            ? _s.AmdPptSupported && _s.AmdWriteBlockedReason() is null
            : !QControl.Hal.Msr.ThrottleStopGuard.IsRunning()
              && !QControl.Hal.Msr.XtuGuard.IsRunning();
        public string ActiveKey => _s.ActiveCpuConfig;

        public CpuProfile? IntelProfile(string key)
        {
            var anyStored = AppState.CpuConfigKeys.Any(k => _s.CpuConfigFor(k) is not null);
            return CpuTuningPlan.ForConfig(_s.CpuConfigFor(key), anyStored,
                QControl.Hal.Msr.CpuPowerBoot.CommittedValues);
        }

        public AmdCpuProfile? AmdProfile(string key) => _s.AmdCpuConfigFor(key);

        public bool AlreadyApplied(string key) => _s._cpuApplied == key;

        /// <summary>
        /// 硬件此刻是否仍符合这套配置（TS/XTU 改写、别的程序接管、睡眠后固件重写都会让它变 false）。
        /// 墙与电压都用写入侧同一套位级判据；读不到通道时当"没证据证明被改过"，不反复撞硬件。
        /// AMD 走 <see cref="AppState.AmdStillApplied"/>：每 30 秒核对一次 EC 覆盖字段，
        /// 发现被外部工具或固件改写就返回 false 让采样拍重放。
        /// </summary>
        public bool StillApplied(string key)
        {
            if (_s.IsAmdPlatform) return _s.AmdStillApplied(key);
            // 与 CpuTuningSequence.Apply 的 IntelProfile 同源（含旧日志兜底）：
            // 否则三套配置都没存过时，写入侧按旧日志下发、核对侧却当空计划，
            // 外部改写后采样拍永远判「仍符合」而不再纠正。
            var plan = CpuTuningPlan.Build(IntelProfile(key), null, false, enabled: true);
            if (!plan.NeedsMsrWrite) return true;

            var wall = QControl.Hal.Msr.PkgPowerLimitMsr.Read();
            var volt = QControl.Hal.Msr.FivrOffset.ReadAll();
            if (wall is null && volt is null) return true;

            if (plan.Pl1W is { } p1 && plan.Pl2W is { } p2 && wall is { Locked: false } open)
            {
                var w1 = QControl.Core.Power.CpuPowerLimit.ClampPl1(p1, open.Pl1Watts);
                var w2 = QControl.Core.Power.CpuPowerLimit.ClampPl2(p2, open.Pl2Watts);
                if (QControl.Hal.Msr.PkgPowerLimitMsr.NeedsWrite(open, w1, w2)) return false;
            }

            if (volt is { } nowV)
            {
                foreach (var w in plan.Voltages)
                {
                    var plane = w.Plane switch
                    {
                        CpuVoltagePlane.Core => QControl.Hal.Msr.FivrPlane.Core,
                        CpuVoltagePlane.Cache => QControl.Hal.Msr.FivrPlane.Cache,
                        CpuVoltagePlane.Gt => QControl.Hal.Msr.FivrPlane.Gt,
                        CpuVoltagePlane.GtUnslice => QControl.Hal.Msr.FivrPlane.GtUnslice,
                        CpuVoltagePlane.Sa => QControl.Hal.Msr.FivrPlane.Sa,
                        CpuVoltagePlane.ECache => QControl.Hal.Msr.FivrPlane.ECache,
                        _ => throw new ArgumentOutOfRangeException(nameof(w.Plane)),
                    };
                    if (!QControl.Core.Power.CpuVoltageLimit.AlreadyAt(nowV.Of(plane), w.MilliVolts))
                        return false;
                }
            }
            return true;
        }

        public void MarkApplied(string key)
        {
            lock (_s._cpuGate)
            {
                _s._cpuApplied = key.Length > 0 ? key : null;
                _s._cpuLastError = null;
            }
        }

        public void MarkFailed(string error)
        {
            lock (_s._cpuGate)
            {
                if (error == _s._cpuLastError) return;
                _s._cpuLastError = error;
            }
            Console.Error.WriteLine(Loc.T("[cpu] 套用当前配置失败：") + error);
        }

        public void CaptureFirmwareBaseline()
        {
            _s.CaptureBootAmdBaseline();
            // AMD 只走 EC / SMU 那条基线（见 CaptureBootAmdBaseline）：0x610 与 0x150
            // 是 Intel 专有寄存器，FivrOffset.ReadAll 还要往 0x150 写六次读命令，
            // 在 AMD 上既不该发命令，读到的数也不能记成固件墙 / 电压基线。
            if (_s.IsAmdPlatform) return;
            _s.CaptureBootStockPl();
            _s.CaptureMchBarPl2();
            QControl.Hal.Msr.CpuPowerBoot.CaptureFirmwareOffsets();
        }

        public void SettleUnconfirmedWrite()
            => _s.RecoverUnconfirmedCpuWrite(_s.LastRunHadBugcheck);

        public void MigrateConfiguration() => _s.MigrateCpuConfigurationBeforeFirstWrite();

        public void ResetAfterWake()
        {
            if (IsAmd) return;              // AMD 走 EC，没有 MSR / MCHBAR 缓存
            _s._mmioPl2 = 0;                // 与 MCHBAR 缓存一起清，免得唤醒后补配置用旧 PL2
            QControl.Hal.Msr.MsrAccess.Reset();
            QControl.Hal.Msr.MchBarPowerLimit.Reset();
        }

        public void OnDisabledTick()
        {
            if (_s.IsAmdPlatform) _s.RetryAmdReleaseIfPending();
            else _s.RetryIntelRestoreIfPending();
        }

        public bool Write(CpuTuningPlan plan)
            => IsAmd ? _s.WriteAmdPlan(plan) : _s.WriteIntelPlan(plan);
    }

    /// <summary>
    /// 换一套（界面点选）。写盘 + 立刻套用，返回最新的状态（界面直接拿去渲染）。
    /// ⚠️ 只写 MSR 的两条墙与六路欠压，**不碰 EC / 风扇 / 电源计划** —— 那些归系统模式管。
    /// </summary>
    public JsonObject SetActiveCpuConfig(string key)
    {
        if (!CpuConfigKeys.Contains(key))
            return new JsonObject { ["ok"] = false, ["error"] = "不认识的配置键" };

        string? applyError = null;
        string? recovery = null;
        string prev;
        lock (_cpuGate)
        {
            prev = ActiveCpuConfig;
            if (!_model.Set(["cpu", "active"], JsonValue.Create(key)).Ok)
                return new JsonObject { ["ok"] = false, ["error"] = "切换失败：配置写入磁盘失败，未应用硬件。" };
            if (CpuConfigEnabled)
            {
                _cpuApplied = null;
                _cpuLastError = null;
            }
        }

        // 不持 _cpuGate 调串行入口：入口内部会拿这把锁，持锁进去会形成反向等待。
        var applyResult = _cpuTuning.Apply(CpuTuningTrigger.Switch);
        if (applyResult == CpuTuningResult.Conflict)
        {
            // TS / XTU 在场（或 AMD 供电暂停）期间：保留新选择，对方退出后由采样拍自动重放。
            // 不能回滚、也不能报「硬件未确认生效」—— 那会丢掉用户的选择，还把接管误说成切换失败。
            var pending = CpuLimitState();
            pending["pending"] = true;
            pending["pending_reason"] = IsAmdPlatform
                ? (AmdWriteBlockedReason() ?? Loc.T("当前供电条件暂停 CPU 写入，恢复后自动套用所选配置"))
                : Truthy(pending["ts_running"])
                    ? Loc.T("ThrottleStop 正在运行：它按自己的设定持续守着功耗墙与偏移电压，本页这两项暂时改不了。退出 ThrottleStop 后自动恢复。")
                    : Truthy(pending["xtu_running"])
                        ? Loc.T("Intel XTU 正在运行：它会在应用配置或系统恢复时改写功耗墙与偏移电压，")
                          + Loc.T("本页这两项暂时改不了。退出 XTU 后自动恢复。")
                        : Loc.T("当前供电条件暂停 CPU 写入，恢复后自动套用所选配置");
            Console.WriteLine(Loc.T("[cpu] 已记住所选配置，外部接管解除后自动套用：") + Str(pending["pending_reason"]));
            return pending;
        }

        lock (_cpuGate)
        {
            if (CpuConfigEnabled && _cpuApplied != key)
            {
                applyError = _cpuLastError ?? "硬件未确认生效";
                var restored = prev == key || _model.Set(["cpu", "active"], JsonValue.Create(prev)).Ok;
                _cpuApplied = null;
                recovery = restored
                    ? $"已保留选择「{CpuConfigLabel(prev)}」，等待重新应用并确认硬件"
                    : $"恢复原选择写盘失败，等待重新应用并确认「{CpuConfigLabel(ActiveCpuConfig)}」";
            }
        }
        if (applyError is not null)
        {
            var failed = CpuLimitState();
            failed["ok"] = false;
            failed["error"] = $"切换失败：{applyError}（{recovery}）";
            return failed;
        }
        return CpuLimitState();
    }

    /// <summary>
    /// 存某一套（界面「应用」）：调用方**先写硬件、成功了才存**（反过来会出现
    /// "配置说 55 W、硬件还是 100 W"）。这里只负责落盘 + 记账。
    /// </summary>
    public bool SaveCpuConfig(string key, CpuProfile? profile)
    {
        var r = _model.Set(["cpu", "profiles", key], profile is null ? null : profile.ToJson());
        if (!r.Ok) return false;

        lock (_cpuGate)
        {
            // 界面在保存前已经把这套值写进 MSR 了 ⇒ 记成"已套用"，免得采样那一拍又重写一遍。
            if (key == ActiveCpuConfig) _cpuApplied = key;
            _cpuLastError = null;
        }
        return true;
    }

    /// <summary>采样每拍调一次（选中的套没变就直接返回）。</summary>
    private void WatchCpuConfig()
    {
        // 两阶段提交：写完后稳定 60 秒才算确认（不 pending 时这里只是一个标志位判断）
        try { QControl.Hal.Msr.CpuPowerBoot.TryCommitIfStable(); } catch { /* 记账不许影响采样 */ }

        ApplyActiveCpuConfig();
    }

    // ================================================================ 崩溃回退

    /// <summary>上次开机发现"写入没确认"时的记录（给 `/api/guard` 与告警用）。</summary>
    private (CpuPowerValues Abandoned, CpuPowerValues Restored)? _cpuRollback;

    /// <summary>
    /// **进程启动时**（服务路径，不是截图/自检路径）检查上一笔 MSR 写入有没有确认过。
    ///
    /// <para>
    /// 没确认分两种，处置必须分开（2026-12-06 用户反馈"重启后 CPU 配置会被自动关掉"）：
    /// <list type="bullet">
    /// <item><b>同一次开机内</b>进程被杀 / 崩溃 ⇒ MSR 还带着那笔可疑值，照旧重放就是连环崩。
    ///   回退到上一份已确认的值、**关掉 CPU 调校总开关**、记一条告警。</item>
    /// <item><b>跨过一次重启</b>（`boot_skew_ms` 变了）：关机时进程被系统直接终止，
    ///   `Dispose` 里的提交跑不到 —— 这是正常关机，不是崩溃。只有系统事件日志里**真有蓝屏**
    ///   （<paramref name="crashEvidence"/>）才回退 + 关；否则提交这笔设定，开机照常重放。</item>
    /// </list>
    /// </para>
    /// <para>
    /// ⚠️ 必须排在 `Start()` 之前：采样线程第一拍就会按 `presets.cpu` 套用配置，
    /// 晚一步就等于"先把坏值又写了一遍，再来谈回退"。
    /// ⚠️ <paramref name="crashEvidence"/> 来自 <see cref="CheckLastSessionCrash"/>，
    /// 所以那个**必须排在它前面**（否则恒为 false，蓝屏后的那笔会被当成正常关机保留下来）。
    /// ⚠️ 只在服务启动路径调用。`--ui-shot` / `--selftest` 与常驻实例同进程共存，
    /// 在那里跑会把常驻实例刚写下的一笔（还在 60 秒等待期里）误判成崩溃。
    /// </para>
    /// </summary>
    public void RecoverUnconfirmedCpuWrite(bool crashEvidence)
    {
        (CpuPowerValues Abandoned, CpuPowerValues Restored)? rb;
        try { rb = QControl.Hal.Msr.CpuPowerBoot.RollbackUnconfirmed(crashEvidence); }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T("[cpu] 检查未确认写入时出错（跳过回退）：") + e.Message);
            return;
        }
        if (rb is not { } r) return;

        _cpuRollback = r;

        // 关键：关掉总开关。用户的配置（profiles）一个字都不改 —— 那是他自己调的，
        // 回退的是"这一笔没确认的写入"，不是"删掉他的配置"。
        _model.Set(["cpu", "enabled"], System.Text.Json.Nodes.JsonValue.Create(false));
        // AMD 的 EC 覆盖在重启后不一定随固件复位：关掉总开关的同时把 EC 字段释放回固件默认。
        if (IsAmdPlatform) TryReleaseAmdOverrides("CPU 调校已自动回退");

        Console.Error.WriteLine(Loc.T("[cpu] CPU 调校已自动关闭：上次写入后机器没能确认，")
                                + Loc.T("上一份已确认的值只回到记录里（总开关关着不写 MSR），当前按固件值运行；")
                                + Loc.T("先确认欠压与功耗墙没问题，再在性能页重新打开"));

        _guardLog.Add(new GuardAlert(
            GuardCodes.CpuRollback,
            GuardSeverity.Critical,
            "CPU 调校已自动回退",
            (crashEvidence
                ? "系统事件日志显示上次运行以蓝屏结束，且有一笔 CPU 设定没来得及确认，"
                : "同一次开机内有一笔 CPU 设定没来得及确认（进程被强杀 / 崩溃），")
            + "已放弃那份设定并关掉 CPU 调校总开关；"
            + $"上一份已确认的值已恢复到记录里（{Describe(r.Restored)}），当前硬件按固件值运行",
            0), DateTimeOffset.Now);
    }

    private static string Describe(CpuPowerValues v)
        => v.IsEmpty ? "固件默认" : v.ToJson().ToJsonString();

    /// <summary>
    /// 「CPU 功耗」整块状态 = MSR `0x610` 真值 + 当前系统模式下固件给的上限（MCHBAR 那份）
    /// + 三套配置一览 + 当前选中哪套。
    ///
    /// ⚠️ `dptf_pl1_w` 与"所选配置"无关：它跟着**系统模式**走（原厂切档只改它）。
    ///    实际长时功耗 = min(所选配置的 PL1, 这个值) —— 界面靠它标「· 实际 XX W」。
    /// ⚠️ 只认实时读到的 MCHBAR 值；读不到就是 null，界面什么都不标。
    ///    档案里的 `power.dptf_pl1_by_mode` 只作 `dptf_pl1_ref_w` 参考（那份是作者某时某刻的读数）。
    /// </summary>
    public JsonObject CpuLimitState()
    {
        if (IsAmdPlatform) return AmdCpuLimitState();
        var o = PowerPlans.CpuLimitState();
        var mode = Str((_cache?["perf"] as JsonObject)?["mode"]);

        // MSR 通道"不可用 → 可用 / 原因变了"各留一行：界面提示只活在 tooltip 里，
        // 事后查故障时日志若一个字都没有，就只能靠猜（2026-12-03 少了一条证据链）。
        var reason = Str(o["tune_reason"]);
        if (reason != _msrReasonLogged)
        {
            _msrReasonLogged = reason;
            Console.WriteLine(reason is null
                ? Loc.T("[msr] 通道恢复：功耗墙与六路欠压可读")
                : Loc.T("[msr] 不可用：") + reason);
        }

        var live = QControl.Hal.Msr.MchBarPowerLimit.Read();
        PkgPowerLimitState? liveOn = live is { Pl1Enabled: true } l ? l : null;

        // 记住固件那份 PL2，给"配置没存墙"时的初始值兜底（见 InitialCpuConfig）。
        // 必须与 MmioPl2Fallback() 同口径：未启用 / 不合理的读数不许进缓存，
        // 否则会绕过它的合理性校验固化进三套配置。
        if (PlausibleLiveMmioPl2() is { } mmioP2) _mmioPl2 = mmioP2;

        o["dptf_pl1_w"] = liveOn?.Pl1Watts;
        o["dptf_source"] = liveOn is not null ? "mmio" : null;
        o["cpu_enabled"] = CpuConfigEnabled;
        // 「跟随系统模式」开关的真值，界面卡头那颗开关按它回填
        o["follow_cpu_config"] = FollowCpuConfig;
        // TS 在跑 ⇒ 界面把 CPU 配置那几块置灰（只读不写；进程检测只用于显示，不参与写入判定）
        o["ts_running"] = QControl.Hal.Msr.ThrottleStopGuard.RefreshRunning();
        // XTU 同理（只看它的程序进程，常驻服务不算）
        o["xtu_running"] = XtuRunning;
        // 档案没记按档 DPTF 时，从 MCHBAR 实时副本观测当前档的动态 PL1，供「复位」与补齐空配置
        // 作本档默认值；外部工具在跑 / 电池供电时不记，免得把别人的设定或电池策略当成原厂按档上限。
        // 观测内部会现读 EC 确认档位并等档位稳定，避免把切档瞬间的高值记到旧档头上（见 TryObserveDptfPl1）。
        if (mode is not null && liveOn is { Pl1Watts: > 0 and var dptfNow }
            && QControl.Hal.Sensors.SystemSensors.AcPlugged() != false)
            TryObserveDptfPl1(mode, dptfNow, Truthy(o["ts_running"]) || XtuRunning);
        o["dptf_pl1_ref_w"] = mode is null ? null : Current.DptfPl1For(mode);
        o["mmio_pl2_w"] = live?.Pl2Watts;

        var active = ActiveCpuConfig;
        o["active"] = active;

        var cfgs = new JsonObject();
        foreach (var key in CpuConfigKeys)
        {
            var saved = CpuConfigFor(key);
            var shown = saved ?? InitialCpuConfig(key);
            cfgs[key] = new JsonObject
            {
                ["name"] = CpuConfigName(key),
                ["pl1_w"] = shown?.Pl1W,
                ["pl2_w"] = shown?.Pl2W,
                // 六路欠压也按**这套配置自己存的值**报（2026-11-29 用户报「TS 的配置怎么显示在
                // 我们的 CPU 配置里」）：顶层那六个 `*_offset_mv` 是 MSR 的实时值 ——
                // ThrottleStop 在跑时那是它的设定，面板拿它当"这套配置"摆出来就是别人的值。
                // 这里另给一份"我们自己存的"，面板在 TS 接管时显示这一份。
                ["core_mv"] = shown?.CoreMv,
                ["cache_mv"] = shown?.CacheMv,
                ["e_cache_mv"] = shown?.ECacheMv,
                ["gt_mv"] = shown?.GtMv,
                ["gt_unslice_mv"] = shown?.GtUnsliceMv,
                ["sa_mv"] = shown?.SaMv,
                ["saved"] = saved is not null,
                ["summary"] = shown?.Summary(),
            };
        }
        o["configs"] = cfgs;

        // 「恢复默认」用：这一套的初始值（c1/c2/c3 = 档案里的 35/55/110）。
        // 该档没有档案实测也没有本机按档观测时，初始值只是机器级固件墙（最高档的墙）；
        // 此时复位不得把已存值往上抬，否则低档 DPTF 上限下的 55 W 配置会复位成 110 W。
        var init = InitialCpuConfig(active);
        var defPl1 = init?.Pl1W;
        if (defPl1 is { } wallPl1 && !HasMeasuredDptfPl1(active))
            defPl1 = CpuFirmwarePl.GuardResetDefault(wallPl1, CpuConfigFor(active)?.Pl1W);
        o["default_pl1_w"] = defPl1;
        o["default_pl2_w"] = init?.Pl2W;
        return o;
    }
}
