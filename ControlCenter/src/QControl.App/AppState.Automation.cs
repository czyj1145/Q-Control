using System.Globalization;
using System.Text.Json.Nodes;
using QControl.Core.Automation;
using QControl.Core.Localization;
using QControl.Hal.Msr;
using QControl.Hal.Sys;

namespace QControl.App;

/// <summary>
/// 自定义自动化：规则存 <c>presets.perf.automation</c>，在采样拍（每两拍）评估一次。
/// 条件支持电源形态、电池电量区间、CPU/GPU 温度持续超阈值与进程名单。
/// 动作只复用既有安全通道：
///   · 性能模式 → <see cref="SwitchModeForAuto"/>（四道门 + arm + 读回；切模式会按
///     「跟随性能模式」联动 Windows 电源计划，所以显式 power_plan 排在它后面覆盖）；
///   · 亮度 → <see cref="ScreenBrightness.Set"/>（WMI + 回读）；
///   · CPU 配置 → <see cref="SetActiveCpuConfig"/>（总开关关着时只改选择、不写 MSR；
///     TS / XTU 接管时由下层拒绝并如实报错）；
///   · 电源计划 → <c>PowerPlans.SetActive</c>（powercfg /setactive，看退出码）；
///   · 风扇曲线 → <see cref="QControl.Core.FanCurve.FanCurveEngine"/> 的 SetEnabled /
///     SetBind / Update / Start（管理员、EC 总闸、机型许可、曲线非空全部保留；
///     交回 EC 固件走 <c>ReleaseToEc</c>，观察/采集期间不写 EC）。
/// 自动化不直接碰 EC，也不绕过任何写保护。
///
/// 恢复纪律：每个动作只在**自己改成功**且**当前值仍是我们改成的那个值**时才还回进入前的值
/// （用户中途手动改过的模式/计划不抢回去，与进程联动的 RestoreTarget 同一口径）。
/// 电源计划特殊：进入前先记下真实计划（而不是模式联动之后的那条），退出时先取退出瞬间的
/// 计划再还模式，最后按「退出瞬间仍是规则设的计划」决定是否还回进入前那条 —— 这样
/// 「跟随性能模式」开着、规则同时切模式和计划时也能精确还原。
/// </summary>
public sealed partial class AppState
{
    /// <summary>每几拍扫一次进程表（插电 1 秒/拍、电池 2 秒/拍 ⇒ 2~4 秒一次）。</summary>
    private const int AutomationTickEvery = 2;
    private int _automationTick;

    private readonly AutomationEngine _automation = new();
    /// <summary>跨线程（采样拍 / HTTP 配置写入）保护引擎与「当前生效规则」记账。</summary>
    private readonly object _automationGate = new();
    /// <summary>当前生效的规则（记住它：配置被删/改后仍能按它的 restore 恢复）。</summary>
    private AutomationRule? _automationActiveRule;
    /// <summary>配置改动要求下一拍先恢复，再按新配置评估（硬件写入仍留在采样线程）。</summary>
    private bool _automationRestorePending;
    private string? _automationPrevMode;
    private string? _automationAppliedMode;
    private int? _automationPrevBrightness;
    private int? _automationAppliedBrightness;
    private string? _automationPrevCpu;
    private string? _automationAppliedCpu;
    private string? _automationPrevPlan;
    private string? _automationAppliedPlan;
    /// <summary>进入规则前的风扇曲线状态（仅在规则设了 fan 动作时记账）。</summary>
    private FanAutomationBaseline? _automationPrevFan;
    private string? _automationAppliedFan;
    private volatile string? _automationLastEvent;
    private volatile string? _automationLastError;

    /// <summary>是否有自动化规则正在生效（开机恢复等路径用来让位，避免抢模式）。</summary>
    private bool HasActiveAutomationRule
    {
        get { lock (_automationGate) return _automationActiveRule is not null || _automation.ActiveRuleId is not null; }
    }

    /// <summary>
    /// 生效中的自动化规则指定的性能模式（未生效 / 不切换模式 / 认不出给 null）。
    /// 开机恢复只在规则会切换模式时让位 —— 只调亮度 / CPU / 电源计划的规则不抢模式，
    /// 否则开机不重放 0x0300，固件按模式给的显卡功耗墙会停在默认约 90 W。
    /// </summary>
    private string? ActiveAutomationMode
    {
        get
        {
            AutomationRule? rule;
            string? id;
            lock (_automationGate)
            {
                rule = _automationActiveRule;
                id = _automation.ActiveRuleId;
            }
            if (rule is null && id is not null)
                rule = ReadAutomationConfig().Rules.FirstOrDefault(
                    r => string.Equals(r.Id, id, StringComparison.Ordinal));
            return (rule?.Mode is QControl.Core.Power.PowerModePolicy.Office
                    or QControl.Core.Power.PowerModePolicy.Game
                    or QControl.Core.Power.PowerModePolicy.Beast)
                ? rule!.Mode
                : null;
        }
    }

    /// <summary>生效中的规则是否会切性能模式（见 <see cref="ActiveAutomationMode"/>）。</summary>
    private bool ActiveAutomationSwitchesMode => ActiveAutomationMode is not null;

    public JsonObject AutomationState()
    {
        var cfg = ReadAutomationConfig();
        string? activeId;
        lock (_automationGate) activeId = _automation.ActiveRuleId;
        return new JsonObject
        {
            ["ok"] = true,
            ["enabled"] = cfg.Enabled,
            ["active_rule_id"] = activeId,
            ["last_event"] = _automationLastEvent,
            ["last_error"] = _automationLastError,
            ["rules"] = cfg.ToJson()["rules"]!.DeepClone(),
        };
    }

    public JsonObject SetAutomationConfig(JsonObject body)
    {
        var cfg = AutomationConfig.ParseStrict(body, out var error);
        if (cfg is null) return new JsonObject { ["ok"] = false, ["error"] = error ?? "配置无效" };
        var next = cfg.ToJson();
        // 原子写：model.json 坏文件拒写保护生效时必须如实报错，不能回 ok，
        // 否则界面显示保存成功而重启后配置全丢（与 ModelStore.Set 同一纪律）。
        var saved = _model.UpdateAtomic(work =>
        {
            if (work["perf"] is not JsonObject perf)
            {
                perf = new JsonObject();
                work["perf"] = perf;
            }
            perf["automation"] = next;
            return true;
        });
        if (!saved.Ok) return new JsonObject { ["ok"] = false, ["error"] = saved.Error ?? "配置写入失败" };
        lock (_model.SyncRoot)
        {
            _automationJson = null;
            _automationCached = new AutomationConfig(false, []);
        }

        lock (_automationGate)
        {
            var active = _automationActiveRule;
            if (active is null || !cfg.KeepsActive(active))
            {
                // 关闭总开关、禁用 / 删除 / 改动生效中的规则：挂起恢复，下一拍由采样线程按旧规则
                // 把改过的模式、亮度等还回去（不在 HTTP 线程直接碰硬件）。
                _automation.Reset();
                _automationRestorePending = active is not null;
            }
            // active 仍被新配置原样保留（例如只改了名称或别的规则）：引擎与「进入前的值」都不动，
            // 规则继续生效、退出时照常恢复。
            _automationLastError = null;
            _automationLastEvent = "config";
        }
        return AutomationState();
    }

    private string? _automationJson;
    private AutomationConfig _automationCached = new(false, []);

    private AutomationConfig ReadAutomationConfig()
    {
        lock (_model.SyncRoot)
        {
            // 默认没有配置时 ToJsonString() 返回 null：每拍零分配直接命中缓存；
            // 规则变化（任何写入口改了 presets.perf.automation）才重新解析。
            var node = _model.Get("perf", "automation");
            var json = node?.ToJsonString();
            if (json == _automationJson) return _automationCached;
            _automationCached = AutomationConfig.Parse(node);
            _automationJson = json;
            return _automationCached;
        }
    }

    /// <summary>由采样循环调用（每 <see cref="AutomationTickEvery"/> 拍一次真扫进程表）。</summary>
    private void WatchAutomation(string? currentMode, JsonObject? snap)
    {
        // 配置被关闭 / 删除 / 改动：先按旧规则恢复（挂在采样线程里做，和正常退出走同一条通道）。
        AutomationRule? pending;
        lock (_automationGate)
        {
            pending = _automationRestorePending ? _automationActiveRule : null;
            _automationRestorePending = false;
        }
        if (pending is not null)
        {
            if (pending.Restore) RestoreAutomation(pending, currentMode);
            else ClearAutomation(pending);
        }

        var cfg = ReadAutomationConfig();
        // 与拔电自动切换模式共用同一份「已确认」供电形态（见 WatchPowerSource 的 2.5 秒确认门）：
        // 本机 ACLineStatus 会偶发报 0 一秒多又自己回来，若直接拿快照原始值判断 ac 条件，
        // 一次假拔电就可能让 ac=unplugged / ac=plugged 规则误触发。
        // 台式机 / 电池缺席时 _acConfirmed 恒为 null，退回读快照原始值（插电恒 true）。
        bool? plugged = _acConfirmed;
        if (plugged is null && _cache?["battery"] is JsonObject batt && batt["plugged"] is JsonValue pv)
            plugged = Truthy(pv);

        IReadOnlyList<string> running = cfg.Enabled && cfg.Rules.Any(r => r.Enabled && r.Processes.Count > 0)
            ? RunningProcessNames()
            : [];

        // 前台窗口条件只在有规则用到时才查（一次 Win32 调用，开销可忽略；拿不到给 null = 不命中）
        string? foreground = cfg.Enabled && cfg.Rules.Any(r => r.Enabled && r.Foreground.Count > 0)
            ? ForegroundProc.Name()
            : null;

        var ctx = new AutomationContext(
            plugged,
            running,
            BatteryPercent: BatteryPercent(snap),
            CpuTempC: ValidTemp(Num(snap?["ec"]?["cpu_temp"])),
            // EC 的 GPU 温度可能越界（0 / 255 之类），先校验再回落原生读数；
            // 直接 ?? 会让一个越界的 EC 值挡住有效的原生温度（与 Guard / FanGuard 同口径）。
            GpuTempC: GpuTempForAutomation(snap),
            NowMs: Environment.TickCount64,
            Foreground: foreground);
        AutomationDecision d;
        lock (_automationGate) d = _automation.Tick(cfg, ctx);
        if (d.Kind == AutomationDecisionKind.None) return;

        if (d.Kind == AutomationDecisionKind.Clear)
        {
            // d.Rule 为空 = 生效中的规则被从配置里删掉 / 整份配置被清掉（如手改 model.json、
            // 恢复出厂）：用记住的旧规则决定是否恢复。
            var cleared = d.Rule;
            if (cleared is null)
                lock (_automationGate) cleared = _automationActiveRule;
            if (cleared is { Restore: true }) RestoreAutomation(cleared, currentMode);
            else if (cleared is not null) ClearAutomation(cleared);
            else ClearAutomationTracking();
            return;
        }

        if (d.Rule is not { } rule) return;
        if (d.Kind == AutomationDecisionKind.Apply)
        {
            // 引擎在 A → B 直接切换时只发 Apply B（没有中间的退出拍）：
            // 先按旧规则逐项结算，再让 B 从当前实值进入。否则旧规则的 prev/applied 记账会
            // 留在 tracking 里，被 B 退出时误还原（典型：A 的 restore=false 改过亮度，
            // B 的 restore=true 没设亮度 ⇒ B 退出会把 A 故意不还的亮度还原回去）。
            AutomationRule? previous;
            lock (_automationGate) previous = _automationActiveRule;
            List<string>? settleErrors = null;
            if (previous is not null && !string.Equals(previous.Id, rule.Id, StringComparison.Ordinal))
                settleErrors = SettleSwitch(previous, rule, currentMode);
            ApplyAutomationRule(rule, currentMode, settleErrors);
        }
        else RestoreAutomation(rule, currentMode);
    }

    /// <summary>
    /// 两条规则直接切换时的逐项结算：只结算「新规则不会继续维持」的动作。
    /// 新规则也设成同一值的那一项保留进入前的值，避免先还回去再写一遍（少一次 EC / 计划写入）。
    /// </summary>
    private List<string> SettleSwitch(AutomationRule previous, AutomationRule next, string? currentMode)
    {
        var errors = new List<string>();
        var planAtSwitch = CurrentPowerPlan();

        // ---- 性能模式 ----
        if (_automationPrevMode is { } prevMode && _automationAppliedMode is { } appliedMode
            && !(next.Mode is { } m && string.Equals(m, appliedMode, StringComparison.Ordinal)))
        {
            if (previous.Restore
                && (currentMode is null || string.Equals(currentMode, appliedMode, StringComparison.Ordinal))
                && !string.Equals(prevMode, currentMode, StringComparison.Ordinal))
            {
                var res = SwitchModeForAuto(prevMode, $"规则「{previous.Name}」让位给「{next.Name}」，恢复原模式", "restore");
                if (res != AutoWrite.Done) errors.Add($"恢复模式到 {prevMode} 失败");
            }
            _automationPrevMode = null;
            _automationAppliedMode = null;
        }

        // ---- 电源计划（放在模式之后：模式恢复会 SyncPlanFor 改一次计划；
        //      放在亮度之前：切计划会重放该计划的亮度索引，先切计划再还亮度才不会被覆盖）----
        if (_automationPrevPlan is { } prevPlan && _automationAppliedPlan is { } appliedPlan
            && !(next.PowerPlan is { } p && string.Equals(p, appliedPlan, StringComparison.OrdinalIgnoreCase)))
        {
            if (previous.Restore
                && (planAtSwitch is null || string.Equals(planAtSwitch, appliedPlan, StringComparison.OrdinalIgnoreCase)))
            {
                var cur = CurrentPowerPlan();
                if (!string.Equals(cur, prevPlan, StringComparison.OrdinalIgnoreCase))
                {
                    var r = QControl.Hal.Sensors.PowerPlans.SetActive(prevPlan);
                    if (!Truthy(r["ok"])) errors.Add("恢复电源计划失败：" + (Str(r["error"]) ?? "未知原因"));
                }
            }
            _automationPrevPlan = null;
            _automationAppliedPlan = null;
        }

        // ---- 屏幕亮度 ----
        if (_automationPrevBrightness is { } prevBrightness && next.Brightness != _automationAppliedBrightness)
        {
            if (previous.Restore && _automationAppliedBrightness is { } appliedBrightness)
            {
                var cur = ScreenBrightness.Read();
                var curLevel = cur["level"] is JsonValue lv && lv.TryGetValue<int>(out var now) ? now : (int?)null;
                if (curLevel is null || curLevel == appliedBrightness)
                {
                    var r = ScreenBrightness.Set(prevBrightness);
                    if (!Truthy(r["ok"])) errors.Add("恢复亮度失败：" + (Str(r["error"]) ?? "未知原因"));
                }
            }
            _automationPrevBrightness = null;
            _automationAppliedBrightness = null;
        }

        // ---- CPU 配置 ----
        if (_automationPrevCpu is { } prevCpu && _automationAppliedCpu is { } appliedCpu
            && !(next.CpuConfig is { } c && string.Equals(c, appliedCpu, StringComparison.Ordinal)))
        {
            if (previous.Restore
                && string.Equals(ActiveCpuConfig, appliedCpu, StringComparison.Ordinal)
                && !string.Equals(prevCpu, ActiveCpuConfig, StringComparison.Ordinal))
            {
                var r = SetActiveCpuConfig(prevCpu);
                if (!Truthy(r["ok"])) errors.Add($"恢复 CPU 配置到 {prevCpu} 失败");
            }
            _automationPrevCpu = null;
            _automationAppliedCpu = null;
        }

        // ---- 风扇曲线 ----
        if (_automationPrevFan is { } prevFan && _automationAppliedFan is { } appliedFan
            && !(next.FanProfile is { } np && string.Equals(np, appliedFan, StringComparison.Ordinal)))
        {
            if (previous.Restore && FanActionStillInEffect(appliedFan))
                RestoreFanAutomation(prevFan, errors);
            _automationPrevFan = null;
            _automationAppliedFan = null;
        }
        return errors;
    }

    private void ApplyAutomationRule(AutomationRule rule, string? currentMode,
                                     IReadOnlyList<string>? settleErrors = null)
    {
        lock (_automationGate) _automationActiveRule = rule;
        var applied = new List<string>();
        var errors = new List<string>();
        if (settleErrors is not null) errors.AddRange(settleErrors);

        // 进入规则前先记下风扇曲线状态：规则自己会改 bind_mode / fixed_mode / 全局曲线，
        // 等走到风扇动作再抓就已经不是进入前的那一份了（与 planBefore / 亮度同一口径）。
        var fanBaseline = rule.FanProfile is not null && _automationPrevFan is null
            ? CaptureFanBaseline()
            : null;

        // 进入规则前先记下真实电源计划：模式切换可能按「跟随性能模式」先改一次计划，
        // 等计划动作再覆盖时，进入前的值不能是模式联动后的那条（否则退出时还原不回去）。
        var planBefore = CurrentPowerPlan();

        // 进入规则前先记下真实屏幕亮度：后面的模式 / 电源计划切换都会重放计划里的亮度索引，
        // 等亮度动作再读就已经不是进入前的值了。
        int? brightnessBefore = null;
        if (rule.Brightness is not null && rule.Restore && _automationPrevBrightness is null)
        {
            var cur = ScreenBrightness.Read();
            if (cur["level"] is JsonValue lv && lv.TryGetValue<int>(out var now)) brightnessBefore = now;
        }

        // ---- 性能模式 ----
        if (rule.Mode is { } mode && !string.Equals(mode, currentMode, StringComparison.Ordinal))
        {
            var before = currentMode;
            var res = SwitchModeForAuto(mode, $"自动化规则「{rule.Name}」", "automation");
            if (res == AutoWrite.Done)
            {
                // 四项动作统一口径：只有 restore=true 才记「进入前的值」，
                // 让规则切换时新规则不会继承上一条 restore=false 的旧模式。
                if (rule.Restore) _automationPrevMode ??= before;
                _automationAppliedMode = mode;
                applied.Add($"mode={mode}");
            }
            else errors.Add($"切换模式到 {mode} 失败");
        }

        // ---- Windows 电源计划（放在模式之后：显式指定的计划优先于模式联动切的那条；
        //      放在亮度之前：切计划会重放该计划的亮度索引，先切计划再设亮度才不会被覆盖）----
        if (rule.PowerPlan is { } plan)
        {
            var before = CurrentPowerPlan();
            if (!string.Equals(plan, before, StringComparison.OrdinalIgnoreCase))
            {
                var r = QControl.Hal.Sensors.PowerPlans.SetActive(plan);
                if (Truthy(r["ok"]))
                {
                    if (rule.Restore && planBefore is not null) _automationPrevPlan ??= planBefore;
                    _automationAppliedPlan = plan;
                    applied.Add($"power_plan={plan}");
                }
                else errors.Add("切换电源计划失败：" + (Str(r["error"]) ?? "未知原因"));
            }
        }

        // ---- 屏幕亮度 ----
        if (rule.Brightness is { } level)
        {
            if (_automationAppliedBrightness == level)
            {
                // 规则直接切换时上一条已调到同一亮度（SettleSwitch 保留了这一项）：不必重复写 WMI
            }
            else
            {
                var before = _automationPrevBrightness ?? brightnessBefore;
                var b = ScreenBrightness.Set(level);
                if (Truthy(b["ok"]))
                {
                    if (rule.Restore) _automationPrevBrightness ??= before;
                    _automationAppliedBrightness = level;
                    applied.Add($"brightness={level}");
                }
                else errors.Add("设置亮度失败：" + (Str(b["error"]) ?? "未知原因"));
            }
        }

        // ---- CPU 配置 ----
        if (rule.CpuConfig is { } cpu && !string.Equals(cpu, ActiveCpuConfig, StringComparison.Ordinal))
        {
            var before = ActiveCpuConfig;
            var r = SetActiveCpuConfig(cpu);
            if (Truthy(r["ok"]))
            {
                // 外部接管中：SetActiveCpuConfig 只记住选择、不写 MSR，接管解除后自动套用。
                // 不记 applied/prev，否则规则退出时会把这份待生效的选择又还原掉。
                if (Truthy(r["pending"]))
                {
                    applied.Add($"cpu={cpu}（待外部接管解除）");
                }
                else
                {
                    if (rule.Restore) _automationPrevCpu ??= before;
                    _automationAppliedCpu = cpu;
                    applied.Add($"cpu={cpu}");
                }
            }
            else errors.Add($"切换 CPU 配置到 {cpu} 失败：" + (Str(r["error"]) ?? "未知原因"));
        }

        // ---- 风扇曲线（放在最后：性能模式切换会按「跟随模式」换一次曲线，规则预设须在其后覆盖）----
        if (rule.FanProfile is { } fanProfile)
        {
            if (!string.Equals(fanProfile, _automationAppliedFan, StringComparison.Ordinal))
            {
                var baseline = _automationPrevFan ?? fanBaseline;
                if (baseline is null) errors.Add("套用风扇曲线失败：风扇配置不可读");
                else if (ApplyFanProfile(fanProfile, baseline, applied, errors))
                {
                    if (rule.Restore) _automationPrevFan ??= baseline;
                    _automationAppliedFan = fanProfile;
                }
            }
        }

        _automationLastError = errors.Count > 0 ? string.Join("；", errors) : null;
        _automationLastEvent = $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} apply {rule.Id}";
        Console.WriteLine(Loc.T($"[automation] 规则「{rule.Name}」生效：{string.Join(", ", applied)}"));
    }

    private void RestoreAutomation(AutomationRule rule, string? currentMode)
    {
        var errors = new List<string>();
        if (rule.Restore)
        {
            // 退出瞬间的计划：必须在还模式之前取 —— 还模式会按「跟随性能模式」改一次计划，
            // 取晚了就分不清「规则设的计划」和「模式联动改的计划」。
            var planAtExit = CurrentPowerPlan();

            // ---- 性能模式 ----
            if (_automationPrevMode is { } prevMode && _automationAppliedMode is { } appliedMode
                && (currentMode is null || string.Equals(currentMode, appliedMode, StringComparison.Ordinal))
                && !string.Equals(prevMode, currentMode, StringComparison.Ordinal))
            {
                var res = SwitchModeForAuto(prevMode, $"自动化规则「{rule.Name}」退出，恢复原模式", "restore");
                if (res != AutoWrite.Done) errors.Add($"恢复模式到 {prevMode} 失败");
            }

            // ---- 电源计划（放在模式之后：把模式联动改过的计划再按进入前的值还回去；
            //      放在亮度之前：切计划会重放该计划的亮度索引，先切计划再还亮度才不会被覆盖）----
            if (_automationPrevPlan is { } prevPlan && _automationAppliedPlan is { } appliedPlan
                && (planAtExit is null || string.Equals(planAtExit, appliedPlan, StringComparison.OrdinalIgnoreCase)))
            {
                var cur = CurrentPowerPlan();
                if (!string.Equals(cur, prevPlan, StringComparison.OrdinalIgnoreCase))
                {
                    var r = QControl.Hal.Sensors.PowerPlans.SetActive(prevPlan);
                    if (!Truthy(r["ok"])) errors.Add("恢复电源计划失败：" + (Str(r["error"]) ?? "未知原因"));
                }
            }

            // ---- 屏幕亮度（只有当前仍是我们调成的那个值才还回去）----
            if (_automationPrevBrightness is { } prevBrightness)
            {
                var cur = ScreenBrightness.Read();
                var curLevel = cur["level"] is JsonValue lv && lv.TryGetValue<int>(out var now) ? now : (int?)null;
                if (curLevel is null || _automationAppliedBrightness is not { } appliedBrightness
                    || curLevel == appliedBrightness)
                {
                    var r = ScreenBrightness.Set(prevBrightness);
                    if (!Truthy(r["ok"])) errors.Add("恢复亮度失败：" + (Str(r["error"]) ?? "未知原因"));
                }
            }

            // ---- CPU 配置 ----
            if (_automationPrevCpu is { } prevCpu && _automationAppliedCpu is { } appliedCpu
                && string.Equals(ActiveCpuConfig, appliedCpu, StringComparison.Ordinal)
                && !string.Equals(prevCpu, ActiveCpuConfig, StringComparison.Ordinal))
            {
                var r = SetActiveCpuConfig(prevCpu);
                if (!Truthy(r["ok"])) errors.Add($"恢复 CPU 配置到 {prevCpu} 失败");
            }

            // ---- 风扇曲线（放在模式恢复之后，覆盖模式联动换过的曲线）----
            if (_automationPrevFan is { } prevFan && FanActionStillInEffect(_automationAppliedFan))
                RestoreFanAutomation(prevFan, errors);
        }

        if (errors.Count > 0) _automationLastError = string.Join("；", errors);
        _automationLastEvent = $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} restore {rule.Id}";
        ClearAutomationTracking();
    }

    private void ClearAutomation(AutomationRule cleared)
    {
        _automationLastEvent = $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} clear {cleared.Id}";
        Console.WriteLine(Loc.T($"[automation] 规则「{cleared.Name}」退出（不恢复）"));
        ClearAutomationTracking();
    }

    private void ClearAutomationTracking()
    {
        _automationPrevMode = null;
        _automationAppliedMode = null;
        _automationPrevBrightness = null;
        _automationAppliedBrightness = null;
        _automationPrevCpu = null;
        _automationAppliedCpu = null;
        _automationPrevPlan = null;
        _automationAppliedPlan = null;
        _automationPrevFan = null;
        _automationAppliedFan = null;
        lock (_automationGate) _automationActiveRule = null;
    }

    /// <summary>只认文件名：拿进程名就够，避免为了取路径去做昂贵的 MainModule 访问。</summary>
    private static List<string> RunningProcessNames()
    {
        // 复用 Toolhelp 快照，避免为每个进程创建 Process 和线程信息对象。
        try { return ThrottleStopGuard.ProcessNames(); }
        catch { return []; } // 枚举失败仍按这一拍没命中处理
    }

    /// <summary>当前 Windows 电源计划 GUID（小写 D 格式；读不到给 null）。</summary>
    private static string? CurrentPowerPlan()
        => QControl.Hal.Sensors.PowerPlans.ActiveScheme() is { } g ? g.ToString("D") : null;

    /// <summary>电池电量百分比；无电池或读数缺失时给 null（含电量条件的规则不命中）。</summary>
    private static int? BatteryPercent(JsonObject? snap)
    {
        if (snap?["battery"] is not JsonObject batt) return null;
        if (batt["present"] is JsonValue pv && pv.TryGetValue<bool>(out var present) && !present) return null;
        return Num(batt["percent"]) is { } v && v is >= 0 and <= 100 ? (int)Math.Round(v) : null;
    }

    /// <summary>
    /// 自动化用的 GPU 温度：EC 读数先过合理性校验，越界 / 缺失才回落原生读数。
    /// 不能直接 <c>??</c>，否则 EC 吐一个越界值就把有效的原生温度挡掉了。
    /// </summary>
    internal static double? GpuTempForAutomation(JsonObject? snap)
        => ValidTemp(Num(snap?["ec"]?["gpu_temp"])) ?? ValidTemp(Num(snap?["gpu"]?["temp"]));

    /// <summary>进入规则前的风扇曲线配置快照；恢复时按这份精确还原（含关闭状态下的绑定/固定模式/曲线）。</summary>
    internal sealed record FanAutomationBaseline(
        bool CurveEnabled,
        bool BindMode,
        string? FixedMode,
        string FanMode,
        JsonNode? CurveCpu,
        JsonNode? CurveGpu,
        JsonNode? CurveSys);

    private FanAutomationBaseline? CaptureFanBaseline()
    {
        lock (_model.SyncRoot)
        {
            if (_model.Presets["fan"] is not JsonObject fan) return null;
            // 旧配置只有单条 `curve`：按引擎的双曲线迁移口径取生效值（CPU/GPU 都听它），
            // 否则恢复时会把旧的 `curve` 删掉。
            var legacy = fan["curve"]?.DeepClone();
            return new FanAutomationBaseline(
                Truthy(fan["curve_enabled"]),
                Truthy(fan["bind_mode"]),
                fan["fixed_mode"] is JsonValue fv && fv.TryGetValue<string>(out var fm) ? fm : null,
                fan["mode"] is JsonValue mv && mv.TryGetValue<string>(out var mode) ? mode : "auto",
                fan["curve_cpu"]?.DeepClone() ?? legacy?.DeepClone(),
                fan["curve_gpu"]?.DeepClone() ?? legacy?.DeepClone(),
                fan["curve_sys"]?.DeepClone());
        }
    }

    /// <summary>
    /// 规则套用的风扇状态目前是否仍是我们改成的样子：
    /// <c>ec</c> = 软件曲线仍是关的；预设 = 仍开着软件曲线、未开绑定且固定在该模式。
    /// 用户中途手动改了风扇设置就不抢回（与模式 / 亮度 / CPU 配置同一口径）。
    /// </summary>
    private bool FanActionStillInEffect(string? applied)
    {
        if (applied is null) return false;
        if (applied == "ec") return !_fan.CurveEnabled;
        if (!_fan.CurveEnabled || _fan.FanMode == "manual") return false;
        var st = _fan.State();
        var bound = st["bind_mode"] is JsonValue bv && bv.TryGetValue<bool>(out var b) && b;
        var fixedMode = st["fixed_mode"] is JsonValue fv && fv.TryGetValue<string>(out var fm) ? fm : null;
        return !bound && string.Equals(fixedMode, applied, StringComparison.Ordinal);
    }

    /// <summary>
    /// 套用风扇动作：<c>ec</c> 交回 EC 固件自动曲线；其余为散热页对应性能模式保存的曲线预设。
    /// 全部走 <see cref="FanCurveEngine"/> 的既有闸门，观察/采集期间不写 EC；
    /// 手动转速是用户明确钉住的设置，规则不改也不抢，直接跳过。
    /// 套用预设时先把模式曲线写进全局配置再开启软件曲线（全局曲线为空也能靠模式曲线通过开启校验）。
    /// 中途失败时按进入前的基线回滚，不把半套配置留在机器上。
    /// </summary>
    private bool ApplyFanProfile(string profile, FanAutomationBaseline baseline,
                                 List<string> applied, List<string> errors)
    {
        if (Observing || Adopting)
        {
            errors.Add("风扇曲线动作已跳过：正在采集或观察硬件");
            return false;
        }

        // 手动转速必须先拦：SetEnabled(false) 会停掉手动控制并把风扇交回固件，
        // 退出时却没有手动占空比可还原（基线只快照配置字段，不含 EC 里的手动值）。
        if (_fan.FanMode == "manual")
        {
            errors.Add("当前为手动转速，规则不操作风扇曲线");
            return false;
        }

        if (profile == "ec")
        {
            var r = _fan.SetEnabled(false);
            if (r["released"] is JsonValue rv && rv.TryGetValue<bool>(out var released) && !released)
                errors.Add("风扇交回 EC 失败：" + (Str(r["note"]) ?? "写入被拒"));
            else applied.Add("fan=ec");
            // 交回失败时曲线总开关也已置为关，仍按生效记账，退出时由基线恢复
            return true;
        }

        var mcCpu = _fan.ModeCurvesCpu();
        var mcGpu = _fan.ModeCurvesGpu();
        if (!(mcCpu.TryGetValue(profile, out var cCpu) && cCpu.Count > 0)
            && !(mcGpu.TryGetValue(profile, out var cGpu) && cGpu.Count > 0))
        {
            errors.Add($"没有保存「{AutomationDraft.FanLabel(profile)}」");
            return false;
        }

        var bind = _fan.SetBind(false);
        if (!Truthy(bind["ok"]))
        {
            errors.Add("切换固定风扇曲线失败：" + (Str(bind["error"]) ?? "未知原因"));
            RollbackFan(baseline, errors);
            return false;
        }
        var upd = _fan.Update(fixedMode: profile, applyNow: true);
        if (!Truthy(upd["ok"]))
        {
            errors.Add($"套用「{AutomationDraft.FanLabel(profile)}」失败：" + (Str(upd["error"]) ?? "未知原因"));
            RollbackFan(baseline, errors);
            return false;
        }
        if (!_fan.CurveEnabled)
        {
            var on = _fan.SetEnabled(true);
            if (!Truthy(on["ok"]))
            {
                errors.Add("开启软件风扇曲线失败：" + (Str(on["error"]) ?? "未知原因"));
                RollbackFan(baseline, errors);
                return false;
            }
        }
        // 曲线原本已开但线程未在跑（自停 / 刚配置）：仅改配置不会让风扇按新的模式曲线转动
        if (!_fan.Running)
        {
            var start = _fan.Start();
            if (!Truthy(start["ok"]))
            {
                errors.Add("启动软件风扇曲线失败：" + (Str(start["error"]) ?? "未知原因"));
                RollbackFan(baseline, errors);
                return false;
            }
        }
        applied.Add("fan=" + profile);
        return true;
    }

    private void RollbackFan(FanAutomationBaseline baseline, List<string> errors)
    {
        var rollbackErrors = new List<string>();
        RestoreFanAutomation(baseline, rollbackErrors);
        if (rollbackErrors.Count > 0) errors.AddRange(rollbackErrors);
    }

    /// <summary>按进入前的快照恢复风扇状态：原本交给固件就再次交回，原本是软件曲线就还原配置并接管。</summary>
    private void RestoreFanAutomation(FanAutomationBaseline prev, List<string> errors)
    {
        if (Observing || Adopting)
        {
            errors.Add("风扇曲线恢复已跳过：正在采集或观察硬件");
            return;
        }

        if (!prev.CurveEnabled)
        {
            var r = _fan.SetEnabled(false);
            if (r["released"] is JsonValue rv && rv.TryGetValue<bool>(out var released) && !released)
                errors.Add("风扇交回 EC 失败：" + (Str(r["note"]) ?? "写入被拒"));
        }

        // 不管曲线原本开没开，规则改过的绑定 / 固定模式 / 全局曲线都要按快照写回：
        // 关着曲线时这些字段同样被规则改过（预设动作会改 bind_mode / fixed_mode / curve）。
        // 这里不调用 SetBind：它会按当前模式重写全局曲线并给缺失的模式补曲线，
        // 把规则套用的曲线永久写进模式档案。
        RestoreFanConfig(prev);

        if (prev.CurveEnabled && prev.FanMode != "manual" && !_fan.Running)
        {
            var start = _fan.Start();
            if (!Truthy(start["ok"]))
                errors.Add("恢复软件风扇曲线失败：" + (Str(start["error"]) ?? "未知原因"));
        }
    }

    private void RestoreFanConfig(FanAutomationBaseline prev)
    {
        lock (_model.SyncRoot)
        {
            if (_model.Presets["fan"] is not JsonObject fan) return;
            ApplyFanBaseline(fan, prev);
            _model.Save();
        }
    }

    /// <summary>把 <c>presets.fan</c> 里被规则改过的字段按进入前的快照写回（不读写 EC）。</summary>
    internal static void ApplyFanBaseline(JsonObject fan, FanAutomationBaseline prev)
    {
        fan["curve_enabled"] = prev.CurveEnabled;
        fan["enabled"] = prev.CurveEnabled;
        fan["bind_mode"] = prev.BindMode;
        fan["mode"] = prev.FanMode;
        if (prev.FixedMode is { } fm) fan["fixed_mode"] = fm;
        else fan.Remove("fixed_mode");
        SetOrRemove(fan, "curve_cpu", prev.CurveCpu);
        SetOrRemove(fan, "curve_gpu", prev.CurveGpu);
        SetOrRemove(fan, "curve_sys", prev.CurveSys);
        if (prev.CurveCpu is null) fan.Remove("curve");
        else fan["curve"] = prev.CurveCpu.DeepClone();
    }

    private static void SetOrRemove(JsonObject obj, string key, JsonNode? value)
    {
        if (value is null) obj.Remove(key);
        else obj[key] = value.DeepClone();
    }
}
