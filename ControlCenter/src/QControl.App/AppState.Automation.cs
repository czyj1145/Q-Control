using System.Globalization;
using System.Text.Json.Nodes;
using QControl.Core.Automation;
using QControl.Core.Localization;
using QControl.Hal.Sys;

namespace QControl.App;

/// <summary>
/// 自定义自动化：规则存 <c>presets.perf.automation</c>，在采样拍（每两拍）评估一次。
/// 动作只复用既有安全通道：切模式走 <see cref="SwitchModeForAuto"/>（四道门 + arm + 读回），
/// 亮度走 <see cref="ScreenBrightness.Set"/>（WMI + 回读）。自动化不直接碰 EC。
/// </summary>
public sealed partial class AppState
{
    private readonly AutomationEngine _automation = new();
    private string? _automationPrevMode;
    private int? _automationPrevBrightness;
    private string? _automationLastEvent;
    private string? _automationLastError;

    public JsonObject AutomationState()
    {
        var cfg = ReadAutomationConfig();
        return new JsonObject
        {
            ["ok"] = true,
            ["enabled"] = cfg.Enabled,
            ["active_rule_id"] = _automation.ActiveRuleId,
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
        _automationJson = null;
        _automationCached = new AutomationConfig(false, []);
        _automation.Reset();
        _automationPrevMode = null;
        _automationPrevBrightness = null;
        _automationLastError = null;
        _automationLastEvent = "config";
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

    /// <summary>由 <see cref="WatchProcessLink"/> 的采样拍调用（约每 2 拍一次）。</summary>
    private void WatchAutomation(string? currentMode)
    {
        var cfg = ReadAutomationConfig();
        bool? plugged = null;
        if (_cache?["battery"] is JsonObject batt && batt["plugged"] is JsonValue pv)
            plugged = Truthy(pv);

        IReadOnlyList<string> running = cfg.Enabled && cfg.Rules.Any(r => r.Enabled && r.Processes.Count > 0)
            ? RunningProcessNames()
            : [];

        var d = _automation.Tick(cfg, plugged, running);
        if (d.Kind == AutomationDecisionKind.None) return;

        if (d.Kind == AutomationDecisionKind.Clear)
        {
            if (d.Rule is { } cleared)
            {
                _automationLastEvent = $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} clear {cleared.Id}";
                Console.WriteLine(Loc.T($"[automation] 规则「{cleared.Name}」退出（不还档）"));
            }
            ClearAutomationTracking();
            return;
        }

        if (d.Rule is not { } rule) return;
        if (d.Kind == AutomationDecisionKind.Apply) ApplyAutomationRule(rule, currentMode);
        else RestoreAutomation(rule, currentMode);
    }

    private void ApplyAutomationRule(AutomationRule rule, string? currentMode)
    {
        var applied = new List<string>();
        _automationLastError = null;

        if (rule.Mode is { } mode && !string.Equals(mode, currentMode, StringComparison.Ordinal))
        {
            if (_automationPrevMode is null) _automationPrevMode = currentMode;
            var res = SwitchModeForAuto(mode, $"自动化规则「{rule.Name}」", "automation");
            if (res == AutoWrite.Done) applied.Add($"mode={mode}");
            else _automationLastError = $"切换模式到 {mode} 失败";
        }

        if (rule.Brightness is { } level)
        {
            if (rule.Restore && _automationPrevBrightness is null)
            {
                var cur = ScreenBrightness.Read();
                if (cur["level"] is JsonValue lv && lv.TryGetValue<int>(out var now))
                    _automationPrevBrightness = now;
            }
            var b = ScreenBrightness.Set(level);
            if (Truthy(b["ok"])) applied.Add($"brightness={level}");
            else _automationLastError = "设置亮度失败：" + (Str(b["error"]) ?? "未知原因");
        }

        _automationLastEvent = $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} apply {rule.Id}";
        Console.WriteLine(Loc.T($"[automation] 规则「{rule.Name}」生效：{string.Join(", ", applied)}"));
    }

    private void RestoreAutomation(AutomationRule rule, string? currentMode)
    {
        if (rule.Restore)
        {
            if (_automationPrevMode is { } prev && !string.Equals(prev, currentMode, StringComparison.Ordinal))
            {
                var res = SwitchModeForAuto(prev, $"自动化规则「{rule.Name}」退出，恢复原档", "restore");
                if (res != AutoWrite.Done) _automationLastError = $"恢复模式到 {prev} 失败";
            }
            if (_automationPrevBrightness is { } b)
            {
                var r = ScreenBrightness.Set(b);
                if (!Truthy(r["ok"])) _automationLastError = "恢复亮度失败：" + (Str(r["error"]) ?? "未知原因");
            }
        }
        _automationLastEvent = $"{DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture)} restore {rule.Id}";
        ClearAutomationTracking();
    }

    private void ClearAutomationTracking()
    {
        _automationPrevMode = null;
        _automationPrevBrightness = null;
    }
}
