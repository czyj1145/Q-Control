namespace QControl.Core.Power;

/// <summary>
/// 「自动切档」的判定规则（纯逻辑，单测直接打这里）。
///
/// 两种自动切档共用同一套状态机：
///   · 拔插电源（`presets.perf.auto_office_on_battery`）—— 真源在 <see cref="PowerModePolicy"/>；
///   · 进程联动（`presets.perf.link`）—— 指定进程在跑就切到目标档，退出就还回去。
///
/// 为什么要有"连续 N 拍"而不是一看到就切：游戏启动器/更新器会反复开关子进程，
/// 单拍判定会让档位在两三秒里来回跳（用户感知就是"风扇忽快忽慢"）。
/// 进入要快（10 秒内必须切过去，否则加载画面都过了），退出要慢（游戏退了可能马上重开）。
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

    /// <summary>连续命中够久就该切过去。</summary>
    public static bool ShouldActivate(int consecutiveOn, int holdOnTicks) => consecutiveOn >= Math.Max(1, holdOnTicks);

    /// <summary>连续未命中够久才恢复（防"退到主菜单又进游戏"这种反复）。</summary>
    public static bool ShouldRestore(int consecutiveOff, int holdOffTicks) => consecutiveOff >= Math.Max(1, holdOffTicks);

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
