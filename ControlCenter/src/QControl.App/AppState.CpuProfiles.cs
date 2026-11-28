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
/// 三条不能省的边界：
///   ① 该档**没配过**（`presets.perf.modes[档].cpu` 缺失）⇒ 什么都不写，跟随固件。
///   ② ThrottleStop 在跑 ⇒ 不写（它会按自己的 profile 回写，写了也是假象），30 秒后再看。
///   ③ 失败（非管理员 / PawnIO 不在 / 固件锁定）⇒ 记一行日志、30 秒后重试，别每秒刷。
/// </summary>
public sealed partial class AppState
{
    /// <summary>已经按哪一档套过配置（null = 还没套过 ⇒ 首次读到档位就会套一次，等于开机重放）。</summary>
    private string? _cpuProfileApplied;

    /// <summary>下次允许重试的时刻（`Environment.TickCount64`）。失败一次退 30 秒。</summary>
    private long _cpuProfileRetryAt;

    /// <summary>上一次失败的原因 —— 同一条原因只打一行日志。</summary>
    private string? _cpuProfileLastError;

    /// <summary>上一次看到的 ThrottleStop 状态（null = 还没查过）。</summary>
    private bool? _tsSeen;

    /// <summary>
    /// ThrottleStop 退出后把 MSR 收回我们手里 —— 每条采样拍调一次（带缓存的前缀匹配，代价可忽略）。
    ///
    /// 为什么必须有（2026-11-28 用户报「我都退出 TS 了，PL1/PL2 还是 TS 的配置」）：
    ///   MSR 是**寄存器**，不是配置文件。TS 退出只是停掉它自己的守护线程，它最后写进去的
    ///   80/80 W 与那套欠压**原封不动留在寄存器里** —— 没有谁会自动写回去，它就一直是有效值，
    ///   直到重启 / 睡眠唤醒 / 换 EC 档位（这三条我们自己会重放）。所以"TS 退出"这件事必须
    ///   由我们察觉并接手，否则界面上就是一个没人负责的数。
    ///
    /// 收回什么（两档口径，都不猜）：
    ///   ① 该档有用户存过的配置 ⇒ 整套按配置重放（墙 + 六路电压）。
    ///   ② 该档没配过 ⇒ 整套按原厂：墙 = 该档原厂值，**六路电压归零**（用户 2026-11-28 定：
    ///      "要，电压也归零"）。原厂偏移没有可信来源，0 mV 就是"不偏移"的唯一正确表达；
    ///      留着 TS 留下的 -125 mV 等于替它继续生效，那才是没收回。
    /// </summary>
    internal void WatchTsHandover(string? modeKey)
    {
        var running = QControl.Hal.Msr.ThrottleStopGuard.IsRunning();
        var was = _tsSeen;
        _tsSeen = running;

        if (was != true || running) return;      // 只在「在跑 → 退出」那一下动手

        if (modeKey is null)
        {
            Console.WriteLine("[perf] ThrottleStop 已退出，但当前档位读不到：MSR 里仍是它留下的值"
                              + "（切一次档位就能收回）");
            return;
        }

        var profile = CpuProfileFor(modeKey);
        var stock = CpuPowerLimit.Stock(modeKey);

        System.Text.Json.Nodes.JsonObject? r = null;
        var plOnly = false;                      // 只收回了墙、电压没写成（下面会解释）

        if (profile is not null)
        {
            r = PowerPlans.SetCpuLimit(profile.Pl1W, profile.Pl2W,
                profile.CoreMv, profile.CacheMv, profile.GtMv, profile.GtUnsliceMv,
                profile.SaMv, profile.ECacheMv);
        }
        else if (stock is { } s)
        {
            r = PowerPlans.SetCpuLimit(s.Pl1, s.Pl2, 0, 0, 0, 0, 0, 0);

            // ⚠️ 固件开着 Undervolt Protection 时电压写会被"接受但不生效"，
            //    `SetCpuLimit` 一比读回就提前返回 ⇒ **墙也跟着没写**。而墙才是用户最主要的诉求，
            //    所以退一步只写墙，并在日志里说清电压没归零。
            if (!SetOk(r))
            {
                var wallOnly = PowerPlans.SetCpuLimit(s.Pl1, s.Pl2);
                if (SetOk(wallOnly))
                {
                    r = wallOnly;
                    plOnly = true;
                }
            }
        }

        if (r is null)
        {
            Console.WriteLine("[perf] ThrottleStop 已退出，但这一档既没有配置也认不出原厂墙：MSR 没动");
            return;
        }

        if (!SetOk(r))
        {
            var why = r["error"] is System.Text.Json.Nodes.JsonValue ev && ev.TryGetValue<string>(out var e)
                ? e
                : r.ToJsonString();
            Console.WriteLine($"[perf] ThrottleStop 已退出，收回 MSR 失败：{why}（切一次档位会重试）");
            return;
        }

        // 记成"这一档已套用"，免得紧跟着的 WatchCpuProfile 又按"没配过的档"重写一遍
        _cpuProfileApplied = modeKey;
        _cpuProfileLastError = null;

        Console.WriteLine(profile is not null
            ? $"[perf] ThrottleStop 已退出：按「{ModeLabelOf(modeKey)}」的配置收回 MSR —— {profile.Summary()}"
            : $"[perf] ThrottleStop 已退出：该档没有自定义配置，按原厂值收回 ——"
              + $" 功耗墙 {stock!.Value.Pl1} / {stock.Value.Pl2} W、六路电压归零"
              + (plOnly ? "（电压那一步被固件拦下，先收回了墙；想看原因就切一次档位再看日志）" : ""));
    }

    /// <summary>`SetCpuLimit` 的回包是不是 `ok:true`。</summary>
    private static bool SetOk(System.Text.Json.Nodes.JsonObject? r)
        => r?["ok"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>该档的 CPU 配置（null = 没配过 ⇒ 跟随固件）。</summary>
    public CpuProfile? CpuProfileFor(string modeKey)
        => CpuProfile.Parse(_model.Get("perf", "modes", modeKey, "cpu"));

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
        var fromStock = false;
        if (profile is null)
        {
            // 该档没配过 ⇒ 按它的**原厂值**写一次（墙 = 原厂 35/55/110 + 157，电压不偏移），
            // 但**不**存进配置（配置里只留用户点过「应用」的那些档）。
            //
            // ⚠️ 不能"什么都不写"（2026-11-28 用户：「切其他的还是狂暴模式的配置」）：
            //    固件切档**不会**改 MSR 0x610 / 0x150 —— 实测切到办公档，MSR 里还是上一档的
            //    110 W 与那套欠压。不写就等于"办公档继续用狂暴的配置"。
            var stock = CpuPowerLimit.Stock(modeKey);
            if (stock is null)
            {
                _cpuProfileApplied = modeKey;   // 连档位都认不出：不动手，别猜
                return;
            }
            profile = new CpuProfile(stock.Value.Pl1, stock.Value.Pl2, 0, 0, 0, 0, 0, 0);
            fromStock = true;
        }

        var r = PowerPlans.SetCpuLimit(profile.Pl1W, profile.Pl2W,
            profile.CoreMv, profile.CacheMv, profile.GtMv, profile.GtUnsliceMv,
            profile.SaMv, profile.ECacheMv);

        var ok = r["ok"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<bool>(out var b) && b;
        if (ok)
        {
            _cpuProfileApplied = modeKey;
            _cpuProfileLastError = null;
            Console.WriteLine(fromStock
                ? $"[perf] 切到「{ModeLabelOf(modeKey)}」：该档没有自定义配置，按原厂值写回 {profile.Summary()}"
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
