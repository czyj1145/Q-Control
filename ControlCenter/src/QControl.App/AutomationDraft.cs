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
    /// <summary>前台窗口条件：前台窗口属于这些进程之一才触发；空列表 = 不限。</summary>
    public List<string> Foreground { get; set; } = [];
    /// <summary>null = 不改变性能模式。</summary>
    public string? Mode { get; set; }
    /// <summary>null = 不改变屏幕亮度。</summary>
    public int? Brightness { get; set; }
    /// <summary>null = 不改变 CPU 配置（c1 / c2 / c3）。</summary>
    public string? CpuConfig { get; set; }
    /// <summary>null = 不改变 Windows 电源计划；值是归一化后的小写 GUID。</summary>
    public string? PowerPlan { get; set; }
    /// <summary>电池电量下限（含）；null = 不限。</summary>
    public int? BatteryMin { get; set; }
    /// <summary>电池电量上限（含）；null = 不限。</summary>
    public int? BatteryMax { get; set; }
    /// <summary>CPU 温度持续超过该值（℃）；null = 不限。</summary>
    public double? CpuTempOver { get; set; }
    /// <summary>GPU 温度持续超过该值（℃）；null = 不限。</summary>
    public double? GpuTempOver { get; set; }
    /// <summary>温度条件需持续满足的秒数；有温度阈值时缺省 10 秒。</summary>
    public int? TempHoldS { get; set; }
    /// <summary>null = 不改变风扇；ec = 交回 EC 自动曲线；office/game/beast = 套用该模式的曲线预设。</summary>
    public string? FanProfile { get; set; }
    public bool Restore { get; set; } = true;

    public static string? NormalizeGuid(string? raw)
        => raw is not null && Guid.TryParse(raw.Trim(), out var g) ? g.ToString("D") : null;

    public static AutomationDraft From(AutomationRuleDto dto)
    {
        var batteryMin = dto.When?.BatteryMin is { } mn && mn is >= 0 and <= 100 ? mn : (int?)null;
        var batteryMax = dto.When?.BatteryMax is { } mx && mx is >= 0 and <= 100 ? mx : (int?)null;
        // 与 AutomationConfig.Parse 同口径：下限高于上限时丢弃上限
        if (batteryMin is not null && batteryMax is not null && batteryMin > batteryMax) batteryMax = null;
        var cpuTempOver = dto.When?.CpuTempOver is { } ct && double.IsFinite(ct) && ct is >= 30 and <= 110
            ? Math.Round(ct, 1) : (double?)null;
        var gpuTempOver = dto.When?.GpuTempOver is { } gt && double.IsFinite(gt) && gt is >= 30 and <= 110
            ? Math.Round(gt, 1) : (double?)null;
        var tempHoldS = dto.When?.TempHoldS is { } th && th is >= 1 and <= 60 ? th : (int?)null;
        if (cpuTempOver is null && gpuTempOver is null) tempHoldS = null;

        return new AutomationDraft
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
            Foreground = dto.When?.Foreground?
                .Select(p => p?.Trim() ?? "")
                .Where(p => p.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList() ?? [],
            Mode = dto.Then?.Mode is { } m && AutomationConfig.ModeNames.Contains(m) ? m : null,
            Brightness = dto.Then?.Brightness is { } b && b is >= 0 and <= 100 ? b : null,
            CpuConfig = dto.Then?.CpuConfig is { } c && AutomationConfig.CpuConfigNames.Contains(c) ? c : null,
            PowerPlan = NormalizeGuid(dto.Then?.PowerPlan),
            BatteryMin = batteryMin,
            BatteryMax = batteryMax,
            CpuTempOver = cpuTempOver,
            GpuTempOver = gpuTempOver,
            TempHoldS = tempHoldS,
            FanProfile = dto.Then?.FanProfile is { } f && AutomationConfig.FanProfileNames.Contains(f.Trim().ToLowerInvariant())
                ? f.Trim().ToLowerInvariant() : null,
            Restore = dto.Restore ?? true,
        };
    }

    public AutomationDraft Clone() => new()
    {
        Id = Id,
        Name = Name,
        Enabled = Enabled,
        Ac = Ac,
        Processes = [.. Processes],
        Foreground = [.. Foreground],
        Mode = Mode,
        Brightness = Brightness,
        CpuConfig = CpuConfig,
        PowerPlan = PowerPlan,
        BatteryMin = BatteryMin,
        BatteryMax = BatteryMax,
        CpuTempOver = CpuTempOver,
        GpuTempOver = GpuTempOver,
        TempHoldS = TempHoldS,
        FanProfile = FanProfile,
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
        When = new AutomationRuleWhenDto
        {
            Ac = Ac,
            Processes = [.. Processes],
            Foreground = [.. Foreground],
            BatteryMin = BatteryMin,
            BatteryMax = BatteryMax,
            CpuTempOver = CpuTempOver,
            GpuTempOver = GpuTempOver,
            TempHoldS = TempHoldS,
        },
        Then = new AutomationRuleThenDto
        {
            Mode = Mode,
            Brightness = Brightness,
            CpuConfig = CpuConfig,
            PowerPlan = PowerPlan,
            FanProfile = FanProfile,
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
            ["foreground"] = new JsonArray(Foreground.Select(p => (JsonNode?)p).ToArray()),
            ["battery_min"] = BatteryMin,
            ["battery_max"] = BatteryMax,
            ["cpu_temp_over"] = CpuTempOver,
            ["gpu_temp_over"] = GpuTempOver,
            ["temp_hold_s"] = TempHoldS,
        },
        ["then"] = new JsonObject
        {
            ["mode"] = Mode,
            ["brightness"] = Brightness,
            ["cpu_config"] = CpuConfig,
            ["power_plan"] = PowerPlan,
            ["fan"] = FanProfile,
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
        if (Foreground.Count > MaxProcesses) return Loc.T("前台进程名单最多 32 个");
        if (Ac is not ("any" or "plugged" or "unplugged")) return Loc.T("电源条件无效");
        if (Mode is not null && !AutomationConfig.ModeNames.Contains(Mode)) return Loc.T("性能模式无效");
        if (Brightness is { } b && b is < 0 or > 100) return Loc.T("亮度必须在 0 到 100 之间");
        if (CpuConfig is not null && !AutomationConfig.CpuConfigNames.Contains(CpuConfig))
            return Loc.T("CPU 配置无效");
        if (PowerPlan is not null && NormalizeGuid(PowerPlan) is null)
            return Loc.T("电源计划无效");
        if (BatteryMin is { } bmin && bmin is < 0 or > 100)
            return Loc.T("电量范围必须在 0 到 100 之间");
        if (BatteryMax is { } bmax && bmax is < 0 or > 100)
            return Loc.T("电量范围必须在 0 到 100 之间");
        if (BatteryMin is { } mn && BatteryMax is { } mx && mn > mx)
            return Loc.T("电量下限不能高于上限");
        if (CpuTempOver is { } ct && (!double.IsFinite(ct) || ct is < 30 or > 110))
            return Loc.T("温度阈值必须在 30 到 110 ℃ 之间");
        if (GpuTempOver is { } gt && (!double.IsFinite(gt) || gt is < 30 or > 110))
            return Loc.T("温度阈值必须在 30 到 110 ℃ 之间");
        if (TempHoldS is { } hs && hs is < 1 or > 60)
            return Loc.T("温度持续时间必须在 1 到 60 秒之间");
        if (TempHoldS is not null && CpuTempOver is null && GpuTempOver is null)
            return Loc.T("温度持续时间需要填写 CPU 或 GPU 温度阈值");
        if (FanProfile is not null && !AutomationConfig.FanProfileNames.Contains(FanProfile))
            return Loc.T("风扇曲线预设无效");
        if (Mode is null && Brightness is null && CpuConfig is null && PowerPlan is null && FanProfile is null)
            return Loc.T("至少要设置一个动作（性能模式、亮度、CPU 配置、电源计划或风扇曲线）");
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
        var bmin = BatteryMin;
        var bmax = BatteryMax;
        if (bmin is not null || bmax is not null)
        {
            when.Add(bmin is { } mn && bmax is { } mx
                ? Loc.T($"电量 {mn}%~{mx}%")
                : bmin is { } lo ? Loc.T($"电量不低于 {lo}%") : Loc.T($"电量不高于 {bmax}%"));
        }
        var hold = TempHoldS ?? AutomationConfig.DefaultTempHoldS;
        if (CpuTempOver is { } ct) when.Add(Loc.T($"CPU 超过 {ct:0.#}℃ 持续 {hold} 秒"));
        if (GpuTempOver is { } gt) when.Add(Loc.T($"GPU 超过 {gt:0.#}℃ 持续 {hold} 秒"));
        if (Processes.Count > 0)
        {
            var head = string.Join(" / ", Processes.Take(3));
            when.Add(Processes.Count > 3
                ? Loc.T($"运行 {head} 等 {Processes.Count} 个进程")
                : Loc.T($"运行 {head}"));
        }
        if (Foreground.Count > 0)
        {
            var fgHead = string.Join(" / ", Foreground.Take(3));
            when.Add(Foreground.Count > 3
                ? Loc.T($"前台 {fgHead} 等 {Foreground.Count} 个进程")
                : Loc.T($"前台 {fgHead}"));
        }

        var then = new List<string>();
        if (Mode is { } m) then.Add(ModeLabel(m));
        if (Brightness is { } b) then.Add(Loc.T($"亮度 {b}%"));
        if (CpuConfig is { } cpu)
            then.Add(Loc.T("CPU：") + (cpuName?.Invoke(cpu) ?? Loc.T(AppState.CpuConfigLabel(cpu))));
        if (PowerPlan is { } plan)
            then.Add(Loc.T("电源计划：") + (planName?.Invoke(plan) ?? plan));
        if (FanProfile is { } fan) then.Add(Loc.T("风扇：") + FanLabel(fan));
        return string.Join(" + ", when) + " → " + string.Join(" · ", then)
               + (Restore ? Loc.T(" · 退出时恢复") : "");
    }

    public static string FanLabel(string? fan) => fan switch
    {
        "ec" => Loc.T("交回 EC 自动曲线"),
        "office" => Loc.T("办公模式曲线"),
        "game" => Loc.T("游戏模式曲线"),
        "beast" => Loc.T("狂暴模式曲线"),
        _ => "",
    };

    public static string ModeLabel(string? mode) => mode switch
    {
        "office" => Loc.T("办公模式"),
        "game" => Loc.T("游戏模式"),
        "beast" => Loc.T("狂暴模式"),
        _ => "",
    };
}
