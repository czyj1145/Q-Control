using System.Runtime.InteropServices;
using System.Text;

namespace QControl.App;

/// <summary>
/// 当前前台窗口所属进程的可执行文件名（如 <c>Game.exe</c>）；拿不到给 null。
/// 给自定义自动化规则的「前台窗口」条件用：GetForegroundWindow → GetWindowThreadProcessId
/// → QueryFullProcessImageName 取可执行文件路径的文件名部分。
/// 任何一步失败（锁屏 / 无前台窗口 / 进程已退出 / 权限不足）都如实返回 null，
/// 条件按「读不到读数 = 不命中」处理，不做猜测。
/// </summary>
internal static class ForegroundProc
{
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr process, uint flags,
        StringBuilder exeName, ref uint size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    public static string? Name()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return null;
            if (GetWindowThreadProcessId(hwnd, out var pid) == 0 || pid == 0) return null;
            var h = OpenProcess(ProcessQueryLimitedInformation, inheritHandle: false, pid);
            if (h == IntPtr.Zero) return null;
            try
            {
                var buf = new StringBuilder(1024);
                var size = (uint)buf.Capacity;
                if (!QueryFullProcessImageName(h, 0, buf, ref size)) return null;
                var path = buf.ToString(0, (int)size);
                var slash = path.LastIndexOfAny(['\\', '/']);
                return slash >= 0 ? path[(slash + 1)..] : path;
            }
            finally { CloseHandle(h); }
        }
        catch { return null; }
    }
}
