using System.Diagnostics;
using System.Runtime.InteropServices;

namespace QControl.App.Ui;

/// <summary>
/// 界面线程卡死到一定时间之后，**把整个进程的内存写一份转储**（Windows 迷你转储）。
///
/// <para>
/// 为什么必须落盘（2026-12-09 晚第 4 次现场）：界面与托盘一起无响应，进程还活着、
/// `/api/status` 只回缓存帧、`/api/model` 那几条挂住 —— 但从外面**拿不到托管栈**：
/// 进程是提权跑的，非管理员 attach 直接被拒（`dotnet-dump collect` 返回"拒绝访问"），
/// 加再多埋点也只能看到"最后一步是哪一段"，看不到它卡在哪个方法里。
/// 只有进程自己能把这份现场留下来。
/// </para>
/// <para>
/// 落盘用系统的 <c>MiniDumpWriteDump</c>（dbghelp），带全内存 —— 托管栈需要 CLR 的
/// 堆上结构，不写全内存就只剩原生栈。写完用 <c>dotnet-dump analyze</c> 的
/// <c>clrstack -all</c> 就能逐线程看托管调用栈。
/// </para>
/// <para>
/// ⚠️ 一个进程只写一次（写完就置位）：卡死期间每 2 秒一份会把磁盘写满。
/// ⚠️ 只在**界面线程卡住**这条路径上用；正常运行时这个方法一次都不会被调到。
/// </para>
/// </summary>
internal static class StallDumper
{
    private static int _done;

    /// <summary>卡死多久之后落盘。留 20 秒：短于这个数的抖动不值得写 300 MB。</summary>
    public const double AfterSeconds = 20;

    /// <summary>已经写过一份了（同一进程只写一次）。</summary>
    public static bool AlreadyDumped => Volatile.Read(ref _done) == 1;

    /// <summary>
    /// 写一份转储到 <paramref name="dir"/>，返回文件路径（失败返回 null，原因写进 <paramref name="error"/>）。
    /// </summary>
    public static string? Dump(string dir, out string? error)
    {
        error = null;
        if (Interlocked.Exchange(ref _done, 1) == 1) return null;

        var path = Path.Combine(dir, $"ui-stall-{DateTime.Now:yyyyMMdd-HHmmss}.dmp");
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (Exception e)
        {
            error = Loc.T("建目录失败：") + e.Message;
            return null;
        }

        FileStream? fs = null;
        try
        {
            fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
            using var me = Process.GetCurrentProcess();
            // MiniDumpWithFullMemory | MiniDumpWithThreadInfo | MiniDumpWithProcessThreadData
            var flags = (uint)(0x2 | 0x1000 | 0x40000);
            var ok = MiniDumpWriteDump(me.Handle, (uint)me.Id, fs.SafeFileHandle.DangerousGetHandle(),
                                       flags, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (ok)
            {
                fs.Flush();
                // 只留最新几份：转储几百 MB 一份，不设上限会一直堆到几个 GB。
                try { QControl.Core.Logs.UiDumpStore.Prune(dir, QControl.Core.Logs.UiDumpStore.KeepNewest); }
                catch { /* 清理旧转储失败不该让这次落盘算失败 */ }
                return path;
            }
            error = Loc.T("MiniDumpWriteDump 返回失败，Win32 错误 ") + Marshal.GetLastWin32Error();
            return null;
        }
        catch (Exception e)
        {
            error = e.GetType().Name + "：" + e.Message;
            return null;
        }
        finally
        {
            try { fs?.Dispose(); } catch { }
        }
    }

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(
        IntPtr hProcess, uint processId, IntPtr hFile, uint dumpType,
        IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);
}
