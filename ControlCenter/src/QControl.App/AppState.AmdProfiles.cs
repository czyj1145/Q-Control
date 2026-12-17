using System.Text.Json.Nodes;
using QControl.Core.Power;
using QControl.Hal.PawnIo;

namespace QControl.App;

/// <summary>
/// DP118 专用的按性能档 EC 功耗配置。与 Intel 的 cpu.profiles 独立：
/// 系统当前是哪一档，就使用该档保存的 SPL/sPPT/fPPT；该档没有保存配置时写回
/// EC 的默认标记 0/0/0，让固件按本档默认值运行。非零覆盖会跨档保留，所以切档
/// 必须由这里主动切换为本档的值，不能沿用上一个档的覆盖。
/// </summary>
public sealed partial class AppState
{
    public static readonly string[] AmdModeKeys = ["beast", "game", "office"];
    private readonly object _amdProfileGate = new();
    private readonly object _amdLiveGate = new();
    private long _amdLiveAt;
    private JsonObject? _amdLiveCache;
    private string? _amdAppliedMode, _amdAppliedSignature, _amdProfileError;
    private long _amdProfileRetryAt;

    public static string AmdModeLabel(string mode) => mode switch
    {
        "beast" => "狂暴模式", "game" => "游戏模式", "office" => "办公模式", _ => mode
    };

    public static string? AmdConfigKeyForMode(string? mode) => mode switch
    {
        "beast" => "c1", "game" => "c2", "office" => "c3", _ => null
    };

    public static string? AmdModeForKey(string? key) => key switch
    {
        "c1" => "beast", "c2" => "game", "c3" => "office", _ => null
    };

    public Dp118ModeProfile? SavedAmdProfile(string mode)
        => Dp118ModeProfile.Parse(_model.Get("cpu", "amd_profiles", mode));

    public JsonObject SetAmdProfileEnabled(bool enabled)
    {
        if (!AmdPptSupported) return new JsonObject { ["ok"] = false, ["error"] = "当前 AMD 机型尚未完成精确适配。" };
        var saved = _model.Set(["cpu", "amd_enabled"], JsonValue.Create(enabled));
        if (!saved.Ok) return new JsonObject { ["ok"] = false, ["error"] = saved.Error ?? "保存设置失败。" };
        lock (_amdProfileGate)
        {
            if (enabled)
            {
                _amdAppliedMode = null;
                _amdAppliedSignature = null;
                _amdProfileRetryAt = 0;
            }
            else if (_amdAppliedMode is { } appliedMode)
            {
                try
                {
                    if (ApplyAmdProfileCore(appliedMode, null))
                    {
                        _amdAppliedMode = null;
                        _amdAppliedSignature = null;
                        _amdProfileError = null;
                        InvalidateAmdLive();
                    }
                    else _amdProfileRetryAt = Environment.TickCount64 + 15_000;
                }
                catch (Exception ex)
                {
                    _amdProfileError = ex.Message;
                    _amdProfileRetryAt = Environment.TickCount64 + 15_000;
                }
            }
        }
        return new JsonObject { ["ok"] = true, ["enabled"] = enabled,
            ["message"] = enabled ? "AMD 实验性调节已开启；当前性能档配置将在下一次状态同步时应用。"
                                   : "AMD 实验性调节已关闭；当前 EC 覆盖已尝试交回固件。" };
    }

    /// <summary>面板自动读取 SMU 现值；2 秒缓存，写入进行中不抢邮箱。</summary>
    public JsonObject? AmdLiveLimits()
    {
        if (!AmdPptSupported) return null;
        lock (_amdLiveGate)
        {
            long now = Environment.TickCount64;
            if (_amdLiveCache is not null && now - _amdLiveAt < 2000) return (JsonObject)_amdLiveCache.DeepClone();
            if (!Monitor.TryEnter(_amdProfileGate)) return _amdLiveCache is null ? null : (JsonObject)_amdLiveCache.DeepClone();
            try
            {
                var r = AmdDragonRangePower.ReadLimits();
                var o = new JsonObject { ["ok"] = r.Limits is not null, ["at"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
                if (r.Limits is { } v)
                {
                    o["stapm_w"] = v.Stapm; o["slow_w"] = v.Slow; o["fast_w"] = v.Fast;
                }
                else o["error"] = r.Message;
                _amdLiveCache = o;
                _amdLiveAt = now;
                return (JsonObject)o.DeepClone();
            }
            finally { Monitor.Exit(_amdProfileGate); }
        }
    }

    private void InvalidateAmdLive() { lock (_amdLiveGate) _amdLiveAt = 0; }

    public JsonObject AmdProfilesState()
    {
        var all = new JsonObject();
        foreach (var mode in AmdModeKeys)
        {
            var p = SavedAmdProfile(mode);
            all[mode] = new JsonObject
            {
                ["saved"] = p is not null,
                ["spl_w"] = p?.SplW, ["sppt_w"] = p?.SpptW, ["fppt_w"] = p?.FpptW,
                ["summary"] = p?.Summary() ?? "固件默认",
            };
        }
        return all;
    }

    /// <summary>按当前性能档同步 EC 覆盖；每拍调用，同一档/同一配置已完成时立即返回。</summary>
    private void WatchAmdProfile(string? mode)
    {
        if (!AmdPptSupported || mode is null || !AmdModeKeys.Contains(mode)) return;
        lock (_amdProfileGate)
        {
            bool enabled = Truthy(_model.Get(JsonValue.Create(false), "cpu", "amd_enabled"));
            if (!enabled)
            {
                // Turning the experimental feature off returns the active EC override to firmware defaults.
                if (_amdAppliedMode is not { } appliedMode) return;
                if (ApplyAmdProfileCore(appliedMode, null))
                {
                    _amdAppliedMode = null;
                    _amdAppliedSignature = null;
                    _amdProfileError = null;
                    InvalidateAmdLive();
                    Console.WriteLine("[amd-profile] 已关闭，EC 覆盖已交回固件");
                }
                return;
            }
            var wanted = SavedAmdProfile(mode);
            var signature = wanted?.ToJson().ToJsonString() ?? "default";
            if (_amdAppliedMode == mode && _amdAppliedSignature == signature) return;
            if (Environment.TickCount64 < _amdProfileRetryAt) return;
            try
            {
                if (ApplyAmdProfileCore(mode, wanted))
                {
                    _amdAppliedMode = mode;
                    _amdAppliedSignature = signature;
                    _amdProfileError = null;
                    InvalidateAmdLive();
                    Console.WriteLine($"[amd-profile] {AmdModeLabel(mode)}：{(wanted?.Summary() ?? "默认标记 0/0/0，交回固件")}");
                }
                else _amdProfileRetryAt = Environment.TickCount64 + 15_000;
            }
            catch (Exception ex)
            {
                _amdProfileError = ex.Message;
                _amdProfileRetryAt = Environment.TickCount64 + 15_000;
                Console.Error.WriteLine($"[amd-profile] {AmdModeLabel(mode)} 同步失败：{ex.Message}（15 秒后重试）");
            }
        }
    }

    private (byte Apmd, byte Nspl, byte Nspt, byte Nfpt) ReadAmdEc(byte modeApmd)
    {
        Exception? last = null;
        for (int i = 0; i < 3; i++)
        {
            try
            {
                var e = EcRamPort.ReadDp118Power();
                if (e.Apmd != modeApmd) throw new InvalidOperationException("性能档正在切换。");
                return e;
            }
            catch (Exception ex) { last = ex; Thread.Sleep(100); }
        }
        throw new IOException("EC 读取失败：" + last?.Message);
    }

    private DragonRangePpt ReadAmdPm() => AmdDragonRangePower.ReadLimits().Limits
        ?? throw new IOException("SMU PM 表读取失败。");

    private static byte AmdModeApmd(string mode) => mode switch { "beast" => 0, "game" => 1, "office" => 2, _ => 255 };

    private bool ApplyAmdProfileCore(string mode, Dp118ModeProfile? profile)
    {
        byte apmd = AmdModeApmd(mode);
        var ec = ReadAmdEc(apmd);
        var pm = ReadAmdPm();
        if (profile is null) return ReleaseAmdOverrides(apmd, ec, pm);

        int curSlow = (int)Math.Round(pm.Slow), curFast = (int)Math.Round(pm.Fast);
        var writes = new List<(Dp118EcPowerField Field, int Watts)>();
        bool changeS = ec.Nspt != profile.SpptW, changeF = ec.Nfpt != profile.FpptW;
        if (changeS && changeF)
        {
            if (profile.SpptW > curFast)
            {
                writes.Add((Dp118EcPowerField.Nfpt, profile.FpptW));
                writes.Add((Dp118EcPowerField.Nspt, profile.SpptW));
            }
            else
            {
                writes.Add((Dp118EcPowerField.Nspt, profile.SpptW));
                writes.Add((Dp118EcPowerField.Nfpt, profile.FpptW));
            }
        }
        else if (changeS) writes.Add((Dp118EcPowerField.Nspt, profile.SpptW));
        else if (changeF) writes.Add((Dp118EcPowerField.Nfpt, profile.FpptW));
        if (ec.Nspl != profile.SplW) writes.Add((Dp118EcPowerField.Nspl, profile.SplW));

        foreach (var write in writes)
        {
            var rb = EcRamPort.WriteDp118PptByte(write.Field, write.Watts);
            if (rb.Apmd != apmd) return false;
            Console.WriteLine($"[amd-profile] WRITE {write.Field}={write.Watts} W readback {rb}");
        }
        for (int i = 0; i < 50; i++)
        {
            var live = AmdDragonRangePower.ReadLimits().Limits;
            if (live is { } x && Math.Abs(x.Stapm - profile.SplW) < 0.01
                && Math.Abs(x.Slow - profile.SpptW) < 0.05 && Math.Abs(x.Fast - profile.FpptW) < 0.05)
                return true;
            Thread.Sleep(100);
        }
        throw new TimeoutException($"SMU 未在 5 秒内跟随本档配置 {profile.Summary()}。");
    }

    private bool ReleaseAmdOverrides(byte apmd, (byte Apmd, byte Nspl, byte Nspt, byte Nfpt) ec, DragonRangePpt before)
    {
        if (ec.Nspl == 0 && ec.Nspt == 0 && ec.Nfpt == 0) return true;
        // 实测顺序：先释放 Fast 到本档默认，再释放 Slow，最后释放 STAPM；避免 Slow > Fast。
        if (ec.Nfpt != 0)
        {
            var rb = EcRamPort.WriteDp118PptByte(Dp118EcPowerField.Nfpt, 0);
            if (rb.Apmd != apmd || rb.Nfpt != 0) return false;
            bool released = false;
            for (int i = 0; i < 30 && !released; i++)
            {
                Thread.Sleep(100);
                var live = AmdDragonRangePower.ReadLimits().Limits;
                released = live is { } x && x.Fast >= 15 && x.Fast <= 300 && x.Slow <= x.Fast + 0.01f;
            }
            if (!released) throw new TimeoutException("释放 fPPT 后 SMU Fast 未回到固件默认。");
        }
        if (ec.Nspt != 0)
        {
            var rb = EcRamPort.WriteDp118PptByte(Dp118EcPowerField.Nspt, 0);
            if (rb.Apmd != apmd || rb.Nspt != 0) return false;
            bool released = false;
            for (int i = 0; i < 30 && !released; i++)
            {
                Thread.Sleep(100);
                var live = AmdDragonRangePower.ReadLimits().Limits;
                released = live is { } x && x.Slow >= 15 && x.Slow <= 300 && x.Slow <= x.Fast + 0.01f;
            }
            if (!released) throw new TimeoutException("释放 sPPT 后 SMU Slow 未回到固件默认。");
        }
        if (ec.Nspl != 0)
        {
            var rb = EcRamPort.WriteDp118PptByte(Dp118EcPowerField.Nspl, 0);
            if (rb.Apmd != apmd || rb.Nspl != 0) return false;
        }
        return true;
    }

    /// <summary>界面显式应用：只允许改当前档；硬件确认成功才写盘保存。</summary>
    public JsonObject SaveAndApplyAmdProfile(string mode, int spl, int sppt, int fppt, bool acknowledgeOverFppt = false)
    {
        if (!AmdPptSupported) return new JsonObject { ["ok"] = false, ["error"] = "当前不是已标定的 DP118 / 8745HX。" };
        if (!Dp118ModeProfile.Valid(spl, sppt, fppt))
            return new JsonObject { ["ok"] = false, ["error"] = "需满足 SPL/sPPT 15–95 W、fPPT 15–120 W，且 sPPT ≤ fPPT。" };
        if (Dp118ModeProfile.AboveNormalFppt(fppt) && !acknowledgeOverFppt)
            return new JsonObject { ["ok"] = false, ["error"] = "fPPT 高于常规上限 108 W，必须明确确认后才能写入。" };
        if (FanGuardState()["stuck"] is JsonValue st && st.TryGetValue<bool>(out var stuck) && stuck)
            return new JsonObject { ["ok"] = false, ["error"] = "风扇保护告警中，已暂停写入。" };
        var profile = new Dp118ModeProfile(spl, sppt, fppt);
        lock (_amdProfileGate)
        {
            try
            {
                var current = CurrentPerfKey();
                if (current != mode)
                {
                    // 编辑非当前档只保存配置，绝不把该档的值套到正在运行的档上。
                    var savedOnly = _model.Set(["cpu", "amd_profiles", mode], profile.ToJson()).Ok;
                    return new JsonObject
                    {
                        ["ok"] = savedOnly, ["saved"] = savedOnly, ["mode"] = mode, ["offline"] = true,
                        ["message"] = savedOnly
                            ? $"{AmdModeLabel(mode)}配置已保存：{profile.Summary()}。当前仍在运行{AmdModeLabel(current ?? "未知模式")}，切到{AmdModeLabel(mode)}后自动生效。"
                            : "配置写入磁盘失败。"
                    };
                }
                if (!ApplyAmdProfileCore(mode, profile))
                    return new JsonObject { ["ok"] = false, ["error"] = "写入期间性能档发生变化，未保存。" };
                var saved = _model.Set(["cpu", "amd_profiles", mode], profile.ToJson()).Ok;
                _amdAppliedMode = saved ? mode : null;
                _amdAppliedSignature = saved ? profile.ToJson().ToJsonString() : null;
                _amdProfileError = null;
                InvalidateAmdLive();
                return new JsonObject
                {
                    ["ok"] = true, ["saved"] = saved, ["mode"] = mode, ["message"] = $"已应用到{AmdModeLabel(mode)}并记住：{profile.Summary()}。"
                };
            }
            catch (Exception ex)
            {
                _amdProfileError = ex.Message;
                return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
            }
        }
    }

    /// <summary>界面显式恢复本档固件默认：写回 EC 0/0/0，确认后才删除已保存配置。</summary>
    public JsonObject ResetAmdProfile(string mode)
    {
        if (!AmdPptSupported) return new JsonObject { ["ok"] = false, ["error"] = "当前不是已标定的 DP118 / 8745HX。" };
        lock (_amdProfileGate)
        {
            try
            {
                var current = CurrentPerfKey();
                if (current != mode)
                {
                    var cleared = _model.Set(["cpu", "amd_profiles", mode], null).Ok;
                    return new JsonObject
                    {
                        ["ok"] = cleared, ["saved"] = cleared, ["mode"] = mode, ["offline"] = true,
                        ["message"] = cleared ? $"已删除{AmdModeLabel(mode)}的自定义配置，该档下次切入时跟随固件默认；当前运行的{AmdModeLabel(current ?? "未知模式")}不受影响。" : "删除配置失败。"
                    };
                }
                var ec = ReadAmdEc(AmdModeApmd(mode));
                var pm = ReadAmdPm();
                if (!ReleaseAmdOverrides(AmdModeApmd(mode), ec, pm))
                    return new JsonObject { ["ok"] = false, ["error"] = "恢复期间性能档发生变化。" };
                var saved = _model.Set(["cpu", "amd_profiles", mode], null).Ok;
                _amdAppliedMode = saved ? mode : null;
                _amdAppliedSignature = saved ? "default" : null;
                _amdProfileError = null;
                InvalidateAmdLive();
                // 写回默认标记后 EC 需要约 0.1–1 秒才把固件默认值下发到 SMU；等它反映后再回报，别把旧覆盖值当成默认值。
                for (int i = 0; i < 20; i++)
                {
                    Thread.Sleep(100);
                    var live = AmdDragonRangePower.ReadLimits().Limits;
                    if (live is { } check && (Math.Abs(check.Slow - pm.Slow) >= 0.05 || Math.Abs(check.Fast - pm.Fast) >= 0.05
                        || Math.Abs(check.Stapm - pm.Stapm) >= 0.01)) break;
                }
                var after = AmdDragonRangePower.ReadLimits().Limits;
                return new JsonObject
                {
                    ["ok"] = true, ["saved"] = saved, ["mode"] = mode,
                    ["message"] = $"已恢复{AmdModeLabel(mode)}固件默认" + (after is { } x ? $"：{x.Describe()}。" : "。")
                };
            }
            catch (Exception ex)
            {
                _amdProfileError = ex.Message;
                return new JsonObject { ["ok"] = false, ["error"] = ex.Message };
            }
        }
    }
}
