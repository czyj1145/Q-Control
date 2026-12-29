using System.Text.Json.Serialization;

namespace QControl.App.Http.Contract;

public sealed class AutomationRuleWhenDto
{
    [JsonPropertyName("ac")] public string? Ac { get; init; }
    [JsonPropertyName("processes")] public List<string>? Processes { get; init; }
}

public sealed class AutomationRuleThenDto
{
    [JsonPropertyName("mode")] public string? Mode { get; init; }
    [JsonPropertyName("brightness")] public int? Brightness { get; init; }
    [JsonPropertyName("cpu_config")] public string? CpuConfig { get; init; }
    [JsonPropertyName("power_plan")] public string? PowerPlan { get; init; }
}

public sealed class AutomationRuleDto
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("enabled")] public bool? Enabled { get; init; }
    [JsonPropertyName("when")] public AutomationRuleWhenDto? When { get; init; }
    [JsonPropertyName("then")] public AutomationRuleThenDto? Then { get; init; }
    [JsonPropertyName("restore")] public bool? Restore { get; init; }
}

/// <summary>GET /api/automation：自动化规则配置 + 运行态。</summary>
public sealed class AutomationDto
{
    [JsonPropertyName("ok")] public bool? Ok { get; init; }
    [JsonPropertyName("enabled")] public bool? Enabled { get; init; }
    [JsonPropertyName("active_rule_id")] public string? ActiveRuleId { get; init; }
    [JsonPropertyName("last_event")] public string? LastEvent { get; init; }
    [JsonPropertyName("last_error")] public string? LastError { get; init; }
    [JsonPropertyName("rules")] public List<AutomationRuleDto>? Rules { get; init; }
}
