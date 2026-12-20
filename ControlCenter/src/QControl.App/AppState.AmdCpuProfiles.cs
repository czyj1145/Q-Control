using System.Text.Json.Nodes;
using QControl.Core.Power;
using QControl.Hal.Msr;
using QControl.Hal.PawnIo;
using QControl.Hal.Sensors;

namespace QControl.App;

/// <summary>
/// AppState 分片：**AMD CPU 功耗配置**（仅已标定的 AMD 机型：COLORFIRE R16 Pro / Ryzen 7 8745HX / DP118）。
///
/// 规则与兜底跟 Intel 的「三套 CPU 配置」完全同一套（见 <see cref="AppState.CpuProfiles"/>）：
///   · 三套配置 c1 / c2 / c3（配置 1 高功耗），与系统模式脱钩；存储同一份 `presets.cpu`
///     （`enabled` 缺键即关、`active` 缺键即 c1、`names` 改名、`profiles.cN` 存 `spl_w/sppt_w/fppt_w`）；
///   · 采样每拍 <see cref="WatchCpuConfig"/> → 套用当前选中那套：关着不写、同套不重复写、
///     失败 30 秒退避；
///   · 没有存过配置 / 复位 = 跟随固件默认（把 EC 覆盖字段写回 0/0/0 交回固件）；
///   · 用户显式「应用」：先写硬件、SMU 读回确认成功才保存；写前落两阶段提交日志（pending），
///     稳定 60 秒提交；启动发现未确认（同一次开机内被杀 / 有蓝屏证据）⇒ 释放 EC 覆盖、
///     关总开关并记严重告警；蓝屏降级同样会释放覆盖；
///   · 仅对 AMD 处理器 + 已标定机型档案 + CPU/主板/BIOS 精确命中开放写入；
///     其它 AMD 机型一个字节都不写。
///
/// 写入通道：EC RAM 字段 0x29 / 0x2A / 0x2B（NSPL / NSPT / NFPT，整瓦），
/// 经 PawnIO LpcACPIEC 直连 ACPI EC 端口；写入前校验机型、EC 总闸、管理员、原厂进程争用、
/// 风扇保护；写入顺序保证中间态不会出现 Slow &gt; Fast；写后用 SMU PM 表回读确认。
/// </summary>
public sealed partial class AppState
{
    private readonly object _amdLiveGate = new();
    private long _amdLiveAt;
    private JsonObject? _amdLiveCache;
    private bool _amdPowerSuspended;

    private CpuConfigPowerPolicy AmdCpuPowerState()
        => new(CpuConfigRequested, SystemSensors.AcPlugged());

    /// <summary>
    /// 总开关关闭后 EC 覆盖还没完全交回（EC 超时 / 事务异常等）：采样拍每 5 秒重试，
    /// 直到字段真正清零。否则失败前写进去的中间值（旧逻辑会把 sPPT 先压到 15 W）
    /// 会把 CPU 一直卡在低功耗，且开关关着时没有任何路径会再动它。
    /// </summary>
    private bool _amdReleasePending;
    private long _amdReleaseRetryAt;
    private string? _amdReleaseLastLog;
    private bool _amdOffChecked;

    /// <summary>该套已保存的 AMD 配置（null = 还没配过 ⇒ 跟随固件默认）。</summary>
    public AmdCpuProfile? AmdCpuConfigFor(string key)
        => AmdCpuProfile.Parse(_model.Get("cpu", "profiles", key));

    /// <summary>
    /// 该套的初始值 / 复位值：机型档案 `power.amd_ppt_by_mode.{beast,game,office}`
    /// （与 Intel 的 `dptf_pl1_by_mode` 同一个口径：c1=狂暴 / c2=游戏 / c3=办公）。
    /// 档案没记就是 null（不猜）—— 界面以 SMU 当前读回值为起点，点应用才写入并保存。
    /// </summary>
    public AmdCpuProfile? InitialAmdCpuConfig(string key)
    {
        var mode = Array.IndexOf(CpuConfigKeys, key) switch { 0 => "beast", 1 => "game", 2 => "office", _ => null };
        return AmdCpuProfile.ParseMode(_device.Raw["power"], mode);
    }

    /// <summary>当前 EC 性能档对应的档案固件默认功耗（缺项 ⇒ null，不猜）。</summary>
    private AmdCpuProfile? AmdFirmwareDefaultsForApmd(int apmd)
        => AmdCpuProfile.ParseMode(_device.Raw["power"], AmdCpuProfile.ModeKeyForApmd(apmd));

    /// <summary>
    /// 这套是不是被用户「复位」过（交回固件默认）：复位会删掉 profiles[key]，但
    /// <see cref="EnsureAmdCpuConfigs"/> 下次启动不能又按档案初始值把它补回来，
    /// 否则复位只生效到重启前。用户重新点「应用」保存配置时清掉这个标记。
    /// </summary>
    private bool AmdFollowsFirmware(string key)
        => _model.Get("cpu", "follow_firmware", key) is JsonValue v
           && v.TryGetValue<bool>(out var b) && b;

    /// <summary>启动时补齐 AMD 三套的初始值（只写配置，不碰硬件）。</summary>
    public void EnsureAmdCpuConfigs()
    {
        var active = ActiveCpuConfig;
        var filled = 0;
        foreach (var key in CpuConfigKeys)
        {
            if (AmdCpuConfigFor(key) is not null) continue;
            if (AmdFollowsFirmware(key)) continue;
            if (InitialAmdCpuConfig(key) is not { } p) continue;
            if (!_model.Set(["cpu", "profiles", key], p.ToJson()).Ok) continue;
            filled++;
            Console.WriteLine(Loc.T($"[cpu] 补齐「{CpuConfigLabel(key)}」的 AMD 初始配置：{p.Summary()}"));
        }
        if (filled > 0) Console.WriteLine(Loc.T($"[cpu] AMD 本次补齐 {filled} 套；当前选「{CpuConfigLabel(active)}」"));
    }

    /// <summary>AMD 当前运行限值（SMU PM 表回读，2 秒缓存）。界面起点 / 状态用。</summary>
    private JsonObject AmdLiveLimitsState()
    {
        if (!AmdPptSupported)
            return new JsonObject { ["ok"] = false, ["error"] = AmdPowerUnsupportedReason() };
        lock (_amdLiveGate)
        {
            var now = Environment.TickCount64;
            if (_amdLiveCache is not null && now - _amdLiveAt < 2000)
                return (JsonObject)_amdLiveCache.DeepClone();
            var r = AmdDragonRangePower.ReadLimits(AmdPptProfile);
            var o = new JsonObject
            {
                ["ok"] = r.Limits is not null,
                ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
            if (r.Limits is { } v)
            {
                o["stapm_w"] = Math.Round((double)v.Stapm, 1);
                o["slow_w"] = Math.Round((double)v.Slow, 1);
                o["fast_w"] = Math.Round((double)v.Fast, 1);
            }
            else o["error"] = r.Message;
            _amdLiveCache = o;
            _amdLiveAt = now;
            return (JsonObject)o.DeepClone();
        }
    }

    private void InvalidateAmdLive() { lock (_amdLiveGate) _amdLiveAt = 0; }

    /// <summary>界面「重读通道」：丢掉 SMU 读回缓存，下一次立即重读。</summary>
    internal void ResetAmdLiveCache() => InvalidateAmdLive();

    /// <summary>
    /// 不能写入 AMD 功耗配置时的具体原因（界面 / 接口 / 日志共用）。
    /// 不再只说「尚未适配」：把卡在哪一层说清，作者和用户才知道下一步该补什么。
    /// </summary>
    internal string AmdPowerUnsupportedReason()
    {
        if (!IsAmdPlatform) return "非 AMD 平台";
        if (AmdDragonRangePower.UnsupportedReason(_device.Raw["power"]) is { } hal) return hal;
        if (_device is not { Verified: true, CalibratedForMachine: true })
            return $"机型档案未标定（当前档案 {_device.Id}，需要 verified 且型号名命中 calibrated_for）";
        return "未满足 AMD 功耗写入条件";
    }

    /// <summary>写入前的统一闸门（与 Intel 的 MSR 守卫同一职责）。返回 null = 允许写。</summary>
    private string? AmdWriteBlockedReason()
    {
        if (!AmdPptSupported) return "当前 AMD 机型尚未适配：" + AmdPowerUnsupportedReason();
        if (AmdCpuPowerState().BlockReason is { } powerBlocked) return powerBlocked;
        if (!Current.WritesAllowed) return "EC 写入未开启（机型不允许写，或设置页「EC 控制」已关闭）。";
        if (!_ec.IsAdmin()) return "需要管理员权限（EC 端口写入要管理员令牌）。";
        if (VendorEcAlive) return "原厂控制中心正在运行：暂停 EC 写入，退出原厂软件后自动恢复。";
        if (FanGuardState()["stuck"] is JsonValue st && st.TryGetValue<bool>(out var stuck) && stuck)
            return "风扇保护告警中，已暂停写入。";
        return null;
    }

    /// <summary>切总开关：开 = 立刻套用当前那套；关 = 把 EC 覆盖交回固件默认（失败会持续重试）。</summary>
    private void SetAmdCpuConfigEnabled(bool enabled)
    {
        if (enabled)
        {
            lock (_cpuGate)
            {
                _cpuApplied = null;
                _cpuLastError = null;
                _cpuRetryAt = 0;
                _amdReleasePending = false;
                _amdReleaseLastLog = null;
                _amdOffChecked = false;
            }
            ApplyActiveCpuConfig(force: true);
            return;
        }

        lock (_cpuGate)
        {
            _cpuApplied = null;
            _cpuLastError = null;
            _cpuRetryAt = 0;
            _amdOffChecked = true;
            _amdReleaseLastLog = null;
            if (!AmdPptSupported)
            {
                _amdReleasePending = false;
                return;
            }
            try
            {
                if (AmdWriteBlockedReason() is { } blocked)
                {
                    _amdReleasePending = true;
                    _amdReleaseRetryAt = Environment.TickCount64 + AmdReleaseRetryMs;
                    Console.Error.WriteLine(Loc.T("[cpu] 总开关已关闭，但未释放 AMD EC 覆盖：") + blocked
                                            + Loc.T("（之后自动重试，期间不重放配置）"));
                    return;
                }
                if (!ReleaseAmdOverrides(out var apmd))
                {
                    _amdReleasePending = true;
                    _amdReleaseRetryAt = Environment.TickCount64 + AmdReleaseRetryMs;
                    Console.Error.WriteLine(Loc.T("[cpu] 总开关已关闭，但 AMD EC 覆盖未完全交回")
                                            + Loc.T("（之后自动重试，期间不重放配置）"));
                    return;
                }
                _amdReleasePending = false;
                CpuPowerBoot.SaveAmd(null, null, null);
                CpuPowerBoot.CommitNow("[cpu] 总开关已关闭：清除待确认写入标记");
                if (AmdDragonRangePower.ReadLimits(AmdPptProfile).Limits is { } live
                    && AmdBaselineMismatch(live, AmdCpuProfile.ModeKeyForApmd(apmd)) is { } mismatch)
                    Console.Error.WriteLine(Loc.T("[cpu] 总开关已关闭，但 AMD 读回与固件基线不符：") + mismatch);
                Console.WriteLine(Loc.T("[cpu] 总开关已关闭：AMD EC 覆盖已交回固件默认"));
            }
            catch (Exception e)
            {
                _amdReleasePending = true;
                _amdReleaseRetryAt = Environment.TickCount64 + AmdReleaseRetryMs;
                Console.Error.WriteLine(Loc.T("[cpu] 总开关已关闭，交回固件失败：") + e.Message
                                        + Loc.T("（之后自动重试，期间不重放配置）"));
            }
        }
    }

    /// <summary>关总开关后释放失败的重试间隔：别把 EC 打满，也别让残留覆盖长期留在硬件里。</summary>
    private const long AmdReleaseRetryMs = 5_000;

    /// <summary>关总开关状态下补交回（采样拍调用，已持 <c>_cpuGate</c>）。</summary>
    private void RetryAmdReleaseLocked()
    {
        _amdReleaseRetryAt = Environment.TickCount64 + AmdReleaseRetryMs;
        try
        {
            if (AmdWriteBlockedReason() is { } blocked)
            {
                LogAmdReleasePending(blocked);
                return;
            }
            if (!ReleaseAmdOverrides(out var apmd))
            {
                LogAmdReleasePending("EC 覆盖未完全清零");
                return;
            }
            _amdReleasePending = false;
            _amdReleaseLastLog = null;
            CpuPowerBoot.SaveAmd(null, null, null);
            CpuPowerBoot.CommitNow("[cpu] 总开关关闭期间：清除待确认写入标记");
            if (AmdDragonRangePower.ReadLimits(AmdPptProfile).Limits is { } live
                && AmdBaselineMismatch(live, AmdCpuProfile.ModeKeyForApmd(apmd)) is { } mismatch)
                Console.Error.WriteLine(Loc.T("[cpu] 总开关关闭期间交回完成，但 AMD 读回与固件基线不符：") + mismatch);
            Console.WriteLine(Loc.T("[cpu] 总开关关闭期间：AMD EC 覆盖已自动交回固件默认"));
        }
        catch (Exception e)
        {
            LogAmdReleasePending(e.Message);
        }
    }

    /// <summary>同一原因只打一行日志，避免每 5 秒刷屏；原因变了再报。</summary>
    private void LogAmdReleasePending(string why)
    {
        if (why == _amdReleaseLastLog) return;
        _amdReleaseLastLog = why;
        Console.Error.WriteLine(Loc.T("[cpu] 总开关关闭中，交回固件尚未完成：") + why
                                + Loc.T("（每 5 秒自动重试，期间不重放配置）"));
    }

    /// <summary>采样每拍调（在 <c>_cpuGate</c> 内）：套用当前选中的 AMD 配置。</summary>
    private void ApplyActiveAmdCpuConfigLocked(bool force)
    {
        var key = ActiveCpuConfig;
        var power = AmdCpuPowerState();
        if (power.BlockReason is { } powerBlocked)
        {
            if (!_amdPowerSuspended && power.Requested)
                Console.WriteLine("[cpu] " + powerBlocked);
            _amdPowerSuspended = true;
            _cpuApplied = null;
            _cpuLastError = null;
            _cpuRetryAt = 0;
            return;
        }
        if (_amdPowerSuspended)
        {
            _amdPowerSuspended = false;
            _cpuApplied = null;
            _cpuRetryAt = 0;
            if (power.Requested)
                Console.WriteLine(Loc.T($"[cpu] 已接入交流电：恢复 CPU 配置总开关，重新应用「{CpuConfigLabel(key)}」"));
        }
        if (!CpuConfigEnabled)
        {
            // 总开关关着：不重放配置；但残留覆盖必须继续交回（含上次进程失败 / 上次启动时
            // 就已关着的情况），否则会一直卡在释放中间态。首次进入只查一次，EC 全 0 时就是一次读。
            if (!_amdOffChecked)
            {
                _amdOffChecked = true;
                _amdReleasePending = AmdPptSupported;
                _amdReleaseRetryAt = 0;
                _amdReleaseLastLog = null;
            }
            if (_amdReleasePending && Environment.TickCount64 >= _amdReleaseRetryAt)
                RetryAmdReleaseLocked();
            return;
        }
        _amdOffChecked = false;
        _amdReleasePending = false;
        if (!AmdPptSupported) return;       // 未适配的 AMD 机型：只读不写
        if (!force && key == _cpuApplied) return;
        if (!force && Environment.TickCount64 < _cpuRetryAt) return;

        var p = AmdCpuConfigFor(key);
        try
        {
            if (p is null)
            {
                // 没配过 / 已复位 ⇒ 跟随固件默认：把之前可能留下的覆盖释放掉。
                var blocked = AmdWriteBlockedReason();
                if (blocked is not null) throw new IOException(blocked);
                if (!ReleaseAmdOverrides(out _))
                    throw new IOException("释放 EC 覆盖未确认，等待重新应用。");
                _cpuApplied = key;
                _cpuLastError = null;
                InvalidateAmdLive();
                Console.WriteLine(Loc.T($"[cpu] 「{CpuConfigLabel(key)}」还没配过 ⇒ 跟随固件默认（AMD EC 覆盖已释放）"));
                return;
            }

            var (ok, error) = ApplyAmdProfileToHardware(p, recordJournal: false);
            if (ok)
            {
                _cpuApplied = key;
                _cpuLastError = null;
                InvalidateAmdLive();
                Console.WriteLine(Loc.T($"[cpu] 已套用「{CpuConfigLabel(key)}」：{p.Summary()}（AMD EC）"));
                return;
            }
            _cpuRetryAt = Environment.TickCount64 + 30_000;
            if (error != _cpuLastError)
            {
                _cpuLastError = error;
                Console.Error.WriteLine(Loc.T($"[cpu] 套用「{CpuConfigLabel(key)}」失败：{error}")
                    + (force ? Loc.T("（本次操作未确认生效）") : Loc.T("（30 秒后再试）")));
            }
        }
        catch (Exception ex)
        {
            _cpuRetryAt = Environment.TickCount64 + 30_000;
            if (ex.Message != _cpuLastError)
            {
                _cpuLastError = ex.Message;
                Console.Error.WriteLine(Loc.T($"[cpu] 套用「{CpuConfigLabel(key)}」失败：{ex.Message}")
                    + (force ? Loc.T("（本次操作未确认生效）") : Loc.T("（30 秒后再试）")));
            }
        }
    }

    /// <summary>
    /// 把一套 AMD 配置写进 EC 并用 SMU 回读确认。
    /// <paramref name="recordJournal"/> = true 只用于用户显式「应用」：写前落 pending（两阶段提交）。
    /// </summary>
    private (bool Ok, string? Error) ApplyAmdProfileToHardware(AmdCpuProfile p, bool recordJournal)
    {
        if (AmdWriteBlockedReason() is { } blocked) return (false, blocked);

        var ec = EcRamPort.ReadDp118Power(AmdPptProfile);
        if (ec.Apmd > 2) return (false, $"EC 性能档读数异常（APMD={ec.Apmd}），已停止。");
        var live = AmdDragonRangePower.ReadLimits(AmdPptProfile);
        if (live.Limits is not { } lv) return (false, "SMU 读回失败：" + live.Message);
        if (!lv.ValidBaseline) return (false, "SMU 当前限值异常，已停止。");

        // EC 三字段全 0 时，此刻的 PM 表就是固件默认值：启动快照没抓到（例如原厂软件
        // 当时还在跑）就在这里补一条。只观测，不参与下面的写入计划。
        if (ec.Nspl == 0 && ec.Nspt == 0 && ec.Nfpt == 0)
            ObserveAmdPower(lv, "ec-zero", AmdCpuProfile.ModeKeyForApmd(ec.Apmd));

        // EC 字段 0 = 没有覆盖（跟随固件默认）：排写入顺序时拿 SMU 当前真值当基线，
        // 免得把 0 当成"当前限值 0"而先写 Fast 制造 Slow > Fast 的中间态。
        // 同时把原始字节交给计划层：目标等于固件默认值时 EC 0 也要写成显式覆盖（钉住配置），
        // 否则切系统模式后固件默认随档变化，已保存的配置就跟着漂移了。
        static byte Effective(byte ecByte, float liveW)
            => ecByte != 0 ? ecByte : (byte)Math.Clamp((int)Math.Round(liveW), 0, 255);
        var rawEc = new Dp118EcPowerBytes(ec.Nspl, ec.Nspt, ec.Nfpt);
        var plan = Dp118EcPptPlan.Plan(
            new Dp118EcPowerBytes(Effective(ec.Nspl, lv.Stapm), Effective(ec.Nspt, lv.Slow), Effective(ec.Nfpt, lv.Fast)),
            p.SplW, p.SpptW, p.FpptW, rawEc);

        // 只有真要写 EC 才落"待确认"日志：前面的校验失败 / 无需写入（目标与当前值一致）
        // 不该留下 pending —— 否则失败后 60 秒内重启会被误判成崩溃回退并关掉总开关。
        if (recordJournal && plan.Count > 0) CpuPowerBoot.BeginChange();

        foreach (var write in plan)
        {
            if (AmdWriteBlockedReason() is { } writeBlocked) return (false, writeBlocked);
            (byte Apmd, byte Nspl, byte Nspt, byte Nfpt) rb;
            try { rb = EcRamPort.WriteDp118PptByte(write.Field, write.Watts, AmdPptProfile); }
            catch (Exception ex)
            {
                return (false, $"{write.Field}={write.Watts} W 写入或回读未确认：{ex.Message}"
                    + "；已有字段可能生效，需重新应用并确认配置。");
            }
            if (rb.Apmd != ec.Apmd)
                return (false, $"{write.Field}={write.Watts} W 写入后检测到性能档变化"
                    + $"（APMD 0x{ec.Apmd:X2}→0x{rb.Apmd:X2}），未保存；前面字段可能已生效，需重新应用确认配置。");
            var actual = write.Field switch
            {
                Dp118EcPowerField.Nspl => rb.Nspl,
                Dp118EcPowerField.Nspt => rb.Nspt,
                Dp118EcPowerField.Nfpt => rb.Nfpt,
                _ => -1,
            };
            if (actual != write.Watts)
                return (false, $"{write.Field} 写入 {write.Watts} W，但 EC 回读为 {actual}，未确认生效；"
                    + "前面字段可能已生效，需重新应用确认配置。");
            Console.WriteLine($"[cpu] AMD WRITE {write.Field}={write.Watts} W readback {rb}");
        }

        // SMU 回读确认（EC 需要约 0.1–1 秒把新限值下发；最多等 2 秒，避免长时间占住采样线程）。
        // 2026-12-18 起要求连续两次稳定命中：第一次命中可能是还没被别的控制源改回去的瞬间。
        var samples = new List<DragonRangePpt>();
        for (var i = 0; i < 40; i++)
        {
            if (AmdCpuPowerState().BlockReason is { } powerBlocked) return (false, powerBlocked);
            if (AmdDragonRangePower.ReadLimits(AmdPptProfile).Limits is { } x)
            {
                samples.Add(x);
                if (AmdPowerReadback.Apply(p, samples) is { Ok: true }) return (true, null);
            }
            if (i < 39) Thread.Sleep(50);
        }
        var verdict = AmdPowerReadback.Apply(p, samples);
        return (false, $"SMU 未在 2 秒内确认本套配置：{verdict.Message}");
    }

    /// <summary>
    /// 把 EC 覆盖字段写回 0/0/0（交回固件默认）。写入顺序由 <see cref="Dp118EcPptPlan.PlanRelease"/>
    /// 按**当前性能档的档案固件默认值**排定（狂暴 / 游戏 / 办公各自的 sPPT / fPPT）：
    /// 中间态直接用固件默认值过渡，不再写 15 W 下限 —— 旧逻辑在清空途中失败会把 CPU
    /// 锁在 15 W，且开关关着时没有任何路径会再改它（2026-12-18 反馈）。
    /// </summary>
    private bool ReleaseAmdOverrides(out byte apmd)
    {
        apmd = 0;
        if (AmdWriteBlockedReason() is { } blocked) throw new IOException(blocked);
        var ec = EcRamPort.ReadDp118Power(AmdPptProfile);
        apmd = ec.Apmd;
        if (ec.Apmd > 2) throw new InvalidDataException($"EC 性能档读数异常（APMD={ec.Apmd}）。");

        var defaults = AmdFirmwareDefaultsForApmd(ec.Apmd);
        if (ec.Nspl == 0 && ec.Nspt == 0 && ec.Nfpt == 0)
        {
            // 覆盖字段已全 0 = 已交回固件。核对一下 SMU 读回是否与当前档固件默认一致；
            // 不一致只提示（可能是别的控制源或 BIOS 策略不同），不再把它当"没释放"反复重试。
            if (defaults is { } d0
                && AmdDragonRangePower.ReadLimits(AmdPptProfile).Limits is { } settled
                && (Math.Abs(settled.Slow - d0.SpptW) > 0.6f || Math.Abs(settled.Fast - d0.FpptW) > 0.6f))
                Console.Error.WriteLine(Loc.T($"[cpu] AMD EC 覆盖已为 0，但 SMU 读回（{settled.Describe()}）")
                                        + Loc.T($"与当前档固件默认（{d0.Summary()}）不一致"));
            InvalidateAmdLive();
            return true;
        }

        var plan = Dp118EcPptPlan.PlanRelease(
            new Dp118EcPowerBytes(ec.Nspl, ec.Nspt, ec.Nfpt), defaults?.SpptW, defaults?.FpptW);
        foreach (var write in plan)
        {
            if (AmdWriteBlockedReason() is { } writeBlocked) throw new IOException(writeBlocked);
            var rb = EcRamPort.WriteDp118PptByte(write.Field, write.Watts, AmdPptProfile);
            if (rb.Apmd != ec.Apmd || ReadBack(rb, write.Field) != write.Watts) return false;

            if (write.Field == Dp118EcPowerField.Nspl) continue;   // 恢复哨兵，无 SMU 回读可等
            if (write.Watts != 0)
            {
                // 仅档案缺该档固件默认值时才会走到的旧式"先压到下限"中间步。
                WaitFor(x => x.Slow <= write.Watts + 0.5f && x.Slow <= x.Fast + 0.01f,
                    "释放前压低 sPPT 后 SMU Slow 未跟随。");
            }
            else if (write.Field == Dp118EcPowerField.Nfpt)
            {
                WaitFor(x => (defaults is { } d
                                 ? Math.Abs(x.Fast - d.FpptW) <= 0.6f
                                 : x.Fast is >= 15 and <= 300)
                             && x.Slow <= x.Fast + 0.01f,
                    "释放 fPPT 后 SMU Fast 未回到固件默认。");
            }
            else
            {
                WaitFor(x => (defaults is { } d
                                 ? Math.Abs(x.Slow - d.SpptW) <= 0.6f
                                 : x.Slow is >= 15 and <= 300)
                             && x.Slow <= x.Fast + 0.01f,
                    "释放 sPPT 后 SMU Slow 未回到固件默认。");
            }
        }
        InvalidateAmdLive();
        return true;

        static int ReadBack((byte Apmd, byte Nspl, byte Nspt, byte Nfpt) r, Dp118EcPowerField field)
            => field switch
            {
                Dp118EcPowerField.Nspl => r.Nspl,
                Dp118EcPowerField.Nspt => r.Nspt,
                Dp118EcPowerField.Nfpt => r.Nfpt,
                _ => -1,
            };

        void WaitFor(Func<DragonRangePpt, bool> ok, string error)
        {
            for (var i = 0; i < 40; i++)
            {
                if (AmdCpuPowerState().BlockReason is { } powerBlocked) throw new IOException(powerBlocked);
                Thread.Sleep(50);
                if (AmdDragonRangePower.ReadLimits(AmdPptProfile).Limits is { } x && ok(x)) return;
            }
            throw new TimeoutException(error);
        }
    }

    /// <summary>启动回退 / 蓝屏降级时尽力释放 AMD EC 覆盖（失败只记日志，不影响主流程）。</summary>
    internal bool TryReleaseAmdOverrides(string why)
    {
        try
        {
            // 未适配机型本来就没写过 EC 覆盖 ⇒ 没有要交回的东西，按成功处理。
            if (!AmdPptSupported) return true;
            if (AmdWriteBlockedReason() is { } blocked)
            {
                Console.Error.WriteLine(Loc.T($"[cpu] {why}：未释放 AMD EC 覆盖（{blocked}）"));
                return false;
            }
            var released = ReleaseAmdOverrides(out _);
            if (released) CpuPowerBoot.SaveAmd(null, null, null);
            Console.Error.WriteLine(released
                ? Loc.T($"[cpu] {why}：AMD EC 覆盖已释放，交回固件默认")
                : Loc.T($"[cpu] {why}：释放 AMD EC 覆盖未确认"));
            return released;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T($"[cpu] {why}：释放 AMD EC 覆盖失败：{e.Message}"));
            return false;
        }
    }

    /// <summary>
    /// 界面显式「应用」一套 AMD 配置：只允许改当前选中的那套（别的套只保存不写硬件）；
    /// 先写硬件、SMU 读回确认成功才保存。
    /// </summary>
    public JsonObject SaveAndApplyAmdCpuConfig(string key, int spl, int sppt, int fppt, bool acknowledgeOverFppt)
    {
        if (!AmdPptSupported)
            return new JsonObject { ["ok"] = false, ["error"] = "当前 AMD 机型尚未适配：" + AmdPowerUnsupportedReason() };
        if (!AmdCpuProfile.Valid(spl, sppt, fppt))
            return new JsonObject { ["ok"] = false, ["error"] = "需满足 SPL/sPPT 15–95 W、fPPT 15–120 W，且 sPPT ≤ fPPT。" };
        if (AmdCpuProfile.AboveNormalFppt(fppt) && !acknowledgeOverFppt)
            return new JsonObject { ["ok"] = false, ["error"] = "fPPT 高于常规上限 108 W，必须明确确认后才能写入。" };
        if (!CpuConfigKeys.Contains(key))
            return new JsonObject { ["ok"] = false, ["error"] = "不认识的配置键（c1 / c2 / c3）。" };

        var profile = new AmdCpuProfile(spl, sppt, fppt);
        lock (_cpuGate)
        {
            try
            {
                var power = AmdCpuPowerState();
                var isActive = key == ActiveCpuConfig;
                if (isActive && !power.CanEdit)
                    return new JsonObject { ["ok"] = false, ["error"] = "CPU 配置总开关已关闭：请先打开开关再应用。" };
                if (!power.ShouldApply(isActive))
                {
                    var savedOnly = _model.Set(["cpu", "profiles", key], profile.ToJson()).Ok;
                    if (savedOnly) _model.Set(["cpu", "follow_firmware", key], null);
                    if (savedOnly && isActive)
                    {
                        _cpuApplied = null;
                        _cpuRetryAt = 0;
                    }
                    // 只有正在使用的那套才存在"接入交流电后自动应用"；改未选中的那套只保存，
                    // 无论供电如何都要切过去才生效（不报 pending_ac 误导界面）。
                    var pendingAc = isActive && power.AcPlugged != true;
                    var message = !savedOnly ? "配置写入磁盘失败。"
                        : pendingAc
                            ? $"已保存到「{CpuConfigLabel(key)}」：{profile.Summary()}。当前不写入硬件，接入交流电后应用选中的配置。"
                            : $"已保存到「{CpuConfigLabel(key)}」：{profile.Summary()}。当前仍在用「{CpuConfigLabel(ActiveCpuConfig)}」，切到这一套后生效。";
                    if (savedOnly) Console.WriteLine("[cpu] " + message);
                    return new JsonObject
                    {
                        ["ok"] = savedOnly, ["saved"] = savedOnly, ["key"] = key, ["offline"] = true,
                        ["pending_ac"] = pendingAc,
                        ["message"] = message,
                    };
                }
                if (!CpuConfigEnabled)
                    return new JsonObject { ["ok"] = false, ["error"] = "CPU 配置总开关已关闭：请先打开开关再应用。" };
                if (AmdWriteBlockedReason() is { } blocked)
                    return new JsonObject { ["ok"] = false, ["error"] = blocked };

                var (ok, error) = ApplyAmdProfileToHardware(profile, recordJournal: true);
                if (!ok)
                {
                    // 写入没确认：让采样下一拍按已保存的旧配置重放一次，把硬件拉回一致状态。
                    _cpuApplied = null;
                    _cpuLastError = error;
                    _cpuRetryAt = 0;
                    return new JsonObject { ["ok"] = false, ["error"] = error ?? "写入失败。" };
                }

                CpuPowerBoot.SaveAmd(spl, sppt, fppt);
                var saved = _model.Set(["cpu", "profiles", key], profile.ToJson()).Ok;
                if (saved) _model.Set(["cpu", "follow_firmware", key], null);
                // 硬件已写入并确认：写盘失败时也不能把 `_cpuApplied` 置空，否则下一拍采样会把
                // 不存在的配置当成「未配置」去释放 EC 覆盖，与回执「本次生效」相反。
                _cpuApplied = key;
                _cpuLastError = null;
                _cpuRetryAt = 0;
                InvalidateAmdLive();
                return new JsonObject
                {
                    ["ok"] = true, ["saved"] = saved, ["key"] = key, ["spl_w"] = spl, ["sppt_w"] = sppt, ["fppt_w"] = fppt,
                    ["message"] = saved
                        ? $"已应用到「{CpuConfigLabel(key)}」并记住：{profile.Summary()}。"
                        : "已写入硬件，但配置写盘失败（本次生效，重启后不重放）。",
                };
            }
            catch (Exception ex)
            {
                _cpuApplied = null;
                _cpuRetryAt = 0;
                _cpuLastError = ex.Message;
                return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
            }
        }
    }

    /// <summary>界面显式「复位」一套 AMD 配置：释放 EC 覆盖、交回固件默认，并清掉已保存配置。</summary>
    public JsonObject ResetAmdCpuConfig(string key)
    {
        if (!AmdPptSupported)
            return new JsonObject { ["ok"] = false, ["error"] = "当前 AMD 机型尚未适配：" + AmdPowerUnsupportedReason() };
        if (!CpuConfigKeys.Contains(key))
            return new JsonObject { ["ok"] = false, ["error"] = "不认识的配置键（c1 / c2 / c3）。" };
        lock (_cpuGate)
        {
            try
            {
                var power = AmdCpuPowerState();
                var isActive = key == ActiveCpuConfig;
                if (!isActive || (power.CanEdit && !power.Enabled))
                {
                    var cleared = _model.Set(["cpu", "profiles", key], null).Ok;
                    if (cleared) _model.Set(["cpu", "follow_firmware", key], JsonValue.Create(true));
                    if (cleared && isActive)
                    {
                        _cpuApplied = null;
                        _cpuRetryAt = 0;
                    }
                    var pendingAc = isActive && power.AcPlugged != true;
                    return new JsonObject
                    {
                        ["ok"] = cleared, ["saved"] = cleared, ["key"] = key, ["offline"] = true,
                        ["pending_ac"] = pendingAc,
                        ["message"] = cleared
                            ? pendingAc
                                ? $"已删除「{CpuConfigLabel(key)}」的自定义配置，当前不写入硬件；接入交流电后跟随固件默认。"
                                : $"已删除「{CpuConfigLabel(key)}」的自定义配置，该套跟随固件默认；当前运行的「{CpuConfigLabel(ActiveCpuConfig)}」不受影响。"
                            : "删除配置失败。",
                    };
                }
                if (AmdWriteBlockedReason() is { } blocked)
                    return new JsonObject { ["ok"] = false, ["error"] = blocked };
                if (!ReleaseAmdOverrides(out var apmd))
                {
                    // 释放可能写了一半：让采样下一拍按已保存配置重放一次，把硬件拉回一致状态。
                    _cpuApplied = null;
                    _cpuRetryAt = 0;
                    return new JsonObject { ["ok"] = false, ["error"] = "释放 EC 覆盖时性能档发生变化，未复位。" };
                }

                var clearedActive = _model.Set(["cpu", "profiles", key], null).Ok;
                if (clearedActive) _model.Set(["cpu", "follow_firmware", key], JsonValue.Create(true));
                CpuPowerBoot.SaveAmd(null, null, null);
                CpuPowerBoot.CommitNow("[cpu] AMD 配置已复位：清除待确认写入标记");
                _cpuApplied = key;
                _cpuLastError = null;
                _cpuRetryAt = 0;
                InvalidateAmdLive();
                var live = AmdDragonRangePower.ReadLimits(AmdPptProfile).Limits;
                string? baselineNote = null;
                var modeKey = AmdCpuProfile.ModeKeyForApmd(apmd);
                if (live is { } x)
                {
                    if (AmdBaselineMismatch(x, modeKey) is { } mismatch)
                    {
                        baselineNote = "；" + mismatch;
                        Console.Error.WriteLine(Loc.T("[cpu] AMD 复位后 ") + mismatch);
                    }
                    else ObserveAmdPower(x, "reset", modeKey);
                }
                return new JsonObject
                {
                    ["ok"] = true, ["saved"] = clearedActive, ["key"] = key,
                    ["message"] = $"已恢复「{CpuConfigLabel(key)}」为固件默认"
                                  + (live is { } shown ? $"：{shown.Describe()}{baselineNote}。" : "。"),
                };
            }
            catch (Exception ex)
            {
                // 同 Release 失败：EC 可能已部分写入，下一拍重放已保存配置恢复一致。
                _cpuApplied = null;
                _cpuRetryAt = 0;
                return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
            }
        }
    }

    /// <summary>
    /// 采集包里的 AMD 功耗标定段（只读）：EC RAM 256 字节快照（含 0x29/0x2A/0x2B/0x95 关键字段）
    /// 与 RyzenSMU 只读探测。不写任何 EC 字段或 SMU 命令。
    /// 采集期对未适配机型放行（与「一键采集 / 观察」同一条闸门）；平时只对可信机型读取。
    /// </summary>
    internal JsonObject AmdPowerCaptureBlock(JsonArray notes)
    {
        var o = new JsonObject { ["applicable"] = IsAmdPlatform };
        if (!IsAmdPlatform) return o;
        o["supported_for_write"] = AmdPptSupported;

        var vendorBlocked = _ecBlock is not null || VendorEcAlive;
        try
        {
            if (_shuttingDown)
            {
                o["ec_ram"] = new JsonObject { ["ok"] = false, ["reason"] = "正在关机，未读取。" };
                notes.Add("AMD EC RAM 未读取：正在关机。");
            }
            else if (vendorBlocked)
            {
                o["ec_ram"] = new JsonObject { ["ok"] = false, ["reason"] = "原厂控制中心正在运行：EC 通信已暂停。" };
                notes.Add("AMD EC RAM 未读取：原厂控制中心正在运行。");
            }
            else if (!_device.MachineTrusted && !(Adopting || Observing || AdoptStep > 0))
            {
                o["ec_ram"] = new JsonObject { ["ok"] = false, ["reason"] = "未适配机型：请在「一键采集」中读取。" };
                notes.Add("AMD EC RAM 未读取：未适配机型，需在一键采集中读取。");
            }
            else
            {
                var read = EcRamPort.ReadDetailed(0, 0x100);
                if (!read.Ok || read.Data is null)
                {
                    o["ec_ram"] = new JsonObject { ["ok"] = false, ["reason"] = read.Error ?? "读不到 EC RAM" };
                    notes.Add("AMD EC RAM 读取失败：" + (read.Error ?? "原因未知"));
                }
                else
                {
                    var bytes = read.Data;
                    var arr = new JsonArray();
                    foreach (var b in bytes) arr.Add(b);
                    o["ec_ram"] = new JsonObject
                    {
                        ["ok"] = true,
                        ["hex"] = string.Join(' ', bytes.Select(b => b.ToString("X2"))),
                        ["bytes"] = arr,
                        ["apmd_0x95"] = bytes[0x95],
                        ["nspl_0x29"] = bytes[0x29],
                        ["nspt_0x2A"] = bytes[0x2A],
                        ["nfpt_0x2B"] = bytes[0x2B],
                    };
                }
            }
        }
        catch (Exception e)
        {
            o["ec_ram"] = new JsonObject { ["ok"] = false, ["reason"] = e.Message };
            notes.Add("AMD EC RAM 读取异常：" + e.Message);
        }

        try
        {
            if (vendorBlocked)
            {
                o["smu"] = new JsonObject { ["ok"] = false, ["reason"] = "原厂控制中心正在运行：未查询 SMU。" };
            }
            else
            {
                o["smu"] = AmdDragonRangePower.ProbeForCapture(_device.Raw["power"]);
            }
        }
        catch (Exception e)
        {
            o["smu"] = new JsonObject { ["ok"] = false, ["reason"] = e.Message };
            notes.Add("AMD SMU 探测异常：" + e.Message);
        }
        var verdict = BuildAmdAdaptationVerdict(o);
        var verdictJson = verdict.ToJson();
        if (verdict.Status == "reusable" && o["smu"] is JsonObject smu)
            AmdPowerAdaptation.AttachSuggestedProfile(verdictJson, smu);
        o["verdict"] = verdictJson;
        return o;
    }

    private static int? ByteNode(JsonObject? o, string key)
    {
        if (o?[key] is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<byte>(out var b)) return b;
        if (v.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        return null;
    }

    private static long? LongNode(JsonValue? v)
    {
        if (v is null) return null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        return null;
    }

    private AmdAdaptationVerdict BuildAmdAdaptationVerdict(JsonObject capture)
    {
        var er = capture["ec_ram"] as JsonObject;
        var ecOk = er?["ok"] is JsonValue ev && ev.TryGetValue<bool>(out var eb) && eb;
        var sm = capture["smu"] as JsonObject;
        var smuOk = sm?["ok"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) && sb;
        var code = sm?["code_name"] is JsonValue cv ? LongNode(cv) : null;
        var pm = sm?["pm_table_version"] is JsonValue pv && pv.TryGetValue<string>(out var ps) ? ps : null;
        return AmdPowerAdaptation.Evaluate(IsAmdPlatform, smuOk, code, pm, ecOk,
            ByteNode(er, "nspl_0x29"), ByteNode(er, "nspt_0x2A"), ByteNode(er, "nfpt_0x2B"),
            AmdPptSupported);
    }

    /// <summary>采集后段（原厂观察完成）把三档 APMD 等观察证据附到判定卡上。</summary>
    public void EnrichAmdPowerVerdict(JsonObject capture, JsonObject? observation)
    {
        if (capture["verdict"] is JsonObject v)
            AmdPowerAdaptation.AttachObservation(v, observation);
    }

    /// <summary>
    /// AMD 版 CPU 状态：沿用 <see cref="CpuLimitState"/> 的字段名（configs / active / cpu_enabled …），
    /// 另给 `amd_supported` 与 `amd_live`（SMU 当前读回值）。
    /// </summary>
    public JsonObject AmdCpuLimitState()
    {
        // AMD 平台不走 Intel MSR（0x610 / 0x150）：不调用 PowerPlans.CpuLimitState，
        // 免得每次轮询都对不存在的寄存器发读命令与 FIVR mailbox 写命令；字段名保持同构，界面与 DTO 不用分支。
        var o = new JsonObject
        {
            ["ok"] = true,
            ["cpu_vendor"] = CpuVendors.ToWire(CpuVendors.Classify(CpuSensors.VendorId)),
            ["pl_available"] = false,
            ["pl1_w"] = null,
            ["pl2_w"] = null,
            ["pl1_enabled"] = null,
            ["pl2_enabled"] = null,
            ["locked"] = false,
            ["source"] = "none",
            ["ts_running"] = false,
            ["xtu_running"] = false,
            ["tune_reason"] = null,
            ["volt_available"] = false,
            ["core_offset_mv"] = null,
            ["cache_offset_mv"] = null,
            ["gt_offset_mv"] = null,
            ["gt_unslice_offset_mv"] = null,
            ["sa_offset_mv"] = null,
            ["e_cache_offset_mv"] = null,
            ["bios_offsets"] = null,
        };
        var power = AmdCpuPowerState();
        o["cpu_enabled"] = power.Enabled;
        o["cpu_can_edit"] = AmdPptSupported && power.CanEdit;
        o["cpu_requested"] = power.Requested;
        o["cpu_power_reason"] = power.BlockReason;
        o["amd_supported"] = AmdPptSupported;
        o["amd_live"] = AmdLiveLimitsState();

        var active = ActiveCpuConfig;
        o["active"] = active;

        var cfgs = new JsonObject();
        foreach (var key in CpuConfigKeys)
        {
            var saved = AmdCpuConfigFor(key);
            var shown = saved ?? InitialAmdCpuConfig(key);
            cfgs[key] = new JsonObject
            {
                ["name"] = CpuConfigName(key),
                ["spl_w"] = shown?.SplW,
                ["sppt_w"] = shown?.SpptW,
                ["fppt_w"] = shown?.FpptW,
                ["saved"] = saved is not null,
                ["summary"] = shown?.Summary() ?? "固件默认",
            };
        }
        o["configs"] = cfgs;

        var init = InitialAmdCpuConfig(active);
        o["default_spl_w"] = init?.SplW;
        o["default_sppt_w"] = init?.SpptW;
        o["default_fppt_w"] = init?.FpptW;
        return o;
    }
}
