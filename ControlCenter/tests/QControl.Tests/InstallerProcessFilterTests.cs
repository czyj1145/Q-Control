using QControl.Shared;

namespace QControl.Tests;

/// <summary>
/// 强制结束无响应的控制中心时的进程筛选：主实例该杀，风扇恢复代理必须留下 ——
/// 它要在主进程死后把风扇交回 EC 固件。选错方向的风扇后果是钉死在最后转速上。
/// </summary>
public class InstallerProcessFilterTests
{
    [Fact]
    public void 只杀主实例_代理被留下()
    {
        var targets = InstallerProcessFilter.KillTargets(new[]
        {
            (4242, (string?)"\"D:\\Program Files\\Q-Control\\QControl.exe\" --tray --port 8765"),
            (4243, (string?)"\"D:\\Program Files\\Q-Control\\QControl.exe\" --fan-recovery-agent --fan-agent-pid 4242 --fan-lease C:\\lease.json"),
        });
        Assert.Equal(new[] { 4242 }, targets);
    }

    [Fact]
    public void 参数出现在命令行中间也能识别代理()
    {
        var targets = InstallerProcessFilter.KillTargets(new[]
        {
            (100, (string?)"QControl.exe --fan-recovery-agent --log quiet"),
        });
        Assert.Empty(targets);
    }

    [Fact]
    public void 命令行读不到的按主实例处理()
    {
        var targets = InstallerProcessFilter.KillTargets(new[]
        {
            (200, (string?)null),
        });
        Assert.Equal(new[] { 200 }, targets);
    }

    [Fact]
    public void 多实例时全部主实例都进名单()
    {
        var targets = InstallerProcessFilter.KillTargets(new[]
        {
            (1, (string?)"QControl.exe"),
            (2, (string?)"QControl.exe --fan-recovery-agent"),
            (3, (string?)"QControl.exe --tray"),
        });
        Assert.Equal(new[] { 1, 3 }, targets);
    }

    [Fact]
    public void 空列表返回空名单()
        => Assert.Empty(InstallerProcessFilter.KillTargets(Array.Empty<(int, string?)>()));
}
