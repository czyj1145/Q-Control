using QControl.Core.Updates;

namespace QControl.Tests;

/// <summary>
/// 静默安装期间的“继续等 / 已失败”判定：判错要么让界面永远停在「正在安装…」，
/// 要么把正常安装误判失败、诱导用户再起一个安装器。
/// </summary>
public class InstallWatchTests
{
    [Fact]
    public void 没有状态文件且安装器还在跑时继续等待()
        => Assert.Null(InstallWatch.Failure(false, false, false, null, true, 60));

    [Fact]
    public void 刚启动的宽限期内看不到进程也不算失败()
        => Assert.Null(InstallWatch.Failure(false, false, false, null, false, InstallWatch.LaunchGraceSeconds));

    [Fact]
    public void 超过宽限期安装器进程消失算安装器意外退出()
    {
        var why = InstallWatch.Failure(false, false, false, null, false, InstallWatch.LaunchGraceSeconds + 1);
        Assert.Contains("意外退出", why);
    }

    [Fact]
    public void 状态文件给出失败原因时原样返回()
    {
        var why = InstallWatch.Failure(true, true, false, "  控制中心正在运行  ", null, 8);
        Assert.Equal("控制中心正在运行", why);
    }

    [Fact]
    public void 失败但没有原因时给兜底说明()
        => Assert.NotNull(InstallWatch.Failure(true, true, false, null, null, 8));

    [Fact]
    public void 安装器报成功时即使进程已退出也保持安装中()
        => Assert.Null(InstallWatch.Failure(true, true, true, null, false, 30));

    [Fact]
    public void 安装还在进行且进程还在时继续等待()
        => Assert.Null(InstallWatch.Failure(true, false, false, null, true, 30));

    [Fact]
    public void 超过总时限判超时()
    {
        var why = InstallWatch.Failure(false, false, false, null, true, InstallWatch.TimeoutSeconds + 1);
        Assert.Contains("分钟", why);
    }

    [Fact]
    public void 超过总时限且安装器进程还在时说明仍在运行()
    {
        var why = InstallWatch.Failure(true, false, false, null, true, InstallWatch.TimeoutSeconds + 1);
        Assert.Contains("仍在运行", why);
        Assert.Contains("任务管理器", why);
    }

    [Fact]
    public void 超过总时限但无法判断进程时按普通超时处理()
    {
        var why = InstallWatch.Failure(false, false, false, null, null, InstallWatch.TimeoutSeconds + 1);
        Assert.DoesNotContain("仍在运行", why);
        Assert.Contains("分钟", why);
    }

    [Fact]
    public void 无法判断进程存活时不按意外退出处理()
        => Assert.Null(InstallWatch.Failure(false, false, false, null, null, 60));
}
