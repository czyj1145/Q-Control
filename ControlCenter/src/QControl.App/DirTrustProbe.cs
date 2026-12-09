using System.Security.AccessControl;
using System.Security.Principal;
using QControl.Core.Startup;

namespace QControl.App;

/// <summary>
/// 读目录 ACL，把 Windows 的 <see cref="FileSystemRights"/> 归一化成
/// <see cref="DirAce"/> 交给 <see cref="DirTrust"/> 判断。
///
/// <para>
/// 判据要看两个目录：exe 所在目录（换 dll）与它的**父目录**（整个目录被改名 / 重建）。
/// 只看前者会漏掉"目录本身可写、但父目录可写"这种更常见的情况 ——
/// 桌面上的绿色版目录常常是继承来的只读，桌面本身却是可写的。
/// </para>
/// </summary>
internal static class DirTrustProbe
{
    /// <summary>允许"从可写目录提权运行"的显式开关（只有确认这个目录别人写不了时才该用）。</summary>
    public const string AllowFlag = "--allow-writable-dir";

    /// <summary>
    /// 当前进程所在位置是否适合以管理员身份运行。
    /// <paramref name="why"/> 给出可以原样给用户看的原因（含目录路径）。
    /// </summary>
    public static bool ExeLocationIsSafe(out string why)
    {
        var dir = AppContext.BaseDirectory.TrimEnd('\\', '/');
        why = "";

        if (Writable(dir, out var offender)) return Unsafe(dir, offender, out why);

        var parent = Path.GetDirectoryName(dir);
        if (!string.IsNullOrEmpty(parent) && Writable(parent, out offender))
            return Unsafe(dir, offender, out why, parent);

        return true;
    }

    private static bool Unsafe(string dir, string offender, out string why, string? parent = null)
    {
        var where = parent is null ? $"程序所在目录 {dir}" : $"程序所在目录的上一级 {parent}";
        why = $"{where} 允许非管理员账户写入（{offender}）。"
              + "控制中心会以管理员身份从这里启动，等于把管理员权限交给任何能改这个目录的程序。"
              + $"请把程序移到只有管理员可写的位置（例如 C:\\Program Files\\Q-Control，或用安装版）；"
              + $"确实只有你自己能写这个目录时，才加 {AllowFlag} 启动。";
        return false;
    }

    private static bool Writable(string dir, out string offender)
    {
        offender = "";
        try
        {
            var sec = new DirectoryInfo(dir).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            var rules = sec.GetAccessRules(true, true, typeof(SecurityIdentifier));
            var aces = new List<DirAce>(rules.Count);
            foreach (FileSystemAccessRule r in rules)
            {
                var rights = r.FileSystemRights;
                // Write 已含 WriteData（建文件）与 AppendData（建子目录）；Modify / FullControl 更宽。
                var write = (rights & (FileSystemRights.Write | FileSystemRights.Modify
                                       | FileSystemRights.FullControl)) != 0;
                var delete = (rights & (FileSystemRights.Delete | FileSystemRights.FullControl)) != 0;
                aces.Add(new DirAce(((SecurityIdentifier)r.IdentityReference).Value,
                                    r.AccessControlType == AccessControlType.Deny, write, delete,
                                    (r.PropagationFlags & PropagationFlags.InheritOnly) != 0));
            }

            if (DirTrust.WritableByNonAdmin(aces))
            {
                offender = FirstNonPrivileged(aces);
                return true;
            }

            // 一条写权限都没授也不够：属主随时能改 ACL（隐含 WRITE_DAC）。
            var owner = sec.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier;
            if (DirTrust.OwnerCanRewriteAcl(owner?.Value))
            {
                offender = "目录属主 " + owner!.Value;
                return true;
            }
            return false;
        }
        catch (Exception e)
        {
            // ACL 读不出来（权限不足 / 路径特殊）：按"不可信"处理，宁可少做。
            offender = "读取目录权限失败：" + e.Message;
            return true;
        }
    }

    private static string FirstNonPrivileged(List<DirAce> aces)
    {
        foreach (var a in aces)
            if (!a.IsDeny && !a.IsInheritOnly && (a.CanWrite || a.CanDelete) && !DirTrust.IsPrivilegedSid(a.Sid))
                return a.Sid;
        return "未知主体";
    }
}
