namespace QControl.Core.Power;

/// <summary>
/// 进程名 → 是不是会写 AMD CPU 功耗限值的同类调校工具（纯字符串判定，放在 Core 以便单测）。
///
/// 覆盖：Ryzen Master、RyzenAdj、UXTU（Universal x86 Tuning Utility）、G-Helper。
/// 只认**进程名开头**（去掉空格 / 连字符 / 下划线后）：`LogHelper.exe`、`LuxTuner.exe`
/// 这类名字里恰好含 `ghelper` / `uxtu` 的无关进程不能误判成外部接管。
/// 服务 / 驱动进程（名字含 service / driver）不算：它们自己不会持续下发限值，
/// 算进来会让装过工具的机器一直处于"外部接管"。
/// </summary>
public static class AmdTuningProcessName
{
    /// <summary>命中的工具显示名；null = 不是已知的 AMD 调校工具进程。</summary>
    public static string? ToolName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        var name = processName.Trim();
        if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        // 去掉空格 / 连字符 / 下划线再比：兼容 "AMD Ryzen Master.exe"、"G-Helper.exe" 这类写法。
        var compact = name.Replace(" ", "").Replace("-", "").Replace("_", "");
        if (compact.Contains("service", StringComparison.OrdinalIgnoreCase)
            || compact.Contains("driver", StringComparison.OrdinalIgnoreCase))
            return null;

        if (compact.StartsWith("ryzenmaster", StringComparison.OrdinalIgnoreCase)
            || compact.StartsWith("amdryzenmaster", StringComparison.OrdinalIgnoreCase)) return "Ryzen Master";
        if (compact.StartsWith("ryzenadj", StringComparison.OrdinalIgnoreCase)) return "RyzenAdj";
        if (compact.StartsWith("uxtu", StringComparison.OrdinalIgnoreCase)) return "UXTU";
        if (compact.StartsWith("ghelper", StringComparison.OrdinalIgnoreCase)) return "G-Helper";
        return null;
    }

    public static bool IsApp(string? processName) => ToolName(processName) is not null;
}
