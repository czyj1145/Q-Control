namespace QControl.Core.Power;

/// <summary>
/// 进程名 → 是不是 Intel XTU 的程序进程（纯字符串判定，放在 Core 以便单测）。
///
/// 规则：以 `XTU` 开头（不区分大小写），且名字里不含 `service`。
///   · XTU 程序：`XTU.exe`、`XtuUiLauncher.exe` 等 ⇒ 是；
///   · XTU 常驻服务：`XTU3SERVICE.exe`、旧版 `XtuService.exe` ⇒ 否。
///
/// 为什么排除服务（2026-12-16 用户反馈「XTU 接管开不开都显示」）：
///   XTU 装好后服务是 Automatic，开不开界面都在跑；把它算成"XTU 在跑"会让
///   「XTU 接管」标签与 CPU 配置整块置灰永远不消失。真正会改写 MSR 的是程序本身，
///   服务只在程序请求时代为落地。
/// </summary>
public static class XtuProcessName
{
    private const string Prefix = "XTU";
    private const string ServiceMarker = "service";

    /// <summary>这个进程名是不是 XTU 的程序进程（不含常驻服务）。</summary>
    public static bool IsApp(string? processName)
        => !string.IsNullOrEmpty(processName)
            && processName.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
            && !processName.Contains(ServiceMarker, StringComparison.OrdinalIgnoreCase);
}
