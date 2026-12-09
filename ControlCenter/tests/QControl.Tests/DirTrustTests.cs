using QControl.Core.Startup;

namespace QControl.Tests;

/// <summary>
/// 「目录能不能被非管理员写」的判据 —— 决定绿色版能不能从这里以管理员身份启动。
///
/// <para>
/// 两种错法都要防：漏判 = 一条不需要 UAC 的提权路径；误判 = 用户被拦在门外，
/// 只能把程序挪走。所以下面同时钉住"该拦的必拦"和"只有管理员可写的目录必须放行"。
/// </para>
/// </summary>
public sealed class DirTrustTests
{
    private const string System = "S-1-5-18";
    private const string Admins = "S-1-5-32-544";
    private const string Users = "S-1-5-32-545";
    private const string Everyone = "S-1-1-0";
    private const string AuthenticatedUsers = "S-1-5-11";
    private const string TrustedInstaller = "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

    private static DirAce Allow(string sid, bool write, bool delete = false) => new(sid, false, write, delete);
    private static DirAce Deny(string sid, bool write, bool delete = false) => new(sid, true, write, delete);

    [Fact]
    public void 只有系统与管理员可写时放行()
    {
        Assert.False(DirTrust.WritableByNonAdmin([
            Allow(System, write: true, delete: true),
            Allow(Admins, write: true, delete: true),
        ]));
    }

    [Fact]
    public void 普通用户组可写时拦下()
    {
        Assert.True(DirTrust.WritableByNonAdmin([
            Allow(Admins, write: true, delete: true),
            Allow(Users, write: true),
        ]));
    }

    [Fact]
    public void 任何人可写时拦下()
    {
        Assert.True(DirTrust.WritableByNonAdmin([Allow(Everyone, write: true)]));
        Assert.True(DirTrust.WritableByNonAdmin([Allow(AuthenticatedUsers, write: true)]));
    }

    [Fact]
    public void 只有只读权限时放行()
    {
        Assert.False(DirTrust.WritableByNonAdmin([
            Allow(System, write: true, delete: true),
            Allow(Users, write: false),
        ]));
    }

    [Fact]
    public void 能删也算不可信()
    {
        // 删掉再原样重建一个同名目录，等价于换掉里面的 exe
        Assert.True(DirTrust.WritableByNonAdmin([Allow(Users, write: false, delete: true)]));
    }

    [Fact]
    public void 同一主体有拒绝项时放行()
    {
        Assert.False(DirTrust.WritableByNonAdmin([
            Allow(Users, write: true),
            Deny(Users, write: true),
        ]));
    }

    [Fact]
    public void 拒绝别人不解除自己的可写()
    {
        Assert.True(DirTrust.WritableByNonAdmin([
            Allow(Users, write: true),
            Deny(Everyone, write: true),
        ]));
    }

    [Fact]
    public void 服务与受信任安装器不算非管理员()
    {
        Assert.False(DirTrust.WritableByNonAdmin([
            Allow("S-1-5-19", write: true),
            Allow("S-1-5-20", write: true),
            Allow(TrustedInstaller, write: true, delete: true),
        ]));
    }

    [Fact]
    public void 没有任何授权项时放行()
        => Assert.False(DirTrust.WritableByNonAdmin([]));

    [Fact]
    public void 只作用于子对象的项不算授权给这个目录()
    {
        // C:\Program Files 上那条 CREATOR OWNER:(IO)(F) 就是这种形状 ——
        // 判错会把安装版也拦下来
        Assert.False(DirTrust.WritableByNonAdmin([
            Allow(System, write: true, delete: true),
            new DirAce("S-1-3-0", IsDeny: false, CanWrite: true, CanDelete: true, IsInheritOnly: true),
            new DirAce(Users, IsDeny: false, CanWrite: true, CanDelete: false, IsInheritOnly: true),
        ]));
    }

    [Fact]
    public void 只作用于子对象的拒绝项也不解除别人的可写()
    {
        Assert.True(DirTrust.WritableByNonAdmin([
            Allow(Users, write: true),
            new DirAce(Users, IsDeny: true, CanWrite: true, CanDelete: false, IsInheritOnly: true),
        ]));
    }

    [Theory]
    // —— 只读形状：必须判成"不可写"（2026-12-09 踩过：FullControl 掩码与读位重叠，
    //    把安装版的 BUILTIN\Users:(RX) 判成可写，闸门把装好的控制中心拦在门外）——
    [InlineData(0x000200A9, false, false)]  // ReadAndExecute（Program Files 给 Users 的那条）
    [InlineData(0x001200A9, false, false)]  // ReadAndExecute | Synchronize（读回来常带这一位）
    [InlineData(0x00020089, false, false)]  // Read
    [InlineData(unchecked((int)0xA0000000), false, false)]  // GenericRead | GenericExecute（未映射的通用位）
    [InlineData(0x00000001, false, false)]  // ReadData
    // —— 真写形状：必须判成"可写 / 可删" ——
    [InlineData(0x00000116, true, false)]   // Write
    [InlineData(0x00000002, true, false)]   // WriteData（能放文件）
    [InlineData(0x00000004, true, false)]   // AppendData（能建子目录）
    [InlineData(0x000301BF, true, true)]    // Modify
    [InlineData(0x001F01FF, true, true)]    // FullControl
    [InlineData(0x40000000, true, false)]   // GenericWrite
    [InlineData(0x10000000, true, true)]    // GenericAll
    [InlineData(0x00010000, true, true)]    // Delete（删掉目录本身）
    [InlineData(0x00000040, true, true)]    // DeleteSubdirectoriesAndFiles
    public void 权限位归一化(int rights, bool canWrite, bool canDelete)
    {
        Assert.Equal(canWrite, DirTrust.RightsCanWrite(rights));
        Assert.Equal(canDelete, DirTrust.RightsCanDelete(rights));
    }

    [Fact]
    public void 安装版目录形状放行()
    {
        // D:\Program Files\Q-Control 的真实 ACL：SYSTEM / Administrators / TrustedInstaller 全控，
        // Users 只有读取与执行，属主是 Administrators —— 必须放行。
        Assert.False(DirTrust.WritableByNonAdmin([
            new DirAce(TrustedInstaller, false, true, true),
            new DirAce(System, false, true, true),
            new DirAce(Admins, false, true, true),
            new DirAce(Users, false, DirTrust.RightsCanWrite(0x000200A9), DirTrust.RightsCanDelete(0x000200A9)),
        ]));
        Assert.False(DirTrust.OwnerCanRewriteAcl(Admins));
    }

    [Theory]
    [InlineData(Admins, false)]
    [InlineData(System, false)]
    [InlineData(TrustedInstaller, false)]
    [InlineData(Users, true)]
    [InlineData("S-1-5-21-1000-2000-3000-1001", true)]
    [InlineData(null, false)]
    [InlineData("", false)]
    public void 属主不是特权主体就能改ACL(string? owner, bool canRewrite)
        => Assert.Equal(canRewrite, DirTrust.OwnerCanRewriteAcl(owner));

    [Theory]
    [InlineData(System, true)]
    [InlineData(Admins, true)]
    [InlineData("S-1-5-19", true)]
    [InlineData("S-1-5-20", true)]
    [InlineData("S-1-5-80-1234", true)]
    [InlineData(Users, false)]
    [InlineData(Everyone, false)]
    [InlineData(AuthenticatedUsers, false)]
    [InlineData("S-1-5-21-1000-2000-3000-1001", false)]
    public void 特权主体名单(string sid, bool privileged)
        => Assert.Equal(privileged, DirTrust.IsPrivilegedSid(sid));
}
