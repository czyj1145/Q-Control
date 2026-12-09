namespace QControl.Core.Startup;

/// <summary>目录上的一条访问控制项（已归一化：只留判据用得上的四个事实）。</summary>
/// <param name="Sid">被授权主体的 SID 字符串（如 <c>S-1-5-32-545</c>）。</param>
/// <param name="IsDeny">拒绝项（true）还是允许项（false）。</param>
/// <param name="CanWrite">是否含"能在目录里放/改文件"的权限。</param>
/// <param name="CanDelete">是否含"能删掉目录里的东西"的权限。</param>
/// <param name="IsInheritOnly">
/// 是否**只作用于子对象**（`INHERIT_ONLY`）。这类项管的是"以后在这个目录里新建的东西",
/// 并不授权给目录本身 —— `C:\Program Files` 上那条 `CREATOR OWNER:(IO)(F)` 就是它，
/// 漏判这一位会把安装版也拦下来。
/// </param>
public readonly record struct DirAce(
    string Sid, bool IsDeny, bool CanWrite, bool CanDelete, bool IsInheritOnly = false);

/// <summary>
/// 「这个目录能不能被**非管理员**写」的纯判据。
///
/// <para>
/// 为什么需要（2026-12-09）：绿色版放在桌面 / 下载目录这类**普通用户可写**的位置时，
/// 我们的启动流程会自己提权（<c>Elevation.RestartSelf</c>）并注册一条 HighestAvailable
/// 的开机自启任务 —— 于是那份可写目录里的 exe 与 dll 会被**以管理员令牌**反复加载。
/// 任何能写这个目录的进程（同一个用户下的其它程序、另一个账户、落到本机的低权限
/// 恶意代码）都可以把 dll 换掉，等下一次自启就拿到管理员权限，全程不需要再过一次 UAC。
/// </para>
/// <para>
/// 判据只认"谁被授了写权限"，不认"当前是谁在跑"：读 ACL 的是管理员进程也没关系，
/// 结论描述的是**别人**能不能改这个目录。真实的 ACL 读取在 App 层（Windows API），
/// 这里只做字符串层面的判断，所以能在 Core 里用单测钉死。
/// </para>
/// </summary>
public static class DirTrust
{
    // ── 访问掩码里"能改这个目录里的东西"的位（数值取自 ACCESS_MASK / FileSystemRights）──
    //
    // ⚠️ 不能拿 FileSystemRights.FullControl / Modify 去"按位与"判写：它们是**全量掩码**，
    //    和读权限天然有重叠位（FullControl 0x1F01FF 含 ReadPermissions 0x20000、读属性等），
    //    于是 `BUILTIN\Users:(RX)` 这种只读项也会被判成可写 —— 安装版会被自己的闸门拦死
    //    （2026-12-09 实测踩到）。只认下面这些**具体**的写/删位。
    private const int RightWriteData = 0x00000002;                 // 建/写文件
    private const int RightAppendData = 0x00000004;                // 建子目录
    private const int RightWriteExtendedAttributes = 0x00000010;
    private const int RightWriteAttributes = 0x00000100;
    private const int RightDeleteSubdirectoriesAndFiles = 0x00000040;
    private const int RightDelete = 0x00010000;                    // 删掉这个目录本身
    private const int GenericWrite = 0x40000000;
    private const int GenericAll = 0x10000000;

    private const int WriteMask = RightWriteData | RightAppendData | RightWriteExtendedAttributes
                                | RightWriteAttributes | RightDeleteSubdirectoriesAndFiles
                                | RightDelete | GenericWrite | GenericAll;
    private const int DeleteMask = RightDelete | RightDeleteSubdirectoriesAndFiles | GenericAll;

    /// <summary>一条 ACE 的权限位里有没有"能在这个目录里放 / 改文件"。</summary>
    public static bool RightsCanWrite(int rights) => (rights & WriteMask) != 0;

    /// <summary>一条 ACE 的权限位里有没有"能删掉这个目录里的东西（乃至目录本身）"。</summary>
    public static bool RightsCanDelete(int rights) => (rights & DeleteMask) != 0;

    /// <summary>
    /// 这些主体**本身已经握有特权**，它们能写不构成"低权限者可以提权"的风险：
    /// LocalSystem / LocalService / NetworkService / Administrators / TrustedInstaller。
    /// </summary>
    public static bool IsPrivilegedSid(string sid)
        => sid is "S-1-5-18" or "S-1-5-19" or "S-1-5-20" or "S-1-5-32-544"
           || sid.StartsWith("S-1-5-80-", StringComparison.Ordinal);   // NT SERVICE\* / TrustedInstaller

    /// <summary>
    /// 目录是否可能被非管理员写入（= 不适合让程序从这里以管理员身份运行）。
    ///
    /// <para>
    /// 规则：存在一条**作用于目录本身**、允许写/删、主体不是特权 SID、
    /// 且该主体没有对应的**拒绝**写/删项。只作用于子对象的项（<see cref="DirAce.IsInheritOnly"/>）
    /// 不算 —— 它不授权给这个目录。
    /// </para>
    /// <para>
    /// 保守方向是"宁可判成不可信"：一旦判成不可信，程序只是拒绝从这里提权运行，
    /// 不会写坏任何东西；反过来漏判就是一条提权路径。
    /// </para>
    /// </summary>
    public static bool WritableByNonAdmin(IReadOnlyList<DirAce> aces)
    {
        var denied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in aces)
            if (a.IsDeny && !a.IsInheritOnly && (a.CanWrite || a.CanDelete))
                denied.Add(a.Sid);

        foreach (var a in aces)
        {
            if (a.IsDeny || a.IsInheritOnly) continue;
            if (!a.CanWrite && !a.CanDelete) continue;
            if (IsPrivilegedSid(a.Sid)) continue;
            if (denied.Contains(a.Sid)) continue;
            return true;
        }
        return false;
    }

    /// <summary>
    /// 属主不是特权主体 ⇒ 对方随时可以改这个目录的 ACL（属主隐含 WRITE_DAC），
    /// 等价于"可写"。所以即使一条写权限都没授，也要按不可信处理。
    /// </summary>
    public static bool OwnerCanRewriteAcl(string? ownerSid)
        => !string.IsNullOrEmpty(ownerSid) && !IsPrivilegedSid(ownerSid);
}
