using System.Text.Json.Nodes;
using QControl.Core.Power;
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
/// 存储：`presets.cpu = { active: "c1", profiles: { c1: {...}, c2: {...}, c3: {...} } }`
///   （字段名与 `/api/power/cpu-limit` 一字不差，见 <see cref="CpuProfile"/>）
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

    /// <summary>下次允许重试的时刻（`Environment.TickCount64`）。失败一次退 30 秒。</summary>
    private long _cpuRetryAt;

    /// <summary>上一次失败的原因 —— 同一条原因只打一行日志。</summary>
    private string? _cpuLastError;

    /// <summary>
    /// ThrottleStop 是否在跑 —— **只用于界面禁用**（它在写 MSR，我们写进去会被它改回）。
    /// 不参与写入决策：真写了仍按"写后读回"照实报错，不靠猜是谁改的（2026-11-29 定的口径）。
    /// 每 2 秒缓存一次，别在采样拍上反复扫进程表。
    /// </summary>
    public bool TsRunning
    {
        get
        {
            var now = DateTime.UtcNow;
            if ((now - _tsCheckedAt).TotalSeconds < 2) return _tsRunning;
            _tsCheckedAt = now;
            try
            {
                _tsRunning = System.Diagnostics.Process.GetProcessesByName("ThrottleStop").Length > 0;
            }
            catch { _tsRunning = false; }
            return _tsRunning;
        }
    }

    private static DateTime _tsCheckedAt;
    private static bool _tsRunning;

    /// <summary>
    /// CPU 配置总开关（默认开）。关掉后**不再按配置写 MSR**，并交回固件那对墙 + 欠压归零。
    /// ⚠️ 关掉不是"什么都不管"：采样线程看到 disabled 就直接返回，不会偷偷又写回配置。
    /// </summary>
    public bool CpuConfigEnabled
        => _model.Get("cpu", "enabled") is not JsonValue v || !v.TryGetValue<bool>(out var b) || b;

    /// <summary>切总开关：开 = 立刻套用当前那套；关 = 交回固件墙 + 欠压归零。返回最新状态。</summary>
    public JsonObject SetCpuConfigEnabled(bool enabled)
    {
        _model.Set(["cpu", "enabled"], JsonValue.Create(enabled));

        if (enabled)
        {
            ApplyActiveCpuConfig(force: true);
        }
        else
        {
            // 交回固件：机器级墙来自档案或开机观测；没有就只归零电压，不猜墙。
            var fw = FirmwarePl();
            if (fw is { } w)
                PowerPlans.SetCpuLimit(w.Pl1, w.Pl2, 0, 0, 0, 0, 0, 0);
            else
                PowerPlans.SetCpuLimit(null, null, 0, 0, 0, 0, 0, 0);

            lock (_cpuGate)
            {
                _cpuApplied = null;      // 下次再开时强制重放
                _cpuLastError = null;
            }
            Console.WriteLine(fw is { } done
                ? $"[cpu] 总开关已关：交回固件墙 {done.Pl1} / {done.Pl2} W，欠压归零"
                : "[cpu] 总开关已关：欠压归零（没有固件墙记录，墙保持当前值）");
        }
        return CpuLimitState();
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
    /// 该套的**初始值**：c1 / c2 / c3 取机型档案里三档的实测 PL1（35 / 55 / 110，
    /// 对应 office / game / beast 那份 `power.dptf_pl1_by_mode`），PL2 取机器级固件墙。
    /// 没有档案实测值就退回固件墙（三套会一样）；都没有 ⇒ null（不猜）。
    ///
    /// ⚠️ 三套与档位**只是"初始值"同源**，之后互不相干：切模式不会改动它们。
    /// </summary>
    public CpuProfile? InitialCpuConfig(string key)
    {
        var index = Array.IndexOf(CpuConfigKeys, key);
        var mode = index switch { 0 => "office", 1 => "game", 2 => "beast", _ => null };
        var fw = FirmwarePl();

        if (mode is not null && Current.DptfPl1For(mode) is { } pl1)
            return new CpuProfile(pl1, fw?.Pl2, 0, 0, 0, 0, 0, 0);
        return fw is { } w ? new CpuProfile(w.Pl1, w.Pl2, 0, 0, 0, 0, 0, 0) : null;
    }

    /// <summary>
    /// 一次性迁移（2026-11-29）：把旧的按档配置 `perf.modes.{office,game,beast}.cpu`
    /// 搬成 c1 / c2 / c3，`active` 取当前系统模式对应的那套；搬完删掉旧键，
    /// 免得以后出现"两套配置各说各话"。
    /// ⚠️ 幂等：`presets.cpu` 已经存在就直接返回，不动任何东西。
    /// </summary>
    public void MigrateLegacyCpuProfiles(string? currentMode)
    {
        if (_model.Get("cpu") is JsonObject) return;

        var pairs = new[] { ("c1", "office"), ("c2", "game"), ("c3", "beast") };
        var profiles = new JsonObject();
        var moved = 0;
        foreach (var (key, mode) in pairs)
        {
            if (_model.Get("perf", "modes", mode, "cpu") is not JsonObject old || old.Count == 0) continue;
            profiles[key] = old.DeepClone();
            moved++;
        }

        var active = currentMode switch
        {
            "game" => "c2",
            "beast" => "c3",
            _ => "c1",
        };

        // ⚠️ **不能**用 `Set(["cpu"], {...})`：那条路径要过 `PresetDefaults` 的节白名单，
        //    "cpu" 不在里面 ⇒ 直接失败（2026-11-29 踩过：迁移静默什么都没写、还先把旧键删了）。
        //    分两步走深度路径；**写成功了才删旧键**，失败就原样留着，下次启动再试。
        if (!_model.Set(["cpu", "profiles"], profiles).Ok)
        {
            Console.Error.WriteLine("[cpu] 迁移失败：三套配置没写进去，旧配置保持原样（下次启动再试）");
            return;
        }
        _model.Set(["cpu", "active"], JsonValue.Create(active));

        // 旧键已经搬走：留着只会让人以为"这里还有一套配置"。
        foreach (var (_, mode) in pairs)
            _model.Set(["perf", "modes", mode, "cpu"], null);

        Console.WriteLine($"[cpu] 已把按档配置迁到三套 CPU 配置：搬了 {moved} 套，当前选「{CpuConfigLabel(active)}」");
    }

    /// <summary>
    /// 启动时补齐三套的初始值（**只写配置，不碰硬件**）。
    /// 空着的套按 <see cref="InitialCpuConfig"/> 填上；已经存过的一律不动 —— 用户调过的值不能被覆盖。
    /// </summary>
    public void EnsureCpuConfigs()
    {
        var active = ActiveCpuConfig;
        var filled = 0;
        foreach (var key in CpuConfigKeys)
        {
            if (CpuConfigFor(key) is not null) continue;
            if (InitialCpuConfig(key) is not { } p) continue;
            if (!_model.Set(["cpu", "profiles", key], p.ToJson()).Ok) continue;
            filled++;
            Console.WriteLine($"[cpu] 补齐「{CpuConfigLabel(key)}」的初始配置：{p.Summary()}");
        }
        if (filled > 0) Console.WriteLine($"[cpu] 本次补齐 {filled} 套；当前选「{CpuConfigLabel(active)}」");
    }

    /// <summary>
    /// 把**当前选中的那套**写进 MSR。采样线程每拍调（没换套就直接返回），
    /// HTTP 切套 / 开机重放走 `force: true`。
    /// </summary>
    public void ApplyActiveCpuConfig(bool force = false)
    {
        lock (_cpuGate)
        {
            var key = ActiveCpuConfig;
            if (!CpuConfigEnabled) return;      // 总开关关着：一个字节都不写
            if (!force && key == _cpuApplied) return;
            if (Environment.TickCount64 < _cpuRetryAt) return;

            if (CpuConfigFor(key) is not { } p)
            {
                _cpuApplied = key;
                Console.WriteLine($"[cpu] 「{CpuConfigLabel(key)}」还没配过 ⇒ 功耗墙与六路欠压保持当前值（不猜）");
                return;
            }

            var r = PowerPlans.SetCpuLimit(p.Pl1W, p.Pl2W,
                p.CoreMv, p.CacheMv, p.GtMv, p.GtUnsliceMv, p.SaMv, p.ECacheMv);

            var ok = r["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
            if (ok)
            {
                _cpuApplied = key;
                _cpuLastError = null;
                Console.WriteLine($"[cpu] 已套用「{CpuConfigLabel(key)}」：{p.Summary()}");
                return;
            }

            var why = r["error"] is JsonValue ev && ev.TryGetValue<string>(out var s)
                ? s
                : r.ToJsonString();

            _cpuRetryAt = Environment.TickCount64 + 30_000;
            if (why != _cpuLastError)
            {
                _cpuLastError = why;
                Console.Error.WriteLine($"[cpu] 套用「{CpuConfigLabel(key)}」失败：{why}"
                                        + "（30 秒后再试；界面上的值仍是从 MSR 读回来的真值）");
            }
        }
    }

    /// <summary>
    /// 换一套（界面点选）。写盘 + 立刻套用，返回最新的状态（界面直接拿去渲染）。
    /// ⚠️ 只写 MSR 的两条墙与六路欠压，**不碰 EC / 风扇 / 电源计划** —— 那些归系统模式管。
    /// </summary>
    public JsonObject SetActiveCpuConfig(string key)
    {
        if (!CpuConfigKeys.Contains(key))
            return new JsonObject { ["ok"] = false, ["error"] = "不认识的配置键" };

        _model.Set(["cpu", "active"], JsonValue.Create(key));
        ApplyActiveCpuConfig(force: true);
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
    private void WatchCpuConfig() => ApplyActiveCpuConfig();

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
        var o = PowerPlans.CpuLimitState();
        var mode = Str((_cache?["perf"] as JsonObject)?["mode"]);

        var live = QControl.Hal.Msr.MchBarPowerLimit.Read();
        PkgPowerLimitState? liveOn = live is { Pl1Enabled: true } l ? l : null;

        o["dptf_pl1_w"] = liveOn?.Pl1Watts;
        o["dptf_source"] = liveOn is not null ? "mmio" : null;
        o["cpu_enabled"] = CpuConfigEnabled;
        // TS 在跑 ⇒ 界面把 CPU 配置那几块置灰（只读不写；进程检测只用于显示，不参与写入判定）
        o["ts_running"] = TsRunning;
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
                ["saved"] = saved is not null,
                ["summary"] = shown?.Summary(),
            };
        }
        o["configs"] = cfgs;

        // 「恢复默认」用：这一套的初始值（c1/c2/c3 = 档案里的 35/55/110）。
        var init = InitialCpuConfig(active);
        o["default_pl1_w"] = init?.Pl1W;
        o["default_pl2_w"] = init?.Pl2W;
        return o;
    }
}
