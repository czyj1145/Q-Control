using System.Runtime.InteropServices;

namespace QControl.Hal.Sys;

/// <summary>
/// 显示拓扑的**只读**查询（几个屏在显示）。
///
/// <para>
/// 用途只有一个：显卡模式切换前告诉用户"你现在挂着外接屏"。切到集显输出时，
/// 由独显驱动的那块屏会暂时没信号 —— 那不是故障，但屏幕上什么提示都没有时，
/// 用户第一反应是"程序把我屏幕弄坏了"。
/// </para>
///
/// <para>
/// 为什么用 `GetSystemMetrics(SM_CMONITORS)` 而不是 WMI：`Win32_DesktopMonitor`
/// 在多数机器上只回 1 条（不认外接屏），拿它判断等于永远说"没接"。
/// 这个 API 数的是"当前有画面的显示器"，与用户看到的"几个屏"一致，且是纯读、零副作用。
/// </para>
/// <para>
/// ⚠️ 只用来**提示**，不参与放行判定：多屏用户切模式是正常需求，
///    拿它硬拦会把一个正常功能变成"没人能用的功能"。
/// </para>
/// </summary>
public static class DisplayTopology
{
    /// <summary>`SM_CMONITORS`：当前参与显示的显示器数量（含内建屏）。</summary>
    private const int SmCMonitors = 80;

    /// <summary>当前有几个屏在显示；拿不到返回 1（不制造"检测到外接屏"的假象）。</summary>
    public static int MonitorCount()
    {
        try
        {
            var n = GetSystemMetrics(SmCMonitors);
            return n >= 1 ? n : 1;
        }
        catch
        {
            return 1;
        }
    }

    /// <summary>是否有外接屏（显示器数 &gt; 1）。</summary>
    public static bool HasExternal => MonitorCount() > 1;

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);
}
