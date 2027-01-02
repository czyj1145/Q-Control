using System.Text.Json.Nodes;
using QControl.Core.FanCurve;
using QControl.Core.Model;
using QControl.Core.Safety;
using QControl.Hal.Ec;

namespace QControl.App;

/// <summary>
/// AppState 分片：**硬件防护**（策略 → 判定 → 告警 → 日志，以及写入侧的两道护栏）。
///
/// <para>
/// 这一层只做"接线"：判定逻辑在 <see cref="GuardWatch"/>（纯逻辑、可单测），
/// 写入侧的禁写名单与速率熔断在 `EcWriteShield` / `WriteStormGuard`（挂在 `EcHal` 的守卫链上）。
/// 本文件负责：把每拍快照喂进去、把新告警落进 <see cref="GuardLog"/> 与主日志、
/// 把状态给 `/api/guard`、把配置改动写回 `presets.guard`。
/// </para>
///
/// <para>
/// ⚠️ 防护**只读、不写硬件**：它不会自己去调风扇、改功耗墙、切显卡模式。
/// 唯一的"拦截"发生在 EC 写入口（不该写的命令、写得太快）—— 而且拦下来会**如实报错**，
/// 绝不静默吞掉（那正是本项目最忌讳的"假成功"）。
/// </para>
/// <para>
/// ⚠️ 采集（观察原厂 / 一键采集）期间**不判定**：那段时间的温度与转速是被我们故意
/// 造出来的（满载采样、钉住转速），判出来全是噪声，和 `FanGuard` 同一条闸门。
/// </para>
/// </summary>
public sealed partial class AppState
{
    private readonly GuardWatch _guardWatch = new();
    private readonly GuardLog _guardLog = new();
    private readonly object _guardPolicyLock = new();
    private GuardPolicy _guardPolicy = GuardPolicy.CreateDefault();
    private GuardSnapshot _guardSnap = GuardSnapshot.Empty;

    /// <summary>配置热加载的节拍（每 20 拍重新读一次 `presets.guard` ≈ 10 秒）。</summary>
    private int _guardCfgTick;

    /// <summary>托盘悬停提示的节拍与上次内容（内容没变就不发 NIM_MODIFY）。</summary>
    private int _trayTipTick;
    private string? _trayTip;

    /// <summary>当前生效的策略（界面上显示的阈值就是它）。</summary>
    public GuardPolicy GuardPolicy { get { lock (_guardPolicyLock) return _guardPolicy; } }

    /// <summary>最近一拍判定结果（`/api/guard` 与界面读它）。</summary>
    public GuardSnapshot GuardSnapshot => _guardSnap;

    /// <summary>
    /// 重新读一遍 `presets.guard` 并套到判定器 / 写入护栏上。**只动内存与配置，不碰 EC**。
    /// </summary>
    /// <param name="verbose">true = 把"配置有问题、已按 X 处理"写进日志（启动与用户改配置时用）。</param>
    public IReadOnlyList<string> ApplyGuardPolicy(bool verbose = false)
    {
        JsonObject? cfg = null;
        lock (_model.SyncRoot)
        {
            // 深拷贝：JsonObject 不是线程安全的，而配置随时可能被界面/HTTP 改
            if (_model.Presets["guard"] is JsonObject g) cfg = (JsonObject)g.DeepClone();
        }

        var p = GuardPolicy.FromJson(cfg, out var notes);

        // 禁写名单的"追加项"（内置的 0x0400 / 0x0204 永远在，配置删不掉）
        var extra = new List<string>();
        if (cfg?["ec_deny"] is JsonArray arr)
            foreach (var n in arr)
                if (n?.ToString() is { Length: > 0 } s) extra.Add(s);

        // 策略、判定器、写入护栏、禁写名单一起换；采样线程同锁判一拍，避免半新半旧
        lock (_guardPolicyLock)
        {
            _guardPolicy = p;
            _guardWatch.Policy = p;
            EcHal.ApplyStormPolicy(_ec.Storm, p);
            foreach (var note in _ec.Shield.Reload(extra)) notes.Add(note);
        }

        if (verbose)
        {
            foreach (var n in notes) Console.WriteLine(Loc.T("[guard] 配置：") + n);
            Console.WriteLine(Loc.T($"[guard] 策略已套用（总开关常开）")
                              + Loc.T($"，高温 {p.CpuWarnC:0.#}/{p.CpuCritC:0.#} ℃（CPU）")
                              + Loc.T($"，{p.GpuWarnC:0.#}/{p.GpuCritC:0.#} ℃（GPU）")
                              + Loc.T($"，写入护栏 {(p.StormEnforce ? "拦截" : "只告警")}")
                              + Loc.T($" {p.StormMaxWrites} 次 / {p.StormWindowSeconds:0} 秒"));
        }
        return notes;
    }

    /// <summary>
    /// 采样线程每拍调一次（排在 `TryFanStuckRescue` 之后 —— 那条会更新卡死判定，
    /// 这里要拿它的结论当输入）。
    /// </summary>
    private void TickGuard(JsonObject? snap)
    {
        // 配置热加载：记事本改完 ~10 秒内生效，不必重启（与风扇曲线的口径一致）
        if (++_guardCfgTick % 20 == 0)
        {
            try { ApplyGuardPolicy(); } catch { /* 配置读不出来就继续用上一份 */ }
        }

        // 采集期间不判定：那段时间的温度/转速是我们故意造出来的
        if (Observing || Adopting)
        {
            lock (_guardPolicyLock)
            {
                _guardWatch.Reset();
                _guardSnap = GuardSnapshot.Empty;
            }
            return;
        }

        // 采样线程这一侧带节流（约 5 秒一次）；GuardState 那边直接调 CheckEcDrift，
        // 不碰这个计数器（见 CheckEcDrift 的注释）。
        TickEcDriftThrottled(snap);

        var ec = snap?["ec"] as JsonObject;
        var breaker = _ec.Transport.Breaker;
        var swNow = SwSec;          // 断路器用单调钟（与 GmWmi 同源）
        var clockNow = NowSec;      // 写入护栏用墙钟（与 EcHal.RequireWrite 的 Now() 同源）

        // 快照里的温度已经被 `FillEcFromNative` 补过（DTS 优先 / GPU 回落原生），
        // 所以"还在越界"就意味着**每一路备选都不可信**。
        var cpuRaw = Num(ec?["cpu_temp"]);
        var gpuRaw = Num(ec?["gpu_temp"]);

        var sample = new GuardSample(
            CpuTempC: ValidTemp(I0(ec?["cpu_temp"])),
            GpuTempC: ValidTemp(I0(ec?["gpu_temp"])) ?? ValidTemp(Num(snap?["gpu"]?["temp"])),
            CpuRpm: I0(ec?["fan1_rpm"]),
            GpuRpm: I0(ec?["fan2_rpm"]),
            EcLinkOpen: breaker.IsOpen,
            EcLinkError: breaker.State(swNow).LastError,
            FanStuck: _fanGuardVerdict.Stuck,
            FanStuckReason: _fanGuardVerdict.Reason,
            FanStuckFan: _fanGuardVerdict.Fan,
            WritesAllowed: Current.WritesAllowed,
            Admin: _ec.IsAdmin(),
            DeniedWritesTotal: (int)Math.Min(int.MaxValue, _ec.WriteLog.Denied),
            StormTripped: _ec.Storm.Tripped(clockNow),
            StormBlocks: _ec.Storm.Blocks,
            EcDrift: _ecDriftReason,
            TempUnreadable: TempUnreadableReason(cpuRaw, gpuRaw));

        GuardSnapshot res;
        lock (_guardPolicyLock)
        {
            res = _guardWatch.Update(NowSec, sample);
            _guardSnap = res;
        }

        // 只把**这一拍新产生/升级**的告警落库与打日志 —— 每拍一条会把日志刷成一片。
        foreach (var a in res.Raised)
        {
            _guardLog.Add(a, DateTimeOffset.Now);
            // 布尔类判据（风扇卡死 / 链路断 / 写入被拒）是"看到就算"，持续 0 秒没有信息量
            var held = a.HeldSeconds >= 1 ? $"（已持续 {a.HeldSeconds:0} 秒）" : "";
            Console.WriteLine($"[guard] {GuardSeverityText.Chinese(a.Severity)}：{a.Title} —— {a.Detail}{held}");
        }

        foreach (var code in res.Cleared)
            Console.WriteLine(Loc.T($"[guard] 恢复：{GuardCodes.Title(code)}"));

        // 托盘悬停提示：约 5 拍一次、内容变了才发 NIM_MODIFY（悬停才可见，不抢用户的注意力）。
        // 采集期间走上面的提前返回 —— 那段时间的温度与转速是我们故意造出来的，不往上摆。
        if (++_trayTipTick % 5 == 0)
        {
            var tip = Tray.TrayTip.Build(sample.CpuTempC, sample.GpuTempC,
                snap?["perf"]?["mode"]?.ToString(),
                res.Active.Select(a => a.Title).ToList());
            if (tip != _trayTip)
            {
                _trayTip = tip;
                Tray.TrayIcon.Active?.SetTip(tip);
            }
        }
    }

    /// <summary>
    /// 温度读回了**越界值**时的说明（null = 没有这种情况 / 这一拍根本没读到温度）。
    ///
    /// <para>
    /// 越界值不喂进阈值判据（见 <c>GuardWatch.Valid</c>），但不能就这么咽下去：
    /// 传感器坏了、或者机器真的烧到量程之外时，超温告警会**永远不成立**，而界面上那一行
    /// 又按"没读到"整行隐藏 —— 用户看到的是"一切正常"。所以在这里如实报一条。
    /// </para>
    /// <para>
    /// ⚠️ 只在**本机 EC 偏移可信**时才有意义：未适配机型借别人的命令表，读回垃圾是预期行为，
    /// 报出来只会变成常态噪音（那些机器上 EC 本来就整路停用，见 <c>AppState</c> 的闸门）。
    /// </para>
    /// </summary>
    private string? TempUnreadableReason(double? cpuRaw, double? gpuRaw)
    {
        if (!_device.MachineTrusted) return null;

        var bad = new List<string>(2);
        if (cpuRaw is { } c && ValidTemp(c) is null) bad.Add($"CPU 读回 {c:0.#} ℃");
        if (gpuRaw is { } g && ValidTemp(g) is null) bad.Add($"GPU 读回 {g:0.#} ℃");
        if (bad.Count == 0) return null;

        return string.Join("、", bad)
             + $"，超出可信范围（{FanCurveEngine.TempValidLo:0.#} ~ {FanCurveEngine.TempValidHi:0.#} ℃）："
             + "这一路温度当前无法用于超温判定，请以机器实际表现为准。";
    }

    /// <summary>EC 设定被外部改写的说明（null = 没有 / 已经恢复）。</summary>
    private string? _ecDriftReason;
    private int _ecDriftTick;

    /// <summary>
    /// 检测"我们写的值被别的程序改掉了"（open-revo 的 `raw_ec_diff` 在这里的对位）。
    ///
    /// <para>
    /// 只看**性能模式 APMD**：它是快照里现成的字段（零额外 EC 读），而且外部改动有明确来源 ——
    /// 原厂服务会跟着 Fn+3 把 APMD 刷一遍。判据三条缺一不可：
    /// ① 本次进程确实写成功过（<see cref="EcHal.LastPerfApmd"/> 非空，否则"对不上"无从谈起）；
    /// ② 那次写已经过去 8 秒（快照本来就滞后一两拍，太近会误判成漂移）；
    /// ③ 现在读到的值与我们要的不一样。
    /// </para>
    /// <para>
    /// ⚠️ 只报事实，不指控是谁改的：用户自己按 Fn+3 也会命中，所以级别是「提示」而不是「告警」。
    /// ⚠️ 本方法**不带节流**：采样线程（<see cref="TickGuard"/>）与 HTTP 线程
    ///    （<see cref="GuardState"/>）都会调它。节流计数只放在采样线程那一侧
    ///    （见 <see cref="TickEcDriftThrottled"/>）—— 两个线程共用一个 `int` 自增，
    ///    既非线程安全、又会让 GET 请求把计数推着走，90% 的采样拍根本到不到检测
    ///    （2026-12-06 审查 B11）。
    /// </para>
    /// </summary>
    private void CheckEcDrift(JsonObject? snap)
    {
        if (_ec.LastPerfApmd is not { } w) { _ecDriftReason = null; return; }
        if (NowSec - w.At < 8) return;

        if (Num(snap?["perf"]?["apmd"]) is not { } cur) return;
        var nowApmd = (uint)Math.Round(cur);
        if (nowApmd == w.Apmd) { _ecDriftReason = null; return; }

        _ecDriftReason = $"EC 里的性能模式从 {w.Apmd} 变成 {nowApmd}，不是本程序这次写的"
                         + "（可能是按了 Fn+3，或原厂服务在同步）";
    }

    /// <summary>
    /// 采样线程专用的节流入口（约 5 秒判一次）。计数只在这里动，单一写者，无需加锁。
    /// </summary>
    private void TickEcDriftThrottled(JsonObject? snap)
    {
        if (++_ecDriftTick % 10 != 0) return;
        CheckEcDrift(snap);
    }

    /// <summary>断路器/熔断器用的单调时钟（秒）。</summary>
    private static double SwSec => System.Diagnostics.Stopwatch.GetTimestamp()
                                   / (double)System.Diagnostics.Stopwatch.Frequency;

    // ================================================================ 接口

    /// <summary>
    /// `GET /api/guard` —— **防护能力检测 + 当前状态 + 策略 + 告警 + 统计**。
    ///
    /// <para>
    /// `capabilities` 里的每一项都说清楚"这台机器上它能不能用、为什么"：
    /// 机型没标定 / 非管理员 / 没有转速传感器时，界面据此整块说明而不是画一个假绿点。
    /// </para>
    /// </summary>
    public JsonObject GuardState()
    {
        var snap = _cache;                          // 采样线程刷出来的那一帧（只读）
        CheckEcDrift(snap);

        var ec = snap?["ec"] as JsonObject;
        var breaker = _ec.Transport.Breaker;
        var swNow = SwSec;          // 断路器用单调钟（与 GmWmi 同源）
        var clockNow = NowSec;      // 写入护栏用墙钟（与 EcHal.RequireWrite 的 Now() 同源）

        var cpuTemp = ValidTemp(I0(ec?["cpu_temp"]));
        var gpuTemp = ValidTemp(I0(ec?["gpu_temp"])) ?? ValidTemp(Num(snap?["gpu"]?["temp"]));
        // 三路都算：三风扇机型冷机时可能只有 SYS 那路有转速，漏掉它会把
        // 「可读转速」误报成不可用（风扇卡死判据其实一直在跑）。
        var hasTacho = I0(ec?["fan1_rpm"]) is not null || I0(ec?["fan2_rpm"]) is not null
                       || I0(ec?["fan3_rpm"]) is not null;

        var capabilities = new JsonObject
        {
            ["thermal"] = Capability(cpuTemp is not null || gpuTemp is not null,
                cpuTemp is not null || gpuTemp is not null
                    ? $"可读温度（CPU {Fmt(cpuTemp)} / GPU {Fmt(gpuTemp)}）"
                    : "这台机型没有标定温度偏移，温度判据不生效"),

            ["tacho"] = Capability(hasTacho,
                hasTacho ? "可读风扇转速" : "EC 读不到转速（风扇卡死判据不生效）"),

            ["ec_link"] = Capability(_ecAvailable != false,
                breaker.IsOpen
                    ? breaker.BlockMessage(swNow)
                    // 让给原厂 ≠ 链路正常：此刻我们一条命令都不发，说"正常"是假话。
                    // 但也不是故障（断路器没断），所以 available 仍为 true，只说清状态。
                    : _ecBlock is not null
                        ? "EC 通道已让给原厂控制中心（本程序暂停全部 EC 通信）"
                        : "EC 链路正常"),

            ["write_guard"] = Capability(Current.WritesAllowed && _ec.IsAdmin(),
                _ecBlock is not null ? "已暂停：原厂控制中心占用 EC 通道"
                : !_ec.IsAdmin() ? "非管理员：写命令会被拒（属预期行为，不计入告警）"
                : !Current.WritesAllowed ? $"机型不允许写：{Current.DenyHint()}"
                : "可写（守卫链：名单 → 开关 → 权限 → arm → 速率）"),

            // 这两项是纯软件护栏，任何机型都有
            ["write_shield"] = Capability(true,
                "禁写名单：" + string.Join(" / ", _ec.Shield.All.Select(CmdTable.Hex))),

            ["write_rate"] = Capability(true,
                $"{_guardPolicy.StormMaxWrites} 次 / {_guardPolicy.StormWindowSeconds:0} 秒"
                + (_guardPolicy.StormEnforce ? "，超限拦截" : "，超限只告警")),
        };

        var active = new JsonArray();
        foreach (var a in _guardSnap.Active)
            active.Add(new JsonObject
            {
                ["code"] = a.Code,
                ["severity"] = GuardSeverityText.Key(a.Severity),
                ["title"] = a.Title,
                ["detail"] = a.Detail,
                ["held_s"] = Math.Round(a.HeldSeconds, 1),
            });

        return new JsonObject
        {
            ["ok"] = true,
            // 只读真值，恒 true：旧客户端仍读这个字段，但它已经不是开关了
            ["enabled"] = _guardPolicy.Enabled,
            // ok / warn / critical —— 界面右上角那颗点用它
            ["level"] = _guardSnap.Highest is { } h ? GuardSeverityText.Key(h) : "ok",
            ["capabilities"] = capabilities,
            ["policy"] = _guardPolicy.ToJson(),
            ["active"] = active,
            ["alerts"] = _guardLog.ToJson(),
            ["ec"] = new JsonObject
            {
                ["link_open"] = breaker.IsOpen,
                ["fails"] = breaker.Fails,
                ["opens"] = breaker.Opens,
                ["retry_in_s"] = breaker.RetryIn(swNow),
                ["last_error"] = breaker.State(swNow).LastError,
            },
            ["fan_safety"] = FanSafetyState(),
            ["write"] = new JsonObject
            {
                ["allowed"] = Current.WritesAllowed,
                ["admin"] = _ec.IsAdmin(),
                ["duty_taken"] = _ec.DutyApplied is not null,
                ["storm_tripped"] = _ec.Storm.Tripped(clockNow),
                ["storm_blocks"] = _ec.Storm.Blocks,
                ["storm_retry_in_s"] = _ec.Storm.RetryIn(clockNow),
                ["in_window"] = _ec.Storm.CountInWindow(clockNow),
                ["denied_total"] = _ec.WriteLog.Denied,
                ["denied_subs"] = new JsonArray(_ec.Shield.All.Select(s => (JsonNode?)CmdTable.Hex(s)).ToArray()),
            },
            ["recovery"] = new JsonObject
            {
                // MSR 两阶段提交：pending = 有一笔写入还在等"稳定 60 秒"的确认
                ["cpu_pending"] = QControl.Hal.Msr.CpuPowerBoot.Pending,
                ["cpu_commit_in_s"] = QControl.Hal.Msr.CpuPowerBoot.CommitInSeconds,
                // 上次开机回退掉的那一份（历史事件，不进 active 列表）
                ["cpu_rollback"] = _cpuRollback is { } rb ? new JsonObject
                {
                    ["abandoned"] = rb.Abandoned.ToJson(),
                    ["restored"] = rb.Restored.ToJson(),
                } : null,
                // 跨重启保留的回退记录（内存那份只覆盖本次进程）
                ["last_rollback"] = QControl.Hal.Msr.CpuPowerBoot.RollbackHistory,
                // 显卡模式：待验证的切换 + 上次结论（重启后才判得出来）
                ["gfx"] = new JsonObject
                {
                    ["pending"] = _gfxSwitch?.Pending is { } p ? new JsonObject
                    {
                        ["mode"] = p.Mode,
                        ["from"] = p.From,
                        ["at"] = p.At,
                    } : null,
                    ["last"] = _gfxSwitch?.Last is { } l ? new JsonObject
                    {
                        ["ok"] = l.Applied,
                        ["requested"] = l.Requested,
                        ["current"] = l.Current,
                        ["at"] = l.At,
                    } : null,
                },
            },
            // 采样心跳：快照里的 ts 是 UTC 秒（与 /api/status 同源），这里换算成"多少秒前"
            ["watchdog"] = new JsonObject
            {
                ["frame_age_s"] = snap?["ts"] is JsonValue tv && tv.TryGetValue<double>(out var ts)
                    ? Math.Round(Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0 - ts), 1)
                    : null,
                ["slow_threshold_s"] = SlowTickMs / 1000,
            },
            ["stats"] = new JsonObject
            {
                ["alerts_total"] = _guardLog.Total,
                ["active"] = _guardSnap.Active.Count,
                ["unacked"] = _guardLog.Unacked,
            },
        };
    }

    /// <summary>
    /// 改防护策略（`POST /api/guard/config`）。**只写配置，不碰硬件**。
    ///
    /// <para>
    /// 总开关固定开启：`enabled` 不在可写白名单里，传进来只会进 `ignored`。
    /// 放开写入拦截（`write_enforce=false`）**需要管理员** —— 那道护栏不该由普通调用者拆掉；
    /// 收紧（调低阈值、开拦截）不需要权限。
    /// </para>
    /// </summary>
    public JsonObject SetGuardConfig(JsonObject body)
    {
        var relax = body["write_enforce"] is { } we && !Truthy(we);

        if (relax && !_ec.IsAdmin())
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "放开写入拦截需要管理员权限（防护总开关常开，写入护栏不能由普通调用者拆掉）",
            };
        }

        // 只认白名单里的键：别的键一律不写进配置（避免把 typo 变成"看起来配了、其实没生效"）
        var allowed = new HashSet<string>(StringComparer.Ordinal)
        {
            "cpu_warn_c", "cpu_crit_c", "gpu_warn_c", "gpu_crit_c",
            "warn_s", "crit_s", "clear_s", "hysteresis_c", "reraise_s",
            "denied_count", "denied_window_s",
            "write_max", "write_window_s", "write_cooldown_s", "write_enforce",
            "ec_deny",
        };

        var patch = new JsonObject();
        var ignored = new JsonArray();
        foreach (var (k, v) in body)
        {
            if (!allowed.Contains(k)) { ignored.Add(k); continue; }
            patch[k] = v?.DeepClone();
        }
        if (patch.Count == 0)
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = body.ContainsKey("enabled")
                    ? "防护总开关固定开启，不可关闭（enabled 已忽略）"
                    : "没有可写的键（见 GET /api/guard 的 policy 段）",
            };

        var set = _model.Set(["guard"], patch);
        if (!set.Ok)
            return new JsonObject { ["ok"] = false, ["error"] = set.Error };

        var notes = new List<string>();
        if (body.ContainsKey("enabled"))
            notes.Add("防护总开关固定开启，enabled 已忽略（这一项不用再传）");
        notes.AddRange(ApplyGuardPolicy(verbose: true));

        return new JsonObject
        {
            ["ok"] = true,
            ["policy"] = _guardPolicy.ToJson(),
            ["notes"] = new JsonArray(notes.Select(n => (JsonNode?)n).ToArray()),
            ["ignored"] = ignored,
            ["denied_subs"] = new JsonArray(_ec.Shield.All.Select(s => (JsonNode?)CmdTable.Hex(s)).ToArray()),
        };
    }

    /// <summary>
    /// 标记告警已读（`POST /api/guard/ack`）。<c>code</c> 缺省 = 全部。
    /// 只改内存里的已读位，不删记录、不碰配置。
    /// </summary>
    public JsonObject AckGuardAlerts(string? code)
    {
        var n = _guardLog.Acknowledge(code);
        return new JsonObject
        {
            ["ok"] = true,
            ["acked"] = n,
            ["unacked"] = _guardLog.Unacked,
            ["code"] = string.IsNullOrWhiteSpace(code) ? null : code,
        };
    }

    private static JsonObject Capability(bool available, string detail) => new()
    {
        ["available"] = available,
        ["detail"] = detail,
    };

    private static string Fmt(double? v) => v is { } x ? $"{x:0.#} ℃" : "--";
}
