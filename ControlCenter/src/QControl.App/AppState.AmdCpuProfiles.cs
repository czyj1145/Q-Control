using System.Text.Json.Nodes;
using QControl.Core.Power;
using QControl.Hal.Msr;
using QControl.Hal.PawnIo;
using QControl.Hal.Sensors;
using QControl.Hal.Sys;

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

    // 「已套用的配置现在还在不在」的节流核对：每 30 秒最多读一次 EC + SMU，
    // 避免采样线程每拍都撞 SMU 通道。读失败按"没有证据证明被改过"处理。
    private long _amdVerifyAt = long.MinValue / 2;
    private bool _amdVerified = true;
    private const long AmdVerifyIntervalMs = 30_000;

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
        return AmdTargetConfigForMode(mode);
    }

    /// <summary>
    /// 该档的目标功耗：优先取本机命中的变体条目里的 <c>ppt_by_mode</c>（按机型实测调高后的目标，
    /// 如 9850HX DP113 游戏档 90 W），缺项再退回 <c>power.amd_ppt_by_mode</c> 的固件默认值。
    /// 固件默认仍单独保留给基线核对与「复位 / 交回固件」的过渡值用。
    /// </summary>
    private AmdCpuProfile? AmdTargetConfigForMode(string? modeKey)
        => AmdPptProfile?.TargetForMode(modeKey)
           ?? AmdCpuProfile.ParseMode(_device.Raw["power"], modeKey);

    /// <summary>当前 EC 性能档对应的档案固件默认功耗（缺项 ⇒ null，不猜）。</summary>
    private AmdCpuProfile? AmdFirmwareDefaultsForApmd(int apmd)
        => AmdCpuProfile.ParseMode(_device.Raw["power"], AmdCpuProfile.ModeKeyForApmd(apmd));

    /// <summary>变体目标功耗的一次性升级标记：用户改过 / 应用过 / 复位过就不再自动替换。</summary>
    private bool AmdTargetNotApplied(string key)
        => !(_model.Get("cpu", "amd_target_applied", key) is JsonValue v
             && v.TryGetValue<bool>(out var b) && b);

    private void MarkAmdTargetApplied(string key)
        => _model.Set(["cpu", "amd_target_applied", key], JsonValue.Create(true));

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
        var upgraded = 0;
        foreach (var key in CpuConfigKeys)
        {
            var mode = Array.IndexOf(CpuConfigKeys, key) switch { 0 => "beast", 1 => "game", 2 => "office", _ => null };
            var target = AmdTargetConfigForMode(mode);
            var saved = AmdCpuConfigFor(key);
            if (saved is null)
            {
                if (AmdFollowsFirmware(key)) continue;
                if (target is not { } p) continue;
                if (!_model.Set(["cpu", "profiles", key], p.ToJson()).Ok) continue;
                MarkAmdTargetApplied(key);
                filled++;
                Console.WriteLine(Loc.T($"[cpu] 补齐「{CpuConfigLabel(key)}」的 AMD 初始配置：{p.Summary()}"));
                continue;
            }
            // 变体档案把这一档的目标调高了（如 9850HX DP113 游戏档 90 W）：保存值仍是固件默认
            // 且这次升级还没做过时替换一次；用户改过 / 应用过 / 复位过的配置不动。
            if (target is { } t && saved != t && AmdTargetNotApplied(key)
                && saved == AmdCpuProfile.ParseMode(_device.Raw["power"], mode)
                && _model.Set(["cpu", "profiles", key], t.ToJson()).Ok)
            {
                MarkAmdTargetApplied(key);
                upgraded++;
                Console.WriteLine(Loc.T($"[cpu] 「{CpuConfigLabel(key)}」的 AMD 配置由固件默认 {saved.Summary()} 调整为 {t.Summary()}"));
            }
        }
        if (filled > 0) Console.WriteLine(Loc.T($"[cpu] AMD 本次补齐 {filled} 套；当前选「{CpuConfigLabel(active)}」"));
        if (upgraded > 0) Console.WriteLine(Loc.T($"[cpu] AMD 本次按机型档案调整 {upgraded} 套；当前选「{CpuConfigLabel(active)}」"));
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
            if (_ecBlock is not null || VendorEcAlive)
            {
                // 原厂占用 EC 时也不发 SMU 命令：EC 固件自己会下发限值，
                // 此时抢 SMU 通道没有意义，还会和原厂/固件的模式切换互相干扰。
                var blocked = new JsonObject
                {
                    ["ok"] = false,
                    ["error"] = Loc.T("原厂控制中心正在运行：已暂停 SMU 读取，退出后自动恢复。"),
                };
                _amdLiveCache = blocked;
                _amdLiveAt = now;
                return (JsonObject)blocked.DeepClone();
            }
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

    private void InvalidateAmdLive()
    {
        lock (_amdLiveGate)
        {
            _amdLiveAt = 0;
            // 刚写入 / 刚释放 / 用户点了重读：下一次核对从当前时刻重新计时。
            _amdVerifyAt = Environment.TickCount64;
            _amdVerified = true;
        }
    }

    /// <summary>
    /// 当前选中的 AMD 配置是否仍生效（核对 EC 三个覆盖字段）。与 Intel 的 <c>StillApplied</c> 同职责：
    /// 被其他软件或固件改写后返回 false，采样拍会重放；读不到硬件时返回 true，不反复撞硬件。
    /// SMU 直写类工具由 <see cref="AmdTuningGuard"/> 在写入侧让路，这里不额外每 30 秒撞 SMU 通道。
    /// </summary>
    private bool AmdStillApplied(string key)
    {
        if (!AmdPptSupported) return true;
        // 与直连 EC 的其他路径同口径：原厂占用时连只读核对也停，不抢 0x62/0x66，
        // 也不把切档中间态误判成"配置被改写"。占用解除后由 CpuTuningSequence
        // 的 _wasBlocked 清掉已套用标记强制重放，不依赖这里的核对结果。
        if (_ecBlock is not null || VendorEcAlive) return true;
        if (AmdCpuConfigFor(key) is not { } want) return true;

        var now = Environment.TickCount64;
        lock (_amdLiveGate)
        {
            if (now - _amdVerifyAt < AmdVerifyIntervalMs) return _amdVerified;
        }

        var ok = true;
        try
        {
            var ec = EcRamPort.ReadDp118Power(AmdPptProfile);
            if (ec.Apmd <= 2 && (ec.Nspl != want.SplW || ec.Nspt != want.SpptW || ec.Nfpt != want.FpptW))
                ok = false;
        }
        catch
        {
            ok = true;
        }

        lock (_amdLiveGate)
        {
            // 读硬件期间若有写入 / 用户点重读调用了 InvalidateAmdLive，别用旧时间戳
            // 把它的重置覆盖掉（否则刚写入后的 30 秒静默期会被这次并发核对缩短）。
            if (_amdVerifyAt > now) return true;
            _amdVerifyAt = now;
            _amdVerified = ok;
        }
        if (!ok)
            Console.WriteLine(Loc.T("[cpu] AMD EC 覆盖与所选配置不一致：可能有其他控制源改写，准备重新套用"));
        return ok;
    }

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
        // _ecBlock 还含原厂 FanControlStatus=1 的辅助占用证据（进程名单不在时也会拦）；
        // 正常 EC 通道按它停全部通信，AMD 直写 EC 必须走同一道闸。
        if (_ecBlock is not null) return _ecBlock;
        if (AmdTuningGuard.RunningTool() is { } tool)
            return Loc.T("检测到外部 CPU 调校工具正在运行（") + tool
                   + Loc.T("）：它可能同时改写 CPU 功耗限值，已暂停写入；退出后自动恢复。");
        if (FanGuardState()["stuck"] is JsonValue st && st.TryGetValue<bool>(out var stuck) && stuck)
            return "风扇保护告警中，已暂停写入。";
        return null;
    }

    /// <summary>
    /// 切总开关：开 = 立刻套用当前那套；关 = 把 EC 覆盖交回固件默认（失败会持续重试）。
    /// 返回非 null 表示这次显式套用的结果（仅 enabled=true 时），供界面说明为何暂时未生效。
    /// </summary>
    private CpuTuningResult? SetAmdCpuConfigEnabled(bool enabled)
    {
        if (enabled)
        {
            lock (_cpuGate)
            {
                _cpuApplied = null;
                _cpuLastError = null;
                _amdReleasePending = false;
                _amdReleaseLastLog = null;
                _amdOffChecked = false;
            }
            // 与切套 / 开机 / 唤醒共用同一条串行入口，不持 _cpuGate 进去。
            return _cpuTuning.Apply(CpuTuningTrigger.Enable);
        }

        lock (_cpuGate)
        {
            _cpuApplied = null;
            _cpuLastError = null;
            _amdOffChecked = true;
            _amdReleaseLastLog = null;
            if (!AmdPptSupported)
            {
                _amdReleasePending = false;
                return null;
            }
            try
            {
                if (AmdWriteBlockedReason() is { } blocked)
                {
                    _amdReleasePending = true;
                    _amdReleaseRetryAt = Environment.TickCount64 + AmdReleaseRetryMs;
                    Console.Error.WriteLine(Loc.T("[cpu] 总开关已关闭，但未释放 AMD EC 覆盖：") + blocked
                                            + Loc.T("（之后自动重试，期间不重放配置）"));
                    return null;
                }
                if (!ReleaseAmdOverrides(out var apmd))
                {
                    _amdReleasePending = true;
                    _amdReleaseRetryAt = Environment.TickCount64 + AmdReleaseRetryMs;
                    Console.Error.WriteLine(Loc.T("[cpu] 总开关已关闭，但 AMD EC 覆盖未完全交回")
                                            + Loc.T("（之后自动重试，期间不重放配置）"));
                    return null;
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
            return null;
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
            // 回读期间原厂或外部调校工具可能启动：每 0.5 秒复查一次闸门，命中立即让路。
            // ReadLimits 等 Global\Access_PCI 最多 2 秒，40 次不复查最坏会卡住采样线程 80 秒，
            // 还会把"让路"误报成"SMU 未在 2 秒内确认本套配置"。
            if (i % 10 == 0 && AmdWriteBlockedReason() is { } blockedNow) return (false, blockedNow);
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
                // 释放途中原厂或外部工具接管时立即中止，交给调用方的 pending 重试，
                // 避免与对方争抢 SMU 通道直到 40 次等待全部超时。
                if (i % 10 == 0 && AmdWriteBlockedReason() is { } laterBlocked) throw new IOException(laterBlocked);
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
                    if (savedOnly) MarkAmdTargetApplied(key);
                    if (savedOnly && isActive)
                    {
                        _cpuApplied = null;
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
                    return new JsonObject { ["ok"] = false, ["error"] = error ?? "写入失败。" };
                }

                CpuPowerBoot.SaveAmd(spl, sppt, fppt);
                var saved = _model.Set(["cpu", "profiles", key], profile.ToJson()).Ok;
                if (saved) _model.Set(["cpu", "follow_firmware", key], null);
                if (saved) MarkAmdTargetApplied(key);
                // 硬件已写入并确认：写盘失败时也不能把 `_cpuApplied` 置空，否则下一拍采样会把
                // 不存在的配置当成「未配置」去释放 EC 覆盖，与回执「本次生效」相反。
                _cpuApplied = key;
                _cpuLastError = null;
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
                    if (cleared) MarkAmdTargetApplied(key);
                    if (cleared && isActive)
                    {
                        _cpuApplied = null;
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
                    return new JsonObject { ["ok"] = false, ["error"] = "释放 EC 覆盖时性能档发生变化，未复位。" };
                }

                var clearedActive = _model.Set(["cpu", "profiles", key], null).Ok;
                if (clearedActive) _model.Set(["cpu", "follow_firmware", key], JsonValue.Create(true));
                if (clearedActive) MarkAmdTargetApplied(key);
                CpuPowerBoot.SaveAmd(null, null, null);
                CpuPowerBoot.CommitNow("[cpu] AMD 配置已复位：清除待确认写入标记");
                _cpuApplied = key;
                _cpuLastError = null;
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
                var f = EcRamPort.ReadPowerFields();
                o["ec_ram"] = new JsonObject
                {
                    ["ok"] = true,
                    ["apmd_0x95"] = f.Apmd,
                    ["nspl_0x29"] = f.Nspl,
                    ["nspt_0x2A"] = f.Nspt,
                    ["nfpt_0x2B"] = f.Nfpt,
                    ["note"] = "仅读 0x95/0x29/0x2A/0x2B 五个字节；不做 256 字节整段扫描。",
                };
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
        o["follow_cpu_config"] = FollowCpuConfig;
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
