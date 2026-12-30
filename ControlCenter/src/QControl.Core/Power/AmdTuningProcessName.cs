namespace QControl.Core.Power;

/// <summary>
/// 进程名 → 是不是会写 AMD CPU 功耗限值的同类调校工具（纯字符串判定，放在 Core 以便单测）。
///
/// 覆盖：Ryzen Master、RyzenAdj、UXTU（Universal x86 Tuning Utility）、G-Helper。
/// 服务 / 驱动进程（名字含 service / driver）不算：它们自己不会持续下发限值，
/// 算进来会让装过工具的机器一直处于"外部接管"。
/// </summary>
public static class AmdTuningProcessName
{
    /// <summary>命中的工具显示名；null = 不是已知的 AMD 调校工具进程。</summary>
    public static string? ToolName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return null;
        // 去掉空格 / 连字符 / 下划线再比：兼容 "AMD Ryzen Master.exe"、"G-Helper.exe" 这类写法。
        var name = processName.Trim().Replace(" ", "").Replace("-", "").Replace("_", "");
        if (name.Contains("service", StringComparison.OrdinalIgnoreCase)
            || name.Contains("driver", StringComparison.OrdinalIgnoreCase))
            return null;

        if (name.Contains("ryzenmaster", StringComparison.OrdinalIgnoreCase)) return "Ryzen Master";
        if (name.Contains("ryzenadj", StringComparison.OrdinalIgnoreCase)) return "RyzenAdj";
        if (name.Contains("uxtu", StringComparison.OrdinalIgnoreCase)) return "UXTU";
        if (name.Contains("ghelper", StringComparison.OrdinalIgnoreCase)) return "G-Helper";
        return null;
    }

    public static bool IsApp(string? processName) => ToolName(processName) is not null;
}
