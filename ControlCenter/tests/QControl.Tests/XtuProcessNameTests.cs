using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// XTU 进程名判定：程序进程算"在跑"，常驻服务不算。
/// 回归来源：2026-12-16 用户反馈「XTU 接管开不开都显示」—— 之前按 `XTU` 前缀全收，
/// 装过 XTU 的机器上 XTU3SERVICE 常驻，标签永远显示。
/// </summary>
public class XtuProcessNameTests
{
    [Theory]
    [InlineData("XTU.exe")]
    [InlineData("xtu.exe")]
    [InlineData("XtuUiLauncher.exe")]
    [InlineData("XTUCLI.exe")]
    public void 程序进程算在跑(string name)
        => Assert.True(XtuProcessName.IsApp(name));

    [Theory]
    [InlineData("XTU3SERVICE.exe")]
    [InlineData("XtuService.exe")]
    [InlineData("XtuService")]
    public void 常驻服务不算在跑(string name)
        => Assert.False(XtuProcessName.IsApp(name));

    [Theory]
    [InlineData("ThrottleStop.exe")]
    [InlineData("QControl.exe")]
    [InlineData("XtremeTest.exe")]
    [InlineData("")]
    [InlineData(null)]
    public void 其它进程不算(string? name)
        => Assert.False(XtuProcessName.IsApp(name));
}
