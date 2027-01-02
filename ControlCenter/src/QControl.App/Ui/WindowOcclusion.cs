using System.Runtime.InteropServices;
using System.Text;

namespace QControl.App.Ui;

/// <summary>
/// 窗口是否被前台窗口整块盖住（全屏游戏 / 最大化窗口盖在上面）。
///
/// <para>
/// 为什么需要：最小化时 <c>Watched()</c> 早已暂停刷新，但**被盖住**的窗口不算最小化 ——
/// 打游戏时控制中心留在全屏游戏后面，界面照样按节拍拉全量快照、更新整页控件、让 WPF 重绘。
/// 看不见的内容继续占用 CPU / GPU 只会和游戏抢资源（GPU 满载时尤其明显）。
/// 判定为被盖住后走与最小化同一条暂停路径：不续全量快照需求（采样回精简档）、不刷新页面；
/// 用户切回窗口（Activated）或把窗口移到别的显示器后立刻恢复。
/// </para>
/// <para>
/// 只认「前台窗口 + 非本进程 + 可见 + 非最小化 + 非分层（透明叠加层）+ 非桌面壳 +
/// 几何上完全覆盖本窗口」；任何一步拿不到都按「没被盖住」处理 —— 宁可多刷一帧，
/// 也不能把用户正在看的界面误判成看不见。
/// </para>
/// </summary>
internal static class WindowOcclusion
{
    private const int GwlExStyle = -20;
    private const long WsExLayered = 0x00080000;
    private const long WsExTopmost = 0x00000008;
    private const int DwmwaCloaked = 14;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out Rect rect);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder buffer, int maxCount);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hWnd, int attribute, out int value, int size);

    /// <summary>这个窗口现在是否被别的程序的前台窗口完全盖住（或被系统隐藏在其他虚拟桌面）。</summary>
    internal static bool IsCovered(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            if (IsCloaked(hwnd)) return true;

            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == hwnd) return false;
            if (!GetWindowRect(hwnd, out var mine) || !GetWindowRect(fg, out var cover)) return false;

            var thread = GetWindowThreadProcessId(fg, out var pid);
            var own = thread != 0 && pid == (uint)Environment.ProcessId;

            var sb = new StringBuilder(64);
            var cls = GetClassName(fg, sb, sb.Capacity) > 0 ? sb.ToString() : null;

            return Decide(mine, cover, own, IsWindowVisible(fg), IsIconic(fg),
                IsLayered(fg), IsTopmost(hwnd), IsTopmost(fg), cls);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>纯判定：输入都是调用方采集好的事实，方便单测（不依赖真实窗口）。</summary>
    internal static bool Decide(Rect window, Rect foreground, bool foregroundOwn, bool foregroundVisible,
        bool foregroundMinimized, bool foregroundLayered, bool windowTopmost, bool foregroundTopmost,
        string? foregroundClass)
    {
        if (foregroundOwn || !foregroundVisible || foregroundMinimized || foregroundLayered) return false;
        if (IsShellClass(foregroundClass)) return false;
        // 本窗口置顶而前台窗口没有置顶时，它盖不住我们。
        if (windowTopmost && !foregroundTopmost) return false;
        return Covers(window, foreground);
    }

    /// <summary>前台窗口的矩形是否完整包住本窗口（贴边相等也算盖住）。</summary>
    internal static bool Covers(Rect window, Rect cover)
        => window.Right > window.Left && window.Bottom > window.Top
           && cover.Left <= window.Left && cover.Top <= window.Top
           && cover.Right >= window.Right && cover.Bottom >= window.Bottom;

    /// <summary>桌面 / 任务栏这类壳窗口即使成了前台，也不代表它盖在我们的窗口上。</summary>
    internal static bool IsShellClass(string? className)
        => className is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "NotifyIconOverflowWindow" or "TaskListThumbnailWnd";

    private static bool IsCloaked(IntPtr hwnd)
    {
        // 其他虚拟桌面 / 被系统挂起的 UWP 窗口：DWM 标记为 cloaked，画面上根本不可见。
        if (DwmGetWindowAttribute(hwnd, DwmwaCloaked, out var cloaked, sizeof(int)) != 0) return false;
        return cloaked != 0;
    }

    private static bool IsLayered(IntPtr hwnd)
        => ((long)GetWindowLongPtr(hwnd, GwlExStyle) & WsExLayered) != 0;

    private static bool IsTopmost(IntPtr hwnd)
        => ((long)GetWindowLongPtr(hwnd, GwlExStyle) & WsExTopmost) != 0;
}
