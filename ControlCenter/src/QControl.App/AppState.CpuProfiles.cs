using System.Text.Json.Nodes;
using QControl.Core.Power;
using QControl.Hal.Sensors;

namespace QControl.App;

/// <summary>
/// AppState 分片：**按性能模式分别记忆 CPU 调校配置**（功耗墙 + 六路欠压）。
///
/// 为什么（2026-11-28 用户要求「每个系统模式的配置也不同」）：
/// 办公要静、游戏要稳、狂暴要猛 —— 一套墙套三档必然有两档别扭。配置落在
/// `presets.perf.modes[档].cpu`（字段名与 `/api/power/cpu-limit` 一致，见 <see cref="CpuProfile"/>）。
///
/// 切线方式：**挂在采样那一拍上**（<see cref="WatchCpuProfile"/>），而不是只在界面的切档按钮里 ——
/// 因为档位有四条来路（性能页点卡、FN 热键、拔电自动切、原厂侧自己换），
/// 只有"读到 APMD 变了就套用"这一处能全覆盖，而且关着界面也照样生效。
///
/// 两条不能省的边界：
///   ① 该档**没配过**（`presets.perf.modes[档].cpu` 缺失）⇒ 什么都不写，跟随固件。
///   ② 失败（非管理员 / PawnIO 不在 / 固件锁定）⇒ 记一行日志、30 秒后重试，别每秒刷。
/// </summary>
public sealed partial class AppState
{
    /// <summary>已经按哪一档套过配置（null = 还没套过 ⇒ 首次读到档位就会套一次，等于开机重放）。</summary>
    private string? _cpuProfileApplied;

    /// <summary>下次允许重试的时刻（`Environment.TickCount64`）。失败一次退 30 秒。</summary>
    private long _cpuProfileRetryAt;

    /// <summary>上一次失败的原因 —— 同一条原因只打一行日志。</summary>
    private string? _cpuProfileLastError;

    /// <summary>该档的 CPU 配置（null = 没配过 ⇒ 跟随固件）。</summary>
    public CpuProfile? CpuProfileFor(string modeKey)
        => CpuProfile.Parse(_model.Get("perf", "modes", modeKey, "cpu"));

    /// <summary>
    /// 「CPU 功耗」整块状态 = MSR `0x610` 的真值（<see cref="PowerPlans.CpuLimitState"/>）
    /// **+ 本档 BIOS/DPTF 动态 PL1**（`dptf_pl1_w`）。
    ///
    /// 为什么要多这一项（2026-11-29 用户实测）：原厂切系统模式改的是 BIOS/DPTF 那一份
    /// （HWiNFO 的「PL1 功耗限制（**动态**）」，本机 35 / 55 / 110 W），**不写 MSR**；
    /// CPU 取两者中更严的一份。所以办公档把 MSR 拖到 110 时界面显示 110、实际仍被压到 35 ——
    /// 不把这一份带出来，就成了"写着能跑 110"的假状态。
    ///
    /// ⚠️ `dptf_pl1_w` 只给**实时读 MCHBAR 拿到的**（IntelMCHBAR 模块，offset 0x59A0）；
    ///    读不到就是 null，界面**什么都不标**。档案里的 `power.dptf_pl1_by_mode[本档]`
    ///    只作为 `dptf_pl1_ref_w` 参考值带出去 —— 那一份是作者某时某刻的读数，DPTF 会随温度再压。
    /// </summary>
    public JsonObject CpuLimitState()
    {
        var o = PowerPlans.CpuLimitState();
        var mode = Str((_cache?["perf"] as JsonObject)?["mode"]);

        // 只认**实时读 MCHBAR 那份**（BIOS/DPTF 维护的 PL，原厂切档改的就是它）。
        // 档案里的实测值单独作为 `dptf_pl1_ref_w` 带出去，**界面不拿它当"实际上限"**：
        // 那份是作者某时某刻的读数，DPTF 会随温度再压（实测 office 档读到过 30 W，档案记的是 35 W）——
        // 拿档案值标"实际 XX W"就是显示错的（本项目最忌讳）。
        // 使能位为 0 的那份同样不能当上限（与 MSR 那条"未启用"同一口径）。
        var live = QControl.Hal.Msr.MchBarPowerLimit.Read();
        PkgPowerLimitState? liveOn = live is { Pl1Enabled: true } l ? l : null;

        o["dptf_pl1_w"] = liveOn?.Pl1Watts;
        // "mmio" = 实时读到；null = 这一拍没读到（界面不标）。
        o["dptf_source"] = liveOn is not null ? "mmio" : null;
        // 档案里的作者实测值，仅作参考/诊断（不参与界面判定）。
        o["dptf_pl1_ref_w"] = mode is null ? null : Current.DptfPl1For(mode);
        // MMIO 的 PL2 只作诊断（原厂切档不动它，恒 157）。
        o["mmio_pl2_w"] = live?.Pl2Watts;
        return o;
    }

    /// <summary>
    /// 存该档的 CPU 配置并落盘；`null` = 清掉这条（回到"跟随固件"）。
    /// 落盘失败要回 false —— 界面据此说"没存上"，不能回个 ok 让用户以为下次切档还在。
    /// </summary>
    public bool SaveCpuProfile(string modeKey, CpuProfile? profile)
    {
        var r = _model.Set(["perf", "modes", modeKey, "cpu"],
            profile is null ? null : profile.ToJson());
        if (!r.Ok) return false;

        // 界面在保存的同时已经把这套值写进 MSR 了 ⇒ 记成"这一档已套用"，
        // 免得采样那一拍又照着刚存的配置重写一遍（多写一次没有意义）。
        _cpuProfileApplied = modeKey;
        _cpuProfileLastError = null;
        return true;
    }

    /// <summary>
    /// 采样每拍调一次：当前档位与"已套用的档"不同就按该档配置重放一遍。
    ///
    /// ⚠️ 只在**档位变化**时动手（外加开机首次读到档位那一次），不是每拍都写 MSR ——
    ///    MSR 是易失的，但也没易失到每秒都要重放；睡眠唤醒的重放由 `CpuPowerBoot` 管。
    /// </summary>
    private void WatchCpuProfile(string? modeKey)
    {
        if (modeKey is null || modeKey == _cpuProfileApplied) return;
        if (Environment.TickCount64 < _cpuProfileRetryAt) return;

        var profile = CpuProfileFor(modeKey);
        var fromFirmware = false;
        if (profile is null)
        {
            // 该档没配过 ⇒ 交回**固件墙**（机器级一对，与档位无关；见 CpuFirmwarePl 的注释）。
            //
            // ⚠️ 以前这里按"该档原厂墙"写回（先是硬编码表，后搬进机型档案）。2026-11-29 真机标定：
            //    让原厂软件自己切三档，0x610 全程不变 ⇒ 固件根本没有"每档一对墙"，那三对数是
            //    各档实测功耗。所以现在只用**机器级**的那一对。
            // ⚠️ 不知道固件墙（档案没记 + 还没观测到）⇒ **一个字节都不写**，只记一行：
            //    宁可让这一档沿用上一档的墙，也不拿猜出来的瓦数往 MSR 里写。
            if (FirmwarePl() is not { } fw)
            {
                _cpuProfileApplied = modeKey;
                Console.WriteLine($"[perf] 切到「{ModeLabelOf(modeKey)}」：该档没配过，"
                                  + "本机也还没有固件墙的观测 ⇒ 功耗墙与六路欠压保持当前值（不猜）");
                return;
            }

            profile = new CpuProfile(fw.Pl1, fw.Pl2, 0, 0, 0, 0, 0, 0);
            fromFirmware = true;
        }

        var r = PowerPlans.SetCpuLimit(profile.Pl1W, profile.Pl2W,
            profile.CoreMv, profile.CacheMv, profile.GtMv, profile.GtUnsliceMv,
            profile.SaMv, profile.ECacheMv);

        var ok = r["ok"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<bool>(out var b) && b;
        if (ok)
        {
            _cpuProfileApplied = modeKey;
            _cpuProfileLastError = null;
            Console.WriteLine(fromFirmware
                ? $"[perf] 切到「{ModeLabelOf(modeKey)}」：该档没配过，按固件墙交回 {profile.Summary()}"
                : $"[perf] 已按「{ModeLabelOf(modeKey)}」的配置重放 CPU 调校：{profile.Summary()}");
            return;
        }

        var why = r["error"] is System.Text.Json.Nodes.JsonValue ev && ev.TryGetValue<string>(out var s)
            ? s
            : r.ToJsonString();

        _cpuProfileRetryAt = Environment.TickCount64 + 30_000;
        if (why != _cpuProfileLastError)
        {
            _cpuProfileLastError = why;
            Console.Error.WriteLine($"[perf] 按「{ModeLabelOf(modeKey)}」的配置重放 CPU 调校失败：{why}"
                                    + "（30 秒后再试；界面上的值仍是从 MSR 读回来的真值）");
        }
    }
}
