namespace QControl.Core.Power;

/// <summary>
/// 进程名归一与「自动切档是否该还回原档」的纯判定（可单测）。
/// 两处共用：
///   · 自定义自动化规则（<c>presets.perf.automation</c>）的进程匹配；
///   · 拔电自动切档（<c>presets.perf.auto_office_on_battery</c>）开机崩溃恢复的还档判定。
/// </summary>
public static class ProcessLinkPolicy
{
    /// <summary>目标进程是否在跑。比较时忽略大小写与 `.exe` 后缀（用户在配置里两种写法都有）。</summary>
    public static bool Matches(IEnumerable<string> running, IReadOnlyList<string> wanted)
    {
        foreach (var raw in wanted)
        {
            var name = NormalizedSpan(raw);
            if (name.Length == 0) continue;

            foreach (var r in running)
            {
                if (NormalizedSpan(r).Equals(name, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 前台窗口所属进程是否在名单里（与 <see cref="Matches"/> 同一归一口径：去路径、.exe 与大小写）。
    /// <paramref name="running"/> 为 null（拿不到前台进程）一律不命中，与「读不到读数 = 条件不满足」同纪律。
    /// </summary>
    public static bool MatchesForeground(string? running, IReadOnlyList<string> wanted)
    {
        if (running is null || wanted.Count == 0) return false;
        var name = NormalizedSpan(running);
        if (name.Length == 0) return false;
        foreach (var raw in wanted)
        {
            var w = NormalizedSpan(raw);
            if (w.Length == 0) continue;
            if (name.Equals(w, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    /// <summary>去掉路径、`.exe` 与首尾空白。</summary>
    public static string Normalize(string? name) => NormalizedSpan(name).ToString();

    private static ReadOnlySpan<char> NormalizedSpan(string? name)
    {
        var n = name.AsSpan().Trim().Trim("\"'"); // 从任务管理器复制的路径常带引号
        var slash = n.LastIndexOfAny('\\', '/');
        if (slash >= 0) n = n[(slash + 1)..];
        if (n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) n = n[..^4];
        return n.Trim();
    }

    /// <summary>
    /// 恢复目标：只在"当前档位还是我们自己切过去的那一档"时才恢复。
    /// 用户中途自己换了档 ⇒ 说明他有别的打算，别拿旧值覆盖他。
    /// </summary>
    public static string? RestoreTarget(string? current, string? expected, string? previous)
    {
        if (previous is null) return null;
        if (current is null) return previous;              // 读不到当前档：按记录的还回去
        if (string.Equals(current, expected, StringComparison.Ordinal)) return previous;
        return null;
    }
}
