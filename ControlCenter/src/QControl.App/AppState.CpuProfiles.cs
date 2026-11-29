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

    /// <summary>重放的串行锁：采样线程（档位变化）与 HTTP 切档（同步重放）都会进。</summary>
    private readonly object _cpuProfileGate = new();

    /// <summary>下次允许重试的时刻（`Environment.TickCount64`）。失败一次退 30 秒。</summary>
    private long _cpuProfileRetryAt;

    /// <summary>上一次失败的原因 —— 同一条原因只打一行日志。</summary>
    private string? _cpuProfileLastError;

    /// <summary>
    /// 启动时把三档的默认配置补齐（**只写配置，不碰硬件**）。
    ///
    /// 以前要等用户切到某档才落盘，「三档一览」里另外两档就一直标"（默认）"，
    /// 用户不切过去永远看不到那两档到底是多少。默认值本身不依赖硬件（档案实测 35/55/110），
    /// 所以放在启动时一次写完最省事。
    /// ⚠️ 开机**一个字节都不写 MSR**（CpuPowerBoot 的老规矩）：这里只动 `presets.perf.modes.*.cpu`。
    /// ⚠️ 已经配过的档一律不动 —— 用户调过的值不能被"默认值"覆盖。
    /// </summary>
    public void EnsureModeDefaults()
    {
        var live = QControl.Hal.Msr.MchBarPowerLimit.Read();
        foreach (var key in new[] { "office", "game", "beast" })
        {
            if (CpuProfileFor(key) is not null) continue;
            // 只补**档案实测过**的机型（NL5 家族）。别的机型没有这三个数，
            // 写了也只是把"固件墙"复制成三份，反而变成我们替它做了决定。
            if (!HasMeasuredDefault(key)) continue;
            if (PickDefault(live, key) is not { } p) continue;

            var r = _model.Set(["perf", "modes", key, "cpu"], p.ToJson());
            if (!r.Ok)
            {
                Console.Error.WriteLine($"[perf] 启动补齐「{ModeLabelOf(key)}」的默认配置没落盘：{r.Error}");
                return;
            }
            Console.WriteLine($"[perf] 启动补齐「{ModeLabelOf(key)}」的默认配置：{p.Summary()}");
        }
    }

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

        // 本档的"默认值"（界面「恢复默认」用它，别再拿机器级固件墙 110/157 盖掉每档的差异）。
        var def = PickDefault(live, mode);
        o["default_pl1_w"] = def?.Pl1W;
        o["default_pl2_w"] = def?.Pl2W;

        // 三档一览：不切档也能说清"另外两档是多少"（界面放在悬停里，不占布局）。
        o["modes"] = ModeOverview(live);
        return o;
    }

    /// <summary>
    /// 这台机器有没有该档的**实测值**（机型档案 `power.dptf_pl1_by_mode`）。
    /// 只有实测过的机型，我们才有资格把"每档默认值"落盘成配置 —— 别的机型不替它做决定。
    /// </summary>
    private bool HasMeasuredDefault(string modeKey) => Current.DptfPl1For(modeKey) is not null;

    /// <summary>
    /// 三档各自的 PL1/PL2：**存过配置的用配置**（`presets.perf.modes[档].cpu`），
    /// 没存过的按本档默认算（档案实测 → 实时 MCHBAR → 固件墙），并用 `saved:false` 标出来
    /// —— 那一档还没落盘，切过去时会按默认写一次并落盘。
    /// </summary>
    private JsonObject ModeOverview(PkgPowerLimitState? live)
    {
        var o = new JsonObject();
        foreach (var key in new[] { "office", "game", "beast" })
        {
            var saved = CpuProfileFor(key);
            var p = saved ?? PickDefault(live, key);
            o[key] = new JsonObject
            {
                ["pl1_w"] = p?.Pl1W,
                ["pl2_w"] = p?.Pl2W,
                ["saved"] = saved is not null,
            };
        }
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
        lock (_cpuProfileGate)
        {
            _cpuProfileApplied = modeKey;
            _cpuProfileLastError = null;
        }
        return true;
    }

    /// <summary>
    /// 这一档的**默认配置**：本档固件动态上限（MCHBAR 那份；实测办公 30 / 游戏 55 / 狂暴 110）
    /// + 它给的 PL2；读不到就退回机器级固件墙（MSR 0x610 的那一对）。
    ///
    /// 为什么拿它当默认（2026-11-29 用户要求「每个系统模式不同的配置，切档后滑块能呆在正确的地方」）：
    ///   以前"没配过"一律交回固件墙 110/157 ⇒ 三档的滑块完全一样，切档等于看不出变化。
    ///   而 30/55/110 正是这三档的真实上限（原厂切档改的就是这一份），拿它当起点既准确、
    ///   又天然各不相同 —— 用户第一次切到某档就能看到"这一档能到多少"。
    /// ⚠️ 读不到 MMIO 的机器退回固件墙（三档又会一样）—— 那是"没有信息"，不猜别的数。
    /// </summary>
    public CpuProfile? DefaultCpuProfile(string? modeKey)
        => PickDefault(QControl.Hal.Msr.MchBarPowerLimit.Read(), modeKey);

    /// <summary>
    /// 同上，但复用调用方已经读到的那一拍（状态口每 5 秒读一次，别读两遍）。
    ///
    /// 取值顺序（2026-11-29 定）：
    ///   ① 机型档案的实测值（`power.dptf_pl1_by_mode`，35 / 55 / 110）—— **稳、可预期**，
    ///      跟用户在 HWiNFO 里看到的三个数一致；
    ///   ② 实时 MMIO（档案没记的机型）；
    ///   ③ 机器级固件墙（两者都没有）。
    /// ⚠️ 为什么不让实时值当第一选择：DPTF 会随温度微调（实测办公除到过 30、游戏 45），
    ///    拿它当"这一档的默认"会让同一台机器每次初始化出不同的数。
    ///    实时值仍会用在后缀上（"· 实际 30 W"），说明"你设的 35 现在被压到 30"。
    /// </summary>
    private CpuProfile? PickDefault(PkgPowerLimitState? mmio, string? modeKey)
    {
        var fw = FirmwarePl();
        var pl2 = fw?.Pl2;
        if (pl2 is null && mmio is { Pl2Enabled: true } m2 && m2.Pl2Watts > 0) pl2 = m2.Pl2Watts;

        if (modeKey is not null && Current.DptfPl1For(modeKey) is { } byMode)
            return new CpuProfile(byMode, pl2, 0, 0, 0, 0, 0, 0);

        // ⚠️ **不拿"实时 MMIO"当默认值写 MSR**（2026-11-29 定）：
        //    0x59A0 只在本机（Raptor Lake）验过，别的平台偏移可能不同。那一份读数有合理性校验、
        //    用来在界面上标"实际 XX W"没问题；但拿它当默认值**写进 MSR** 就跨过了"不猜"的线 ——
        //    未验证机型宁可三档都跟随固件墙（等于没配过），也不写一个没实测过的数。
        return fw is { } w ? new CpuProfile(w.Pl1, w.Pl2, 0, 0, 0, 0, 0, 0) : null;
    }

    /// <summary>
    /// 按该档配置重放 CPU 调校。**没配过的档先按本档默认值写进去并落盘**（见 <see cref="DefaultCpuProfile"/>）
    /// —— 每档各有一套，切档时滑块各停各的位置。
    ///
    /// <param name="force">切档那条路用它：即使"这一档已套用"也重放（EC 刚把固件值写回来，必须压回去）。</param>
    /// 采样线程（档位变化）与 HTTP 切档（同步重放）都会调，所以整段在锁里。
    /// </summary>
    public void ApplyCpuProfile(string? modeKey, bool force = false)
    {
        if (modeKey is null) return;

        lock (_cpuProfileGate)
        {
            if (!force && modeKey == _cpuProfileApplied) return;
            if (Environment.TickCount64 < _cpuProfileRetryAt) return;

            var profile = CpuProfileFor(modeKey);
            var isDefault = false;
            if (profile is null)
            {
                profile = DefaultCpuProfile(modeKey);
                if (profile is null)
                {
                    _cpuProfileApplied = modeKey;
                    Console.WriteLine($"[perf] 切到「{ModeLabelOf(modeKey)}」：该档没配过，"
                                      + "也读不到本档固件上限 ⇒ 功耗墙与六路欠压保持当前值（不猜）");
                    return;
                }
                isDefault = true;
            }

            var r = PowerPlans.SetCpuLimit(profile.Pl1W, profile.Pl2W,
                profile.CoreMv, profile.CacheMv, profile.GtMv, profile.GtUnsliceMv,
                profile.SaMv, profile.ECacheMv);

            var ok = r["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            if (ok)
            {
                _cpuProfileApplied = modeKey;
                _cpuProfileLastError = null;

                // 默认值只写一次：存进该档配置，之后切回来就是"这一档自己的那套"。
                // ⚠️ 只对**档案实测过的机型**落盘：别的机型没有那三个数，写进去等于把
                //    "机器级固件墙"钉死成三档配置（换 BIOS 后还会留着旧值），不如不存。
                if (isDefault && HasMeasuredDefault(modeKey)) SaveDefaultProfile(modeKey, profile);

                Console.WriteLine(isDefault
                    ? $"[perf] 切到「{ModeLabelOf(modeKey)}」：按本档固件上限起了默认配置 {profile.Summary()}"
                    : $"[perf] 已按「{ModeLabelOf(modeKey)}」的配置重放 CPU 调校：{profile.Summary()}");
                return;
            }

            var why = r["error"] is JsonValue ev && ev.TryGetValue<string>(out var s)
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

    /// <summary>把默认配置记进该档（落盘失败只记一行：不影响本次生效，下次切档会再算一遍）。</summary>
    private void SaveDefaultProfile(string modeKey, CpuProfile profile)
    {
        var r = _model.Set(["perf", "modes", modeKey, "cpu"], profile.ToJson());
        if (!r.Ok)
            Console.Error.WriteLine($"[perf] 「{ModeLabelOf(modeKey)}」的默认配置没能落盘"
                                    + "（不影响本次生效，下次切档会重新算一遍）");
    }

    /// <summary>采样每拍调一次（档位变了才真正动手）。</summary>
    private void WatchCpuProfile(string? modeKey) => ApplyCpuProfile(modeKey);
}
