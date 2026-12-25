using System.Runtime.InteropServices;

namespace QControl.Hal.Sys;

/// <summary>一次枚举，只为名单中首次出现的进程分配字符串。失败时由调用方走原查询。</summary>
public static class ProcessMatch
{
    [System.Runtime.CompilerServices.InlineArray(260)]
    private struct FileName { private ushort _first; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Entry
    {
        public uint Size, Usage, Pid;
        public nuint Heap;
        public uint Module, Threads, Parent, Priority, Flags;
        public FileName Name;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref Entry entry);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Process32NextW(IntPtr snapshot, ref Entry entry);
    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    internal static void Match(ReadOnlySpan<char> name, ReadOnlySpan<string> wanted, string?[] hits)
    {
        for (int i = 0; i < wanted.Length; i++)
            if (hits[i] == null && name.Equals(wanted[i], StringComparison.OrdinalIgnoreCase))
                hits[i] = name.ToString();
    }

    public static string?[]? Scan(ReadOnlySpan<string> wanted)
    {
        var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        if (snapshot == new IntPtr(-1)) return null;
        try
        {
            var hits = new string?[wanted.Length];
            var size = (uint)System.Runtime.CompilerServices.Unsafe.SizeOf<Entry>();
            var entry = new Entry { Size = size };
            if (!Process32FirstW(snapshot, ref entry)) return null;
            do
            {
                var name = MemoryMarshal.Cast<ushort, char>((Span<ushort>)entry.Name);
                int end = name.IndexOf('\0');
                if (end < 0) return null;
                Match(name[..end], wanted, hits);
                entry.Size = size;
            } while (Process32NextW(snapshot, ref entry));
            return Marshal.GetLastWin32Error() == 18 ? hits : null; // ERROR_NO_MORE_FILES
        }
        finally { CloseHandle(snapshot); }
    }
}
