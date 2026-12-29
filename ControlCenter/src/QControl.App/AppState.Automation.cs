using System.Globalization;
using System.Text.Json.Nodes;
using QControl.Core.Automation;
using QControl.Core.Localization;
using QControl.Hal.Msr;
using QControl.Hal.Sys;

namespace QControl.App;

/// <summary>
/// 自定义自动化：规则存 <c>presets.perf.automation</c>，在采样拍（每两拍）评估一次。
/// 动作只复用既有安全通道：
///   · 性能模式 → <see cref="SwitchModeForAuto"/>（四道门 + arm + 读回；切模式会按
///     「跟随性能模式」联动 Windows 电源计划，所以显式 power_plan 排在它后面覆盖）；
///   · 亮度 → <see cref="ScreenBrightness.Set"/>（WMI + 回读）；
///   · CPU 配置 → <see cref="SetActiveCpuConfig"/>（总开关关着时只改选择、不写 MSR；
///     TS / XTU 接管时由下层拒绝并如实报错）；
///   · 电源计划 → <c>PowerPlans.SetActive</c>（powercfg /setactive，看退出码）。
/// 自动化不直接碰 EC，也不绕过任何写保护。
///
/// 还档纪律：每个动作只在**自己改成功**且**当前值仍是我们改成的那个值**时才还回进入前的值
/// （用户中途手动改过的档位/计划不抢回去，与进程联动的 RestoreTarget 同一口径）。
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
    /// <summary>当前生效的规则（记住它：配置被删/改后仍能按它的 restore 还档）。</summary>
    private AutomationRule? _automationActiveRule;
    /// <summary>配置改动要求下一拍先还档，再按新配置评估（硬件写入仍留在采样线程）。</summary>
    private bool _automationRestorePending;
    private string? _automationPrevMode;
    private string? _automationAppliedMode;
    private int? _automationPrevBrightness;
    private int? _automationAppliedBrightness;
    private string? _automationPrevCpu;
    private string? _automationAppliedCpu;
    private string? _automationPrevPlan;
    private string? _automationAppliedPlan;
    private string? _automationLastEvent;
    private string? _automationLastError;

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
        _model.Set(["perf", "automation"], cfg.ToJson());
        _model.Save();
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
                // 关闭总开关、禁用 / 删除 / 改动生效中的规则：挂起还档，下一拍由采样线程按旧规则
                // 把改过的模式、亮度等还回去（不在 HTTP 线程直接碰硬件）。
                _automation.Reset();
                _automationRestorePending = active is not null;
            }
            // active 仍被新配置原样保留（例如只改了名称或别的规则）：引擎与「进入前的值」都不动，
            // 规则继续生效、退出时照常还档。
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
    private void WatchAutomation(string? currentMode)
    {
        // 配置被关闭 / 删除 / 改动：先按旧规则还档（挂在采样线程里做，和正常退出走同一条通道）。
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
        bool? plugged = null;
        if (_cache?["battery"] is JsonObject batt && batt["plugged"] is JsonValue pv)
            plugged = Truthy(pv);

        IReadOnlyList<string> running = cfg.Enabled && cfg.Rules.Any(r => r.Enabled && r.Processes.Count > 0)
            ? RunningProcessNames()
            : [];

        AutomationDecision d;
        lock (_automationGate) d = _automation.Tick(cfg, plugged, running);
        if (d.Kind == AutomationDecisionKind.None) return;

        if (d.Kind == AutomationDecisionKind.Clear)
        {
            // d.Rule 为空 = 生效中的规则被从配置里删掉 / 整份配置被清掉（如手改 model.json、
            // 恢复出厂）：用记住的旧规则决定是否还档。
            var cleared = d.Rule;
            if (cleared is null)
                lock (_automationGate) cleared = _automationActiveRule;
            if (cleared is { Restore: true }) RestoreAutomation(cleared, currentMode);
            else if (cleared is not null) ClearAutomation(cleared);
            else ClearAutomationTracking();
            return;
        }

        if (d.Rule is not { } rule) return;
        if (d.Kind == AutomationDecisionKind.Apply) ApplyAutomationRule(rule, currentMode);
        else RestoreAutomation(rule, currentMode);
    }

    private void ApplyAutomationRule(AutomationRule rule, string? currentMode)
    {
        lock (_automationGate) _automationActiveRule = rule;
        var applied = new List<string>();
        var errors = new List<string>();

        // 进入规则前先记下真实电源计划：模式切换可能按「跟随性能模式」先改一次计划，
        // 等计划动作再覆盖时，进入前的值不能是模式联动后的那条（否则退出时还原不回去）。
        var planBefore = CurrentPowerPlan();

        // ---- 性能模式 ----
        if (rule.Mode is { } mode && !string.Equals(mode, currentMode, StringComparison.Ordinal))
        {
            var before = currentMode;
            var res = SwitchModeForAuto(mode, $"自动化规则「{rule.Name}」", "automation");
            if (res == AutoWrite.Done)
            {
                _automationPrevMode ??= before;
                _automationAppliedMode = mode;
                applied.Add($"mode={mode}");
            }
            else errors.Add($"切换模式到 {mode} 失败");
        }

        // ---- 屏幕亮度 ----
        if (rule.Brightness is { } level)
        {
            int? before = _automationPrevBrightness;
            if (rule.Restore && before is null)
            {
                var cur = ScreenBrightness.Read();
                if (cur["level"] is JsonValue lv && lv.TryGetValue<int>(out var now)) before = now;
            }
            var b = ScreenBrightness.Set(level);
            if (Truthy(b["ok"]))
            {
                if (rule.Restore) _automationPrevBrightness ??= before;
                _automationAppliedBrightness = level;
                applied.Add($"brightness={level}");
            }
            else errors.Add("设置亮度失败：" + (Str(b["error"]) ?? "未知原因"));
        }

        // ---- CPU 配置 ----
        if (rule.CpuConfig is { } cpu && !string.Equals(cpu, ActiveCpuConfig, StringComparison.Ordinal))
        {
            var before = ActiveCpuConfig;
            var r = SetActiveCpuConfig(cpu);
            if (Truthy(r["ok"]))
            {
                _automationPrevCpu ??= before;
                _automationAppliedCpu = cpu;
                applied.Add($"cpu={cpu}");
            }
            else errors.Add($"切换 CPU 配置到 {cpu} 失败：" + (Str(r["error"]) ?? "未知原因"));
        }

        // ---- Windows 电源计划（放在模式之后：显式指定的计划优先于模式联动切的那条）----
        if (rule.PowerPlan is { } plan)
        {
            var before = CurrentPowerPlan();
            if (!string.Equals(plan, before, StringComparison.OrdinalIgnoreCase))
            {
                var r = QControl.Hal.Sensors.PowerPlans.SetActive(plan);
                if (Truthy(r["ok"]))
                {
                    if (planBefore is not null) _automationPrevPlan ??= planBefore;
                    _automationAppliedPlan = plan;
                    applied.Add($"power_plan={plan}");
                }
                else errors.Add("切换电源计划失败：" + (Str(r["error"]) ?? "未知原因"));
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
                var res = SwitchModeForAuto(prevMode, $"自动化规则「{rule.Name}」退出，恢复原档", "restore");
                if (res != AutoWrite.Done) errors.Add($"恢复模式到 {prevMode} 失败");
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

            // ---- 电源计划（放在模式之后：把模式联动改过的计划再按进入前的值还回去）----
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

            // ---- CPU 配置 ----
            if (_automationPrevCpu is { } prevCpu && _automationAppliedCpu is { } appliedCpu
                && string.Equals(ActiveCpuConfig, appliedCpu, StringComparison.Ordinal)
                && !string.Equals(prevCpu, ActiveCpuConfig, StringComparison.Ordinal))
            {
                var r = SetActiveCpuConfig(prevCpu);
                if (!Truthy(r["ok"])) errors.Add($"恢复 CPU 配置到 {prevCpu} 失败");
            }
        }

        if (errors.Count > 0) _automationLastError = string.Join("；", errors);
        _automationLastEvent = $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} restore {rule.Id}";
        ClearAutomationTracking();
    }

    private void ClearAutomation(AutomationRule cleared)
    {
        _automationLastEvent = $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} clear {cleared.Id}";
        Console.WriteLine(Loc.T($"[automation] 规则「{cleared.Name}」退出（不还档）"));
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
}
