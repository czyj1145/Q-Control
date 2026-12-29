using System.Text.Json.Nodes;
using QControl.App.Http.Contract;
using QControl.Core.Automation;
using QControl.Core.Localization;

namespace QControl.App;

/// <summary>
/// 自动化规则的编辑草稿：弹窗表单 ↔ <c>/api/automation</c> JSON 的唯一转换点。
/// 纯逻辑、不碰 UI，<c>QControl.App.Tests</c> 直接单测。
///
/// 保存前先在本地校验一遍（错误文案直接显示在弹窗里）；后端 <see cref="AutomationConfig.ParseStrict"/>
/// 仍会再验一次 —— 接口也可能被 CLI / HTTP 直接调用，不能只靠界面把关。
/// </summary>
internal sealed class AutomationDraft
{
    public const int MaxRules = AutomationConfig.MaxRules;
    public const int MaxProcesses = AutomationConfig.MaxProcesses;

    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>any / plugged / unplugged。</summary>
    public string Ac { get; set; } = "any";
    public List<string> Processes { get; set; } = [];
    /// <summary>null = 不改变性能模式。</summary>
    public string? Mode { get; set; }
    /// <summary>null = 不改变屏幕亮度。</summary>
    public int? Brightness { get; set; }
    /// <summary>null = 不改变 CPU 配置（c1 / c2 / c3）。</summary>
    public string? CpuConfig { get; set; }
    /// <summary>null = 不改变 Windows 电源计划；值是归一化后的小写 GUID。</summary>
    public string? PowerPlan { get; set; }
    public bool Restore { get; set; } = true;

    public static string? NormalizeGuid(string? raw)
        => raw is not null && Guid.TryParse(raw.Trim(), out var g) ? g.ToString("D") : null;

    public static AutomationDraft From(AutomationRuleDto dto) => new()
    {
        Id = dto.Id ?? "",
        Name = dto.Name ?? "",
        Enabled = dto.Enabled ?? true,
        Ac = dto.When?.Ac is "plugged" or "unplugged" ? dto.When.Ac : "any",
        Processes = dto.When?.Processes?
            .Select(p => p?.Trim() ?? "")
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList() ?? [],
        Mode = dto.Then?.Mode is { } m && AutomationConfig.ModeNames.Contains(m) ? m : null,
        Brightness = dto.Then?.Brightness is { } b && b is >= 0 and <= 100 ? b : null,
        CpuConfig = dto.Then?.CpuConfig is { } c && AutomationConfig.CpuConfigNames.Contains(c) ? c : null,
        PowerPlan = NormalizeGuid(dto.Then?.PowerPlan),
        Restore = dto.Restore ?? true,
    };

    public AutomationDraft Clone() => new()
    {
        Id = Id,
        Name = Name,
        Enabled = Enabled,
        Ac = Ac,
        Processes = [.. Processes],
        Mode = Mode,
        Brightness = Brightness,
        CpuConfig = CpuConfig,
        PowerPlan = PowerPlan,
        Restore = Restore,
    };

    /// <summary>
    /// 按上下移动一条规则的位置（列表顺序 = 优先级，越靠上越先匹配）。
    /// 返回新列表，不改动原列表；下标越界时原样返回（调用方可据此跳过无意义的提交）。
    /// </summary>
    public static List<AutomationDraft> Reorder(IReadOnlyList<AutomationDraft> rules, int index, int delta)
    {
        var next = rules.Select(r => r.Clone()).ToList();
        var to = index + delta;
        if (index < 0 || index >= next.Count || to < 0 || to >= next.Count) return next;
        (next[index], next[to]) = (next[to], next[index]);
        return next;
    }

    /// <summary>新建一条空规则：id 自动避开已有规则（rule-1、rule-2…）。</summary>
    public static AutomationDraft New(IEnumerable<AutomationDraft> existing)
    {
        var used = new HashSet<string>(existing.Select(r => r.Id), StringComparer.OrdinalIgnoreCase);
        var n = 1;
        while (used.Contains($"rule-{n}")) n++;
        return new AutomationDraft
        {
            Id = $"rule-{n}",
            Name = Loc.T($"规则 {n}"),
            Enabled = true,
            Ac = "any",
            Restore = true,
        };
    }

    public AutomationRuleDto ToDto() => new()
    {
        Id = Id,
        Name = Name,
        Enabled = Enabled,
        When = new AutomationRuleWhenDto { Ac = Ac, Processes = [.. Processes] },
        Then = new AutomationRuleThenDto
        {
            Mode = Mode,
            Brightness = Brightness,
            CpuConfig = CpuConfig,
            PowerPlan = PowerPlan,
        },
        Restore = Restore,
    };

    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["name"] = Name,
        ["enabled"] = Enabled,
        ["when"] = new JsonObject
        {
            ["ac"] = Ac,
            ["processes"] = new JsonArray(Processes.Select(p => (JsonNode?)p).ToArray()),
        },
        ["then"] = new JsonObject
        {
            ["mode"] = Mode,
            ["brightness"] = Brightness,
            ["cpu_config"] = CpuConfig,
            ["power_plan"] = PowerPlan,
        },
        ["restore"] = Restore,
    };

    /// <summary>
    /// 文本框里的进程名单：按行 / 逗号 / 分号 / 顿号拆开，去空白、去重（忽略大小写）。
    /// 进程名带不带 <c>.exe</c> 都行 —— 匹配时 <c>ProcessLinkPolicy</c> 会统一归一化。
    /// </summary>
    public static List<string> SplitProcesses(string? text)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return list;
        foreach (var part in text.Split(['\r', '\n', ',', '，', ';', '；', '、'], StringSplitOptions.RemoveEmptyEntries))
        {
            var name = part.Trim();
            if (name.Length == 0) continue;
            if (!list.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
        }
        return list;
    }

    public static string JoinProcesses(IEnumerable<string> processes) => string.Join("\n", processes);

    /// <summary>保存前校验：null = 通过，否则是可直接显示给用户的错误文案。</summary>
    public string? Validate()
    {
        var name = (Name ?? "").Trim();
        if (name.Length == 0) return Loc.T("规则名称不能为空");
        if (name.Length > 80) return Loc.T("规则名称最多 80 个字");
        if (Processes.Count > MaxProcesses) return Loc.T("进程名单最多 32 个");
        if (Ac is not ("any" or "plugged" or "unplugged")) return Loc.T("电源条件无效");
        if (Mode is not null && !AutomationConfig.ModeNames.Contains(Mode)) return Loc.T("性能模式无效");
        if (Brightness is { } b && b is < 0 or > 100) return Loc.T("亮度必须在 0 到 100 之间");
        if (CpuConfig is not null && !AutomationConfig.CpuConfigNames.Contains(CpuConfig))
            return Loc.T("CPU 配置无效");
        if (PowerPlan is not null && NormalizeGuid(PowerPlan) is null)
            return Loc.T("电源计划无效");
        if (Mode is null && Brightness is null && CpuConfig is null && PowerPlan is null)
            return Loc.T("至少要设置一个动作（性能模式、亮度、CPU 配置或电源计划）");
        return null;
    }

    /// <summary>列表里那行摘要：条件 + 动作（如「插电时 + 运行 Game.exe → 游戏模式 · 亮度 80% · 退出时恢复」）。</summary>
    /// <param name="planName">电源计划 GUID → 显示名（拿不到就显示 GUID）。</param>
    /// <param name="cpuName">CPU 配置键 → 显示名（拿不到就显示「配置 1/2/3」）。</param>
    public string Describe(Func<string, string?>? planName = null, Func<string, string?>? cpuName = null)
    {
        var when = new List<string>
        {
            Ac switch
            {
                "plugged" => Loc.T("插电时"),
                "unplugged" => Loc.T("使用电池时"),
                _ => Loc.T("任意电源"),
            },
        };
        if (Processes.Count > 0)
        {
            var head = string.Join(" / ", Processes.Take(3));
            when.Add(Processes.Count > 3
                ? Loc.T($"运行 {head} 等 {Processes.Count} 个进程")
                : Loc.T($"运行 {head}"));
        }

        var then = new List<string>();
        if (Mode is { } m) then.Add(ModeLabel(m));
        if (Brightness is { } b) then.Add(Loc.T($"亮度 {b}%"));
        if (CpuConfig is { } cpu)
            then.Add(Loc.T("CPU：") + (cpuName?.Invoke(cpu) ?? Loc.T(AppState.CpuConfigLabel(cpu))));
        if (PowerPlan is { } plan)
            then.Add(Loc.T("电源计划：") + (planName?.Invoke(plan) ?? plan));
        return string.Join(" + ", when) + " → " + string.Join(" · ", then)
               + (Restore ? Loc.T(" · 退出时恢复") : "");
    }

    public static string ModeLabel(string? mode) => mode switch
    {
        "office" => Loc.T("办公模式"),
        "game" => Loc.T("游戏模式"),
        "beast" => Loc.T("狂暴模式"),
        _ => "",
    };
}
