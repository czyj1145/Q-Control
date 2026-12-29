using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Core.Automation;

/// <summary>
/// 一条自定义自动化规则：条件满足时执行模式 / 亮度 / CPU 配置 / 电源计划动作。
/// 新增的两个动作（cpu_config / power_plan）缺省为 null = 不改变。
/// </summary>
public sealed record AutomationRule(
    string Id,
    string Name,
    bool Enabled,
    string Ac,
    IReadOnlyList<string> Processes,
    string? Mode,
    int? Brightness,
    bool Restore,
    string? CpuConfig = null,
    string? PowerPlan = null)
{
    /// <summary>
    /// 动作与还档开关是否完全一致（名称、条件、启用状态不参与）。
    /// 配置被重新提交时用来判断：当前生效的规则是否还能原样保持，不必先还档再重来。
    /// </summary>
    public bool SameEffects(AutomationRule other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(Mode, other.Mode, StringComparison.Ordinal)
               && Brightness == other.Brightness
               && string.Equals(CpuConfig, other.CpuConfig, StringComparison.Ordinal)
               && string.Equals(PowerPlan, other.PowerPlan, StringComparison.Ordinal)
               && Restore == other.Restore;
    }
}

/// <summary>
/// 自动化规则配置（存在 <c>presets.perf.automation</c>）。
/// 条件之间是 AND：AC 形态（plugged / unplugged / any）+ 进程名单（为空表示不限制）。
/// </summary>
public sealed record AutomationConfig(bool Enabled, IReadOnlyList<AutomationRule> Rules)
{
    public const int MaxRules = 32;
    public const int MaxProcesses = 32;
    public const int HoldTicks = 2;

    public static readonly string[] ModeNames = ["office", "game", "beast"];
    /// <summary>CPU 配置键（与 AppState.CpuConfigKeys / presets.cpu.profiles 一致）。</summary>
    public static readonly string[] CpuConfigNames = ["c1", "c2", "c3"];
    private static readonly string[] AcNames = ["any", "plugged", "unplugged"];

    /// <summary>电源计划 GUID 归一成小写 D 格式；不是合法 GUID 给 null。</summary>
    private static string? GuidOrNull(string? raw)
        => raw is not null && Guid.TryParse(raw.Trim(), out var g) ? g.ToString("D") : null;

    /// <summary>
    /// 配置被整份替换后，当前生效的规则能否原样保持：新配置仍开启、同 id 的规则仍启用，
    /// 且动作与 <c>restore</c> 都没变。为 false 时调用方应先按旧规则还档，再按新配置重新评估
    /// （关闭总开关、禁用/删除/改动生效中的规则都属于这种）。
    /// </summary>
    public bool KeepsActive(AutomationRule active)
    {
        ArgumentNullException.ThrowIfNull(active);
        if (!Enabled) return false;
        return Rules.FirstOrDefault(r => r.Id == active.Id) is { Enabled: true } next
               && next.SameEffects(active);
    }

    public static AutomationConfig Parse(JsonNode? node)
    {
        if (node is not JsonObject root) return new(false, []);
        var enabled = Bool(root["enabled"]);
        var rules = new List<AutomationRule>();
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var index = 0;
        if (root["rules"] is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject r) continue;
                index++;
                if (rules.Count >= MaxRules) break;
                var id = Str(r["id"]);
                if (string.IsNullOrWhiteSpace(id)) id = $"rule-{index}";
                id = id.Trim();
                if (!ids.Add(id))
                {
                    // 加后缀后仍可能撞上后面某条的原始 id（例如已有 rule-2-2 时第 2 条重名），
                    // 继续往后找唯一后缀：状态机按 id 记生效规则，重复 id 会让两条规则串档。
                    var suffix = index;
                    while (!ids.Add($"{id}-{suffix}")) suffix++;
                    id = $"{id}-{suffix}";
                }
                var name = Str(r["name"]);
                if (string.IsNullOrWhiteSpace(name)) name = id;
                var when = r["when"] as JsonObject;
                var ac = Str(when?["ac"])?.ToLowerInvariant();
                if (ac is null || !AcNames.Contains(ac)) ac = "any";
                var processes = new List<string>();
                if (when?["processes"] is JsonArray procs)
                    foreach (var p in procs)
                    {
                        var n = Str(p);
                        if (!string.IsNullOrWhiteSpace(n) && processes.Count < MaxProcesses) processes.Add(n.Trim());
                    }
                var then = r["then"] as JsonObject;
                var mode = Str(then?["mode"])?.ToLowerInvariant();
                if (mode is not null && !ModeNames.Contains(mode)) mode = null;
                int? brightness = null;
                if (Num(then?["brightness"]) is { } bd && bd >= 0 && bd <= 100)
                    brightness = (int)Math.Round(bd);
                var cpuConfig = Str(then?["cpu_config"])?.Trim().ToLowerInvariant();
                if (cpuConfig is not null && !CpuConfigNames.Contains(cpuConfig)) cpuConfig = null;
                var powerPlan = GuidOrNull(Str(then?["power_plan"]));
                rules.Add(new AutomationRule(id, name.Trim(), Bool(r["enabled"], true), ac, processes,
                    mode, brightness, Bool(r["restore"], true), cpuConfig, powerPlan));
            }
        }
        return new(enabled, rules);
    }

    /// <summary>接口写入用：任何不合法字段都拒绝，不静默改值。</summary>
    public static AutomationConfig? ParseStrict(JsonNode? node, out string? error)
    {
        error = null;
        if (node is not JsonObject root) { error = "body 必须是 JSON 对象"; return null; }
        var enabled = false;
        if (root.TryGetPropertyValue("enabled", out var en) && en is not null)
        {
            if (en is not JsonValue ev || !ev.TryGetValue<bool>(out enabled))
            { error = "enabled 必须是 true / false"; return null; }
        }
        var rules = new List<AutomationRule>();
        if (root.TryGetPropertyValue("rules", out var rn) && rn is not null)
        {
            if (rn is not JsonArray arr) { error = "rules 必须是数组"; return null; }
            if (arr.Count > MaxRules) { error = $"rules 最多 {MaxRules} 条"; return null; }
            var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < arr.Count; i++)
            {
                var where = $"rules[{i}]";
                if (arr[i] is not JsonObject r) { error = $"{where} 必须是对象"; return null; }
                var id = Str(r["id"]);
                if (string.IsNullOrWhiteSpace(id)) id = $"rule-{i + 1}";
                id = id.Trim();
                if (id.Length > 64) { error = $"{where}.id 过长（最多 64 字）"; return null; }
                if (!ids.Add(id)) { error = $"{where}.id 重复：{id}"; return null; }
                var name = Str(r["name"]);
                if (string.IsNullOrWhiteSpace(name)) name = id;
                name = name.Trim();
                if (name.Length > 80) { error = $"{where}.name 过长（最多 80 字）"; return null; }

                var ruleEnabled = true;
                if (r.TryGetPropertyValue("enabled", out var ren) && ren is not null)
                {
                    if (ren is not JsonValue rev || !rev.TryGetValue<bool>(out ruleEnabled))
                    { error = $"{where}.enabled 必须是 true / false"; return null; }
                }

                var ac = "any";
                var processes = new List<string>();
                if (r.TryGetPropertyValue("when", out var wn) && wn is not null)
                {
                    if (wn is not JsonObject when) { error = $"{where}.when 必须是对象"; return null; }
                    if (when.TryGetPropertyValue("ac", out var acn) && acn is not null)
                    {
                        var raw = Str(acn)?.ToLowerInvariant();
                        if (raw is null || !AcNames.Contains(raw))
                        { error = $"{where}.when.ac 只接受 any / plugged / unplugged"; return null; }
                        ac = raw;
                    }
                    if (when.TryGetPropertyValue("processes", out var pn) && pn is not null)
                    {
                        if (pn is not JsonArray procs) { error = $"{where}.when.processes 必须是数组"; return null; }
                        if (procs.Count > MaxProcesses) { error = $"{where}.when.processes 最多 {MaxProcesses} 个"; return null; }
                        foreach (var p in procs)
                        {
                            var n = Str(p)?.Trim();
                            if (string.IsNullOrWhiteSpace(n)) { error = $"{where}.when.processes 不能含空项"; return null; }
                            if (!processes.Contains(n, StringComparer.OrdinalIgnoreCase)) processes.Add(n);
                        }
                    }
                }

                string? mode = null;
                int? brightness = null;
                string? cpuConfig = null;
                string? powerPlan = null;
                if (r.TryGetPropertyValue("then", out var tn) && tn is not null)
                {
                    if (tn is not JsonObject then) { error = $"{where}.then 必须是对象"; return null; }
                    if (then.TryGetPropertyValue("mode", out var mn) && mn is not null)
                    {
                        var raw = Str(mn)?.ToLowerInvariant();
                        if (raw is null || !ModeNames.Contains(raw))
                        { error = $"{where}.then.mode 只接受 office / game / beast"; return null; }
                        mode = raw;
                    }
                    if (then.TryGetPropertyValue("brightness", out var bn) && bn is not null)
                    {
                        if (Num(bn) is not { } bd || bd != Math.Round(bd) || bd < 0 || bd > 100)
                        { error = $"{where}.then.brightness 只接受 0~100 的整数"; return null; }
                        brightness = (int)bd;
                    }
                    if (then.TryGetPropertyValue("cpu_config", out var cn) && cn is not null)
                    {
                        var raw = Str(cn)?.Trim().ToLowerInvariant();
                        if (raw is null || !CpuConfigNames.Contains(raw))
                        { error = $"{where}.then.cpu_config 只接受 c1 / c2 / c3"; return null; }
                        cpuConfig = raw;
                    }
                    if (then.TryGetPropertyValue("power_plan", out var pn) && pn is not null)
                    {
                        if (GuidOrNull(Str(pn)) is not { } guid)
                        { error = $"{where}.then.power_plan 必须是电源计划 GUID"; return null; }
                        powerPlan = guid;
                    }
                    // 未知字段不在这里报错：旧配置/手写 JSON 里的多余键由解析忽略，与 Parse 的宽容口径一致。
                }
                if (mode is null && brightness is null && cpuConfig is null && powerPlan is null)
                { error = $"{where}.then 至少要有一个动作（mode / brightness / cpu_config / power_plan）"; return null; }

                var restore = true;
                if (r.TryGetPropertyValue("restore", out var rsn) && rsn is not null)
                {
                    if (rsn is not JsonValue rsv || !rsv.TryGetValue<bool>(out restore))
                    { error = $"{where}.restore 必须是 true / false"; return null; }
                }
                rules.Add(new AutomationRule(id, name, ruleEnabled, ac, processes, mode, brightness, restore,
                    cpuConfig, powerPlan));
            }
        }
        return new AutomationConfig(enabled, rules);
    }

    public JsonObject ToJson()
    {
        var arr = new JsonArray();
        foreach (var r in Rules)
        {
            var procs = new JsonArray();
            foreach (var p in r.Processes) procs.Add(p);
            arr.Add(new JsonObject
            {
                ["id"] = r.Id,
                ["name"] = r.Name,
                ["enabled"] = r.Enabled,
                ["when"] = new JsonObject { ["ac"] = r.Ac, ["processes"] = procs },
                ["then"] = new JsonObject
                {
                    ["mode"] = r.Mode,
                    ["brightness"] = r.Brightness,
                    ["cpu_config"] = r.CpuConfig,
                    ["power_plan"] = r.PowerPlan,
                },
                ["restore"] = r.Restore,
            });
        }
        return new JsonObject { ["enabled"] = Enabled, ["rules"] = arr };
    }

    private static bool Bool(JsonNode? node, bool fallback = false)
        => node is JsonValue v && v.TryGetValue<bool>(out var b) ? b : fallback;

    private static string? Str(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>
    /// 读 JSON 数值：内存 JsonObject 里存的是 CLR int/long/double，从文本解析的是 JsonElement，
    /// 而 JsonValue.TryGetValue 不做数值类型转换 —— 两条路径都要接住，否则刚写进内存的亮度会被读成 null。
    /// </summary>
    private static double? Num(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return double.IsFinite(d) ? d : null;
        if (v.TryGetValue<long>(out var l)) return l;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<decimal>(out var m)) return (double)m;
        return null;
    }
}

public enum AutomationDecisionKind { None, Apply, Restore, Clear }

public sealed record AutomationDecision(AutomationDecisionKind Kind, AutomationRule? Rule = null);

/// <summary>
/// 纯逻辑状态机：连续 <see cref="AutomationConfig.HoldTicks"/> 拍命中同一条规则才生效，
/// 失配后连续同样拍数才退出（防止进程启动器/电源读数抖动导致来回切档）。
/// 规则按列表顺序取第一条匹配的；配置关闭或规则不再匹配时，按规则的 restore 决定是否还档。
/// </summary>
public sealed class AutomationEngine
{
    private string? _activeId;
    private string? _candidateId;
    private int _candidateTicks;

    public string? ActiveRuleId => _activeId;

    public static AutomationRule? Match(AutomationConfig cfg, bool? acPlugged, IReadOnlyList<string> running)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        foreach (var r in cfg.Rules)
        {
            if (!r.Enabled) continue;
            if (r.Ac == "plugged" && acPlugged != true) continue;
            if (r.Ac == "unplugged" && acPlugged != false) continue;
            if (r.Processes.Count > 0 && !ProcessLinkPolicy.Matches(running, r.Processes)) continue;
            return r;
        }
        return null;
    }

    public AutomationDecision Tick(AutomationConfig cfg, bool? acPlugged, IReadOnlyList<string> running)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        if (!cfg.Enabled)
        {
            if (_activeId is null) { Reset(); return new(AutomationDecisionKind.None); }
            var active = cfg.Rules.FirstOrDefault(r => r.Id == _activeId);
            Reset();
            return active is { Restore: true }
                ? new(AutomationDecisionKind.Restore, active)
                : new(AutomationDecisionKind.Clear, active);
        }

        var match = Match(cfg, acPlugged, running);
        var matchId = match?.Id;
        if (matchId != _candidateId)
        {
            _candidateId = matchId;
            _candidateTicks = 1;
        }
        else
        {
            _candidateTicks++;
        }

        if (matchId == _activeId) return new(AutomationDecisionKind.None);
        if (_candidateTicks < AutomationConfig.HoldTicks) return new(AutomationDecisionKind.None);

        var previous = _activeId;
        var previousRule = previous is null ? null : cfg.Rules.FirstOrDefault(r => r.Id == previous);
        _activeId = matchId;
        _candidateTicks = 0;

        if (match is not null) return new(AutomationDecisionKind.Apply, match);
        return previousRule is { Restore: true }
            ? new(AutomationDecisionKind.Restore, previousRule)
            : new(AutomationDecisionKind.Clear, previousRule);
    }

    public void Reset()
    {
        _activeId = null;
        _candidateId = null;
        _candidateTicks = 0;
    }
}
