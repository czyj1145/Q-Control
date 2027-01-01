using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QControl.Core.Security;

/// <summary>
/// Windows 文件身份（卷序列号 + 文件索引）与重解析点检测。
///
/// 日志轮转与令牌文件都需要在「路径」和「已打开的句柄」之间判断是否仍是同一个文件：
/// 只看长度 / 存在性，在「删掉后新建了更大的文件」或「路径被换成符号链接」时会漏判。
/// </summary>
public static class FileIdentity
{
    public const uint ReparsePoint = 0x400;

    private const uint FileShareRead = 0x1;
    private const uint FileShareWrite = 0x2;
    private const uint FileShareDelete = 0x4;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;

    public readonly record struct Id(uint Volume, uint IndexHigh, uint IndexLow);

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow;
        public uint CreationTimeHigh;
        public uint LastAccessTimeLow;
        public uint LastAccessTimeHigh;
        public uint LastWriteTimeLow;
        public uint LastWriteTimeHigh;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
        public uint VolumeSerialNumber;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(IntPtr hFile, out ByHandleFileInformation info);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>取已打开句柄对应文件的身份与属性。</summary>
    public static bool TryForHandle(SafeFileHandle handle, out Id id, out uint attributes)
    {
        id = default;
        attributes = 0;
        var addedRef = false;
        try
        {
            handle.DangerousAddRef(ref addedRef);
            if (!GetFileInformationByHandle(handle.DangerousGetHandle(), out var info)) return false;
            attributes = info.FileAttributes;
            id = new Id(info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (addedRef) handle.DangerousRelease();
        }
    }

    /// <summary>
    /// 按路径取文件身份，不申请读写权限（只查元数据），也不跟随重解析点 ——
    /// 这样路径被换成链接时拿到的是链接本身的身份与属性。
    /// </summary>
    public static bool TryForPath(string path, out Id id, out uint attributes)
    {
        id = default;
        attributes = 0;
        var h = CreateFileW(path, 0, FileShareRead | FileShareWrite | FileShareDelete,
                            IntPtr.Zero, OpenExisting, BackupSemantics | OpenReparsePoint, IntPtr.Zero);
        if (h == IntPtr.Zero || h == new IntPtr(-1)) return false;
        try
        {
            if (!GetFileInformationByHandle(h, out var info)) return false;
            attributes = info.FileAttributes;
            id = new Id(info.VolumeSerialNumber, info.FileIndexHigh, info.FileIndexLow);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public static bool Same(Id a, Id b)
        => a.Volume == b.Volume && a.IndexHigh == b.IndexHigh && a.IndexLow == b.IndexLow;
}
