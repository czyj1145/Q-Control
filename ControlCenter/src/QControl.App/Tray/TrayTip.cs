namespace QControl.App.Tray;

/// <summary>
/// 托盘悬停提示的**文案拼装**（纯函数，可单测；Win32 侧在 <see cref="TrayIcon.SetTip"/>）。
///
/// <para>
/// 为什么要有它：托盘是这台机器上唯一"不用开窗口就一直在"的入口。以前悬停只显示
/// 应用名 —— 想知道温度得开界面，等于逼着用户多一步。现在第二行放温度、性能模式
/// 与活动告警，悬停一眼看清；告警在最前，因为那才是最需要被看见的。
/// </para>
///
/// <para>
/// ⚠️ szTip 上限 127 字符（<see cref="TrayIcon.SetTip"/> 里截断，这里也主动控制长度）：
/// 拼装按"告警 → 温度 → 模式"的优先级来，空间不够时先丢模式 —— 模式在界面里
/// 随处可见，告警丢了才是真的丢。
/// </para>
/// </summary>
internal static class TrayTip
{
    /// <summary>
    /// 拼一条悬停提示。两行：第一行应用名（托盘悬停的惯例），第二行状态。
    /// <paramref name="perfModeKey"/> 是 <c>presets.perf</c> 的模式键
    /// （office / game / beast），认不出的键原样显示 —— 不猜。
    /// </summary>
    /// <param name="activeAlarmTitles">当前仍成立的告警标题（已按严重度排序）。</param>
    public static string Build(double? cpuC, double? gpuC, string? perfModeKey,
                               IReadOnlyList<string> activeAlarmTitles)
    {
        var head = Loc.T("Q-Control 控制中心");

        var parts = new List<string>(4);

        // 告警最前：用户悬停大多是因为"刚才那条通知说有事"
        if (activeAlarmTitles.Count > 0)
            parts.Add("⚠ " + string.Join("、", activeAlarmTitles));

        // 温度：没有可信读数就整段不写（与界面的"取不到即隐藏"同一口径，不显示占位值）
        if (cpuC is { } c) parts.Add($"CPU {c:0.#} ℃");
        if (gpuC is { } g) parts.Add($"GPU {g:0.#} ℃");

        if (perfModeKey is { } k && k.Length > 0)
            parts.Add(ModeLabel(k));

        var line = string.Join(" · ", parts);
        if (line.Length == 0) return head;

        // 第二行预算 110 字符：应用名（14）+ 换行 + 110 ≤ szTip 的 127 上限，
        // 保证 SetTip 永远不用再截（截了会切在半截词上）。
        var second = line.Length <= 110 ? line : TruncateTo(line, 110, parts);
        return head + "\n" + second;
    }

    private static string ModeLabel(string key) => key switch
    {
        "office" => Loc.T("办公"),
        "game" => Loc.T("游戏"),
        "beast" => Loc.T("狂暴"),
        _ => key,
    };

    /// <summary>空间不够时的降级：只保留告警与温度两段（模式丢弃，不截半截词）。</summary>
    private static string TruncateTo(string full, int max, List<string> parts)
    {
        // parts 顺序 = 告警 · CPU · GPU · 模式；丢尾部直到放得下
        for (var keep = parts.Count - 1; keep >= 1; keep--)
        {
            var candidate = string.Join(" · ", parts.Take(keep));
            if (candidate.Length <= max) return candidate;
        }
        return full[..max];
    }
}
