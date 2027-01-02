using QControl.Core.Updates;

namespace QControl.Tests;

/// <summary>
/// 静默安装期间的“继续等 / 已失败”判定：判错要么让界面永远停在「正在安装…」，
/// 要么把正常安装误判失败、诱导用户再起一个安装器。
/// 超时按「状态文件多久没动静」判：弱网下载 .NET 运行时远超 20 分钟时状态文件
/// 一直在刷新，误报会诱导用户重装、打断一次本来会成功的安装。
/// </summary>
public class InstallWatchTests
{
    [Fact]
    public void 没有状态文件且安装器还在跑时继续等待()
        => Assert.Null(InstallWatch.Failure(false, false, false, null, true, 30, null));

    [Fact]
    public void 刚启动的宽限期内看不到进程也不算失败()
        => Assert.Null(InstallWatch.Failure(false, false, false, null, false, InstallWatch.LaunchGraceSeconds, null));

    [Fact]
    public void 超过宽限期安装器进程消失算安装器意外退出()
    {
        var why = InstallWatch.Failure(false, false, false, null, false, InstallWatch.LaunchGraceSeconds + 1, null);
        Assert.Contains("意外退出", why);
    }

    [Fact]
    public void 状态文件给出失败原因时原样返回()
    {
        var why = InstallWatch.Failure(true, true, false, "  控制中心正在运行  ", null, 8, 1);
        Assert.Equal("控制中心正在运行", why);
    }

    [Fact]
    public void 失败但没有原因时给兜底说明()
        => Assert.NotNull(InstallWatch.Failure(true, true, false, null, null, 8, 1));

    [Fact]
    public void 安装器报成功时即使进程已退出也保持安装中()
        => Assert.Null(InstallWatch.Failure(true, true, true, null, false, 30, 1));

    [Fact]
    public void 安装还在进行且状态还在刷新时继续等待()
        => Assert.Null(InstallWatch.Failure(true, false, false, null, true, 30, 3));

    // ---- idle 判据：慢网不再误报 ----

    [Fact]
    public void 状态持续刷新时即使远超旧二十分钟时限也不误报()
        => Assert.Null(InstallWatch.Failure(true, false, false, null, true,
                                            InstallWatch.HardTimeoutSeconds - 60, 5));

    [Fact]
    public void 状态文件长时间没动静判卡死()
    {
        var why = InstallWatch.Failure(true, false, false, null, true, 15 * 60, InstallWatch.StalledSeconds + 1);
        Assert.Contains("没有任何进展", why);
        Assert.Contains("重新安装", why);
    }

    [Fact]
    public void 状态停在阈值以内不算卡死()
        => Assert.Null(InstallWatch.Failure(true, false, false, null, true, 12 * 60, InstallWatch.StalledSeconds - 30));

    // ---- 没有状态文件 ----

    [Fact]
    public void 启动后迟迟没有状态文件判启动异常()
    {
        var why = InstallWatch.Failure(false, false, false, null, true, InstallWatch.NoStatusSeconds + 5, null);
        Assert.Contains("还没有写入安装进度", why);
    }

    [Fact]
    public void 没有状态文件但还在宽限期内继续等待()
        => Assert.Null(InstallWatch.Failure(false, false, false, null, true, InstallWatch.NoStatusSeconds - 10, null));

    // ---- 兜底总时限 ----

    [Fact]
    public void 超过兜底总时限判超时()
    {
        var why = InstallWatch.Failure(true, false, false, null, true,
                                       InstallWatch.HardTimeoutSeconds + 1, 5);
        Assert.Contains("分钟", why);
        Assert.Contains("重新安装", why);
    }

    [Fact]
    public void 超过兜底总时限且无法判断进程时同样判超时()
    {
        var why = InstallWatch.Failure(false, false, false, null, null,
                                       InstallWatch.HardTimeoutSeconds + 1, null);
        Assert.Contains("分钟", why);
    }

    [Fact]
    public void 无法判断进程存活且还在早期时不判失败()
        => Assert.Null(InstallWatch.Failure(false, false, false, null, null, 60, null));
}
