using System.Text.Json.Nodes;
using QControl.Core.FanCurve;
using QControl.Core.Power;

namespace QControl.Core.Automation;

/// <summary>
/// 一条自定义自动化规则：条件满足时执行模式 / 亮度 / CPU 配置 / 电源计划 / 风扇曲线动作。
/// 所有可选字段缺省为 null = 不改变或不限制。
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
    string? PowerPlan = null,
    int? BatteryMin = null,
    int? BatteryMax = null,
    double? CpuTempOver = null,
    double? GpuTempOver = null,
    int? TempHoldS = null,
    string? FanProfile = null,
    IReadOnlyList<string>? Foreground = null)
{
    /// <summary>前台窗口条件：前台窗口属于这些进程之一才触发（空列表 = 不限；与 Processes 同一归一口径）。</summary>
    public IReadOnlyList<string> Foreground { get; init; } = Foreground ?? [];
    /// <summary>
    /// 动作与恢复开关是否完全一致（名称、条件、启用状态不参与）。
    /// 配置被重新提交时用来判断：当前生效的规则是否还能原样保持，不必先恢复再重来。
    /// </summary>
    public bool SameEffects(AutomationRule other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return string.Equals(Mode, other.Mode, StringComparison.Ordinal)
               && Brightness == other.Brightness
               && string.Equals(CpuConfig, other.CpuConfig, StringComparison.Ordinal)
               && string.Equals(PowerPlan, other.PowerPlan, StringComparison.Ordinal)
               && string.Equals(FanProfile, other.FanProfile, StringComparison.Ordinal)
               && Restore == other.Restore;
    }
}

/// <summary>
/// 自动化规则配置（存在 <c>presets.perf.automation</c>）。
/// 条件之间是 AND：AC 形态、电池电量区间、CPU/GPU 温度持续超阈值、进程名单、前台窗口（为空表示不限制）。
/// </summary>
public sealed record AutomationConfig(bool Enabled, IReadOnlyList<AutomationRule> Rules)
{
    public const int MaxRules = 32;
    public const int MaxProcesses = 32;
    public const int HoldTicks = 2;
    public const int DefaultTempHoldS = 10;
    /// <summary>温度条件退出滞回：低于阈值 3 ℃ 才解除，避免边界来回抖动。</summary>
    public const double TempReleaseHysteresis = 3.0;

    public static readonly string[] ModeNames = ["office", "game", "beast"];
    /// <summary>CPU 配置键（与 AppState.CpuConfigKeys / presets.cpu.profiles 一致）。</summary>
    public static readonly string[] CpuConfigNames = ["c1", "c2", "c3"];
    /// <summary>风扇动作：交回 EC 固件自动曲线，或套用散热页对应性能模式保存的曲线预设。</summary>
    public static readonly string[] FanProfileNames = ["ec", "office", "game", "beast"];
    private static readonly string[] AcNames = ["any", "plugged", "unplugged"];

    /// <summary>电源计划 GUID 归一成小写 D 格式；不是合法 GUID 给 null。</summary>
    private static string? GuidOrNull(string? raw)
        => raw is not null && Guid.TryParse(raw.Trim(), out var g) ? g.ToString("D") : null;

    /// <summary>
    /// 配置被整份替换后，当前生效的规则能否原样保持：新配置仍开启、同 id 的规则仍启用，
    /// 且动作与 <c>restore</c> 都没变。为 false 时调用方应先按旧规则恢复，再按新配置重新评估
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
                var foreground = new List<string>();
                if (when?["foreground"] is JsonArray fgs)
                    foreach (var p in fgs)
                    {
                        var n = Str(p);
                        if (!string.IsNullOrWhiteSpace(n) && foreground.Count < MaxProcesses) foreground.Add(n.Trim());
                    }
                int? batteryMin = null, batteryMax = null, tempHoldS = null;
                double? cpuTempOver = null, gpuTempOver = null;
                if (Num(when?["battery_min"]) is { } bmin && bmin >= 0 && bmin <= 100)
                    batteryMin = (int)Math.Round(bmin);
                if (Num(when?["battery_max"]) is { } bmax && bmax >= 0 && bmax <= 100)
                    batteryMax = (int)Math.Round(bmax);
                if (batteryMin is { } mn && batteryMax is { } mx && mn > mx) batteryMax = null;
                if (Num(when?["cpu_temp_over"]) is { } cto && cto >= 30 && cto <= 110)
                    cpuTempOver = Math.Round(cto, 1);
                if (Num(when?["gpu_temp_over"]) is { } gto && gto >= 30 && gto <= 110)
                    gpuTempOver = Math.Round(gto, 1);
                if (Num(when?["temp_hold_s"]) is { } ths && ths >= 1 && ths <= 60)
                    tempHoldS = (int)Math.Round(ths);
                if (cpuTempOver is null && gpuTempOver is null) tempHoldS = null;
                else tempHoldS ??= DefaultTempHoldS;

                var then = r["then"] as JsonObject;
                var mode = Str(then?["mode"])?.ToLowerInvariant();
                if (mode is not null && !ModeNames.Contains(mode)) mode = null;
                int? brightness = null;
                if (Num(then?["brightness"]) is { } bd && bd >= 0 && bd <= 100)
                    brightness = (int)Math.Round(bd);
                var cpuConfig = Str(then?["cpu_config"])?.Trim().ToLowerInvariant();
                if (cpuConfig is not null && !CpuConfigNames.Contains(cpuConfig)) cpuConfig = null;
                var powerPlan = GuidOrNull(Str(then?["power_plan"]));
                var fanProfile = Str(then?["fan"])?.Trim().ToLowerInvariant();
                if (fanProfile is not null && !FanProfileNames.Contains(fanProfile)) fanProfile = null;
                rules.Add(new AutomationRule(id, name.Trim(), Bool(r["enabled"], true), ac, processes,
                    mode, brightness, Bool(r["restore"], true), cpuConfig, powerPlan,
                    batteryMin, batteryMax, cpuTempOver, gpuTempOver, tempHoldS, fanProfile, foreground));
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
                var foreground = new List<string>();
                int? batteryMin = null, batteryMax = null, tempHoldS = null;
                double? cpuTempOver = null, gpuTempOver = null;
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
                    if (when.TryGetPropertyValue("foreground", out var fgn) && fgn is not null)
                    {
                        if (fgn is not JsonArray fgs) { error = $"{where}.when.foreground 必须是数组"; return null; }
                        if (fgs.Count > MaxProcesses) { error = $"{where}.when.foreground 最多 {MaxProcesses} 个"; return null; }
                        foreach (var p in fgs)
                        {
                            var n = Str(p)?.Trim();
                            if (string.IsNullOrWhiteSpace(n)) { error = $"{where}.when.foreground 不能含空项"; return null; }
                            if (!foreground.Contains(n, StringComparer.OrdinalIgnoreCase)) foreground.Add(n);
                        }
                    }
                    if (when.TryGetPropertyValue("battery_min", out var bminNode) && bminNode is not null)
                    {
                        if (Num(bminNode) is not { } v || v != Math.Round(v) || v is < 0 or > 100)
                        { error = $"{where}.when.battery_min 只接受 0~100 的整数"; return null; }
                        batteryMin = (int)v;
                    }
                    if (when.TryGetPropertyValue("battery_max", out var bmaxNode) && bmaxNode is not null)
                    {
                        if (Num(bmaxNode) is not { } v || v != Math.Round(v) || v is < 0 or > 100)
                        { error = $"{where}.when.battery_max 只接受 0~100 的整数"; return null; }
                        batteryMax = (int)v;
                    }
                    if (when.TryGetPropertyValue("cpu_temp_over", out var ctoNode) && ctoNode is not null)
                    {
                        if (Num(ctoNode) is not { } v || v is < 30 or > 110)
                        { error = $"{where}.when.cpu_temp_over 只接受 30~110 的数值"; return null; }
                        cpuTempOver = Math.Round(v, 1);
                    }
                    if (when.TryGetPropertyValue("gpu_temp_over", out var gtoNode) && gtoNode is not null)
                    {
                        if (Num(gtoNode) is not { } v || v is < 30 or > 110)
                        { error = $"{where}.when.gpu_temp_over 只接受 30~110 的数值"; return null; }
                        gpuTempOver = Math.Round(v, 1);
                    }
                    if (when.TryGetPropertyValue("temp_hold_s", out var thsNode) && thsNode is not null)
                    {
                        if (Num(thsNode) is not { } v || v != Math.Round(v) || v is < 1 or > 60)
                        { error = $"{where}.when.temp_hold_s 只接受 1~60 的整数"; return null; }
                        tempHoldS = (int)v;
                    }
                    if (batteryMin is { } mn && batteryMax is { } mx && mn > mx)
                    { error = $"{where}.when.battery_min 不能高于 battery_max"; return null; }
                    if (tempHoldS is not null && cpuTempOver is null && gpuTempOver is null)
                    { error = $"{where}.when.temp_hold_s 需要 cpu_temp_over 或 gpu_temp_over"; return null; }
                }

                string? mode = null;
                int? brightness = null;
                string? cpuConfig = null;
                string? powerPlan = null;
                string? fanProfile = null;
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
                    if (then.TryGetPropertyValue("power_plan", out var pln) && pln is not null)
                    {
                        if (GuidOrNull(Str(pln)) is not { } guid)
                        { error = $"{where}.then.power_plan 必须是电源计划 GUID"; return null; }
                        powerPlan = guid;
                    }
                    if (then.TryGetPropertyValue("fan", out var fn) && fn is not null)
                    {
                        var raw = Str(fn)?.Trim().ToLowerInvariant();
                        if (raw is null || !FanProfileNames.Contains(raw))
                        { error = $"{where}.then.fan 只接受 ec / office / game / beast"; return null; }
                        fanProfile = raw;
                    }
                    // 未知字段不在这里报错：旧配置/手写 JSON 里的多余键由解析忽略，与 Parse 的宽容口径一致。
                }
                if (mode is null && brightness is null && cpuConfig is null && powerPlan is null && fanProfile is null)
                { error = $"{where}.then 至少要有一个动作（mode / brightness / cpu_config / power_plan / fan）"; return null; }

                var restore = true;
                if (r.TryGetPropertyValue("restore", out var rsn) && rsn is not null)
                {
                    if (rsn is not JsonValue rsv || !rsv.TryGetValue<bool>(out restore))
                    { error = $"{where}.restore 必须是 true / false"; return null; }
                }
                rules.Add(new AutomationRule(id, name, ruleEnabled, ac, processes, mode, brightness, restore,
                    cpuConfig, powerPlan, batteryMin, batteryMax, cpuTempOver, gpuTempOver, tempHoldS, fanProfile, foreground));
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
            var fgs = new JsonArray();
            foreach (var p in r.Foreground) fgs.Add(p);
            arr.Add(new JsonObject
            {
                ["id"] = r.Id,
                ["name"] = r.Name,
                ["enabled"] = r.Enabled,
                ["when"] = new JsonObject
                {
                    ["ac"] = r.Ac,
                    ["processes"] = procs,
                    ["foreground"] = fgs,
                    ["battery_min"] = r.BatteryMin,
                    ["battery_max"] = r.BatteryMax,
                    ["cpu_temp_over"] = r.CpuTempOver,
                    ["gpu_temp_over"] = r.GpuTempOver,
                    ["temp_hold_s"] = r.TempHoldS,
                },
                ["then"] = new JsonObject
                {
                    ["mode"] = r.Mode,
                    ["brightness"] = r.Brightness,
                    ["cpu_config"] = r.CpuConfig,
                    ["power_plan"] = r.PowerPlan,
                    ["fan"] = r.FanProfile,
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

/// <summary>评估一条规则时的现场读数；null 表示读不到，对应条件不命中。</summary>
public sealed record AutomationContext(
    bool? AcPlugged,
    IReadOnlyList<string> Running,
    int? BatteryPercent = null,
    double? CpuTempC = null,
    double? GpuTempC = null,
    long NowMs = 0,
    string? Foreground = null);

/// <summary>
/// 纯逻辑状态机：连续 <see cref="AutomationConfig.HoldTicks"/> 拍命中同一条规则才生效，
/// 失配后连续同样拍数才退出（防止进程启动器/电源读数抖动导致来回切换模式）。
/// 温度条件另需连续超过阈值达到 <c>temp_hold_s</c>，并带 3 ℃ 退出滞回。
/// 规则按列表顺序取第一条匹配的；配置关闭或规则不再匹配时，按规则的 restore 决定是否恢复。
/// </summary>
public sealed class AutomationEngine
{
    private sealed class TempHoldState
    {
        public long? SinceMs;
        public bool Hot;
    }

    private string? _activeId;
    private string? _candidateId;
    private int _candidateTicks;
    private readonly Dictionary<string, TempHoldState> _tempHolds = new(StringComparer.Ordinal);

    public string? ActiveRuleId => _activeId;

    public static AutomationRule? Match(AutomationConfig cfg, bool? acPlugged, IReadOnlyList<string> running)
        => Match(cfg, new AutomationContext(acPlugged, running));

    /// <summary>无状态匹配：温度条件按瞬时阈值判定；持续时长由 <see cref="Tick"/> 的引擎状态把关。</summary>
    public static AutomationRule? Match(AutomationConfig cfg, AutomationContext ctx)
        => Match(cfg, ctx, null);

    private static AutomationRule? Match(AutomationConfig cfg, AutomationContext ctx,
                                         Dictionary<string, TempHoldState>? holds)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(ctx);
        foreach (var r in cfg.Rules)
        {
            if (!r.Enabled) continue;
            if (r.Ac == "plugged" && ctx.AcPlugged != true) continue;
            if (r.Ac == "unplugged" && ctx.AcPlugged != false) continue;
            if (r.BatteryMin is { } bmin && (ctx.BatteryPercent is null || ctx.BatteryPercent < bmin)) continue;
            if (r.BatteryMax is { } bmax && (ctx.BatteryPercent is null || ctx.BatteryPercent > bmax)) continue;
            if (r.Processes.Count > 0 && !ProcessLinkPolicy.Matches(ctx.Running, r.Processes)) continue;
            if (r.Foreground.Count > 0 && !ProcessLinkPolicy.MatchesForeground(ctx.Foreground, r.Foreground)) continue;
            if (!TempSatisfied(r, ctx, holds)) continue;
            return r;
        }
        return null;
    }

    /// <summary>
    /// 温度判据：任一已设通道超过阈值并连续保持 <c>temp_hold_s</c> 才命中；
    /// 命中后要降到「阈值 - 滞回」以下才解除，避免贴着阈值来回切换模式。
    /// 读不到温度或读数越界（与 Core/Safety 同源）一律当作未命中。
    /// <paramref name="holds"/> 为 null 时只做瞬时判定（静态 Match 用）。
    /// </summary>
    private static bool TempSatisfied(AutomationRule rule, AutomationContext ctx,
                                      Dictionary<string, TempHoldState>? holds)
    {
        if (rule.CpuTempOver is null && rule.GpuTempOver is null) return true;
        var cpuValid = ctx.CpuTempC is { } c && ValidTemp(c);
        var gpuValid = ctx.GpuTempC is { } g && ValidTemp(g);
        var cpuOver = rule.CpuTempOver is { } ct && cpuValid && ctx.CpuTempC!.Value > ct;
        var gpuOver = rule.GpuTempOver is { } gt && gpuValid && ctx.GpuTempC!.Value > gt;
        if (holds is null) return cpuOver || gpuOver;

        var state = holds.TryGetValue(rule.Id, out var s) ? s : holds[rule.Id] = new TempHoldState();
        if (state.Hot)
        {
            // 热态只在两路都回落到各自的滞回线以下时解除
            var stillHot = rule.CpuTempOver is { } ct2 && cpuValid
                           && ctx.CpuTempC!.Value > ct2 - AutomationConfig.TempReleaseHysteresis
                           || rule.GpuTempOver is { } gt2 && gpuValid
                           && ctx.GpuTempC!.Value > gt2 - AutomationConfig.TempReleaseHysteresis;
            if (stillHot) return true;
            state.Hot = false;
            state.SinceMs = null;
            return false;
        }

        if (!cpuOver && !gpuOver)
        {
            state.SinceMs = null;
            return false;
        }

        state.SinceMs ??= ctx.NowMs;
        var holdMs = (rule.TempHoldS ?? AutomationConfig.DefaultTempHoldS) * 1000L;
        if (ctx.NowMs - state.SinceMs.Value < holdMs) return false;
        state.Hot = true;
        return true;
    }

    private static bool ValidTemp(double t)
        => double.IsFinite(t) && t > FanCurveEngine.TempValidLo && t < FanCurveEngine.TempValidHi;

    public AutomationDecision Tick(AutomationConfig cfg, bool? acPlugged, IReadOnlyList<string> running)
        => Tick(cfg, new AutomationContext(acPlugged, running));

    public AutomationDecision Tick(AutomationConfig cfg, AutomationContext ctx)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        ArgumentNullException.ThrowIfNull(ctx);
        PruneTempHolds(cfg);
        if (!cfg.Enabled)
        {
            if (_activeId is null) { Reset(); return new(AutomationDecisionKind.None); }
            var active = cfg.Rules.FirstOrDefault(r => r.Id == _activeId);
            Reset();
            return active is { Restore: true }
                ? new(AutomationDecisionKind.Restore, active)
                : new(AutomationDecisionKind.Clear, active);
        }

        var match = Match(cfg, ctx, _tempHolds);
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

    /// <summary>规则被删除或不再含温度条件时清掉残留计时，避免字典随编辑次数增长。</summary>
    private void PruneTempHolds(AutomationConfig cfg)
    {
        if (_tempHolds.Count == 0) return;
        var valid = cfg.Rules.Where(r => r.CpuTempOver is not null || r.GpuTempOver is not null)
            .Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var key in _tempHolds.Keys.Where(k => !valid.Contains(k)).ToList()) _tempHolds.Remove(key);
    }

    public void Reset()
    {
        _activeId = null;
        _candidateId = null;
        _candidateTicks = 0;
        _tempHolds.Clear();
    }
}
