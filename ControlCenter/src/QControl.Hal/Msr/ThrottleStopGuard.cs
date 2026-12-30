using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QControl.Hal.Msr;

/// <summary>
/// ThrottleStop 进程守卫：**它跑着的时候不许我们写 MSR**。
///
/// 为什么需要它（2026-11-28 本机实测）：
///   · TS 的驱动与 PawnIO 互不干扰（两个服务、两个设备），装在一起、同时开着都不冲突；
///   · 但它们写的是**同一批 MSR**（0x610 功耗墙、0x150 OC mailbox）。TS 主程序在跑时按自己的
///     profile 持续回写 —— 我们写 70/70 W，约六秒后读回 80/80 W，界面上就是"改了没生效"。
///   · 这不是协议冲突，也不会伤硬件（单次 wrmsr 是原子的），纯粹是同一个旋钮两个主人。
///     所以**写入侧直接拒绝**，并说清"先退出 TS 再调"；读取侧照旧（读到的就是真值）。
///
/// ⚠️ 进程名按**前缀**匹配（`ThrottleStop*`），不是精确等于 `ThrottleStop`：
///    汉化版的进程名带版本与后缀（本机见过 `ThrottleStop v9.6.0 Chs`），
///    精确匹配会把"它明明开着、我们却不拦"这件事做出来。
///
/// ⚠️ **2026-11-28 晚改用 Toolhelp 快照**，不再 `Process.GetProcesses()`：
///    后者给每个进程各建一个进程对象（枚举时还要开句柄读名字），本机 300+ 进程实测 10~40 ms，
///    而这段代码在 `/api/power/cpu-limit` 里**每秒**跑一次 —— 界面上"读 PL 好慢"有一半是它。
///    `CreateToolhelp32Snapshot` 一次性把名字拷出来，同一台机器 <1 ms、不开任何进程句柄。
/// ⚠️ 1 秒缓存：进页面读一次状态、拖一次滑块各查一次，不必每次都拍快照。
/// </summary>
public static class ThrottleStopGuard
{
    private const int CacheMs = 1000;
    private const string ProcessPrefix = "ThrottleStop";

    private static readonly object Gate = new();
    private static bool _last;
    private static long _at = long.MinValue / 2;   // 第一次一定真查

    /// <summary>ThrottleStop 主程序是否在跑（含汉化版）。</summary>
    public static bool IsRunning() => ReadRunning(false);

    // 状态页的一次主动采样也更新共享缓存，退出后不再重放上一秒的接管标志。
    public static bool RefreshRunning() => ReadRunning(true);

    private static bool ReadRunning(bool refresh)
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (!refresh && now - _at < CacheMs) return _last;

            _at = now;
            _last = Probe();
            return _last;
        }
    }

    private static bool Probe()
    {
        try
        {
            foreach (var name in ProcessNames())
            {
                if (name.StartsWith(ProcessPrefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch
        {
            // 枚举失败就当作"没在跑"：不能因为查不到进程就把功能锁死
            return false;
        }
    }

    // ---- Toolhelp32：只要名字，不开句柄 ----

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private const int MAX_PATH = 260;
    private const int ErrorNoMoreFiles = 18;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = MAX_PATH)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    /// <summary>进程可执行文件名（含 `.exe`）。快照打不开就退回老路 —— 慢一点，但别把功能丢掉。
    /// 供同目录的 <see cref="XtuGuard"/> 复用：两个守卫查的是同一份快照，别各写一遍。</summary>
    public static List<string> ProcessNames()
    {
        var names = new List<string>(320);
        var snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return FallbackNames();

        try
        {
            var entry = new PROCESSENTRY32W();
            var size = (uint)Marshal.SizeOf<PROCESSENTRY32W>();
            entry.dwSize = size;

            if (!Process32FirstW(snap, ref entry)) return FallbackNames();
            while (true)
            {
                if (!string.IsNullOrEmpty(entry.szExeFile)) names.Add(entry.szExeFile);

                // dwSize 每轮都要重填：系统不保证它在 Next 之后还是原值
                entry.dwSize = size;
                if (Process32NextW(snap, ref entry)) continue;

                // 只有 NO_MORE_FILES 才是"扫完了"。别的错误码是**半截枚举**，直接拿去判
                // "没在跑"等于漏掉了排在后面的 ThrottleStop ⇒ 它明明开着却不拦，
                // 我们写完 MSR 又被它改回去（界面就成了"改了没生效"）。
                return Marshal.GetLastWin32Error() == ErrorNoMoreFiles
                    ? names
                    : FallbackNames();
            }
        }
        finally
        {
            CloseHandle(snap);
        }
    }

    /// <summary>快照打不开时的退路（旧实现）。只在异常路径上用，慢也无所谓。</summary>
    private static List<string> FallbackNames()
    {
        var names = new List<string>(64);
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                using (p)
                {
                    try { names.Add(p.ProcessName + ".exe"); }
                    catch { /* 单个进程读不到名字不该影响整体判断 */ }
                }
            }
        }
        catch
        {
            // 一个都拿不到 ⇒ 交给上层当"没在跑"
        }
        return names;
    }
}
