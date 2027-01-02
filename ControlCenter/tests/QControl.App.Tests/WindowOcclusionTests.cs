using QControl.App.Ui;

namespace QControl.App.Tests;

public sealed class WindowOcclusionTests
{
    private static WindowOcclusion.Rect R(int l, int t, int r, int b) => new() { Left = l, Top = t, Right = r, Bottom = b };

    private static readonly WindowOcclusion.Rect Mine = R(100, 100, 500, 400);
    private static readonly WindowOcclusion.Rect FullScreen = R(0, 0, 1920, 1080);

    [Fact]
    public void 前台窗口完整包住本窗口才算遮挡()
    {
        Assert.True(WindowOcclusion.Covers(Mine, FullScreen));
        Assert.True(WindowOcclusion.Covers(Mine, Mine));                    // 贴边相等也算
        Assert.False(WindowOcclusion.Covers(Mine, R(0, 0, 499, 1080)));     // 差 1 像素没盖住右边
        Assert.False(WindowOcclusion.Covers(Mine, R(100, 100, 300, 400)));  // 只盖住一半
        Assert.False(WindowOcclusion.Covers(R(0, 0, 0, 0), FullScreen));    // 本窗口没有有效矩形
    }

    [Fact]
    public void 正常盖住本窗口的前台窗口判为遮挡()
    {
        Assert.True(WindowOcclusion.Decide(Mine, FullScreen,
            foregroundOwn: false, foregroundVisible: true, foregroundMinimized: false,
            foregroundLayered: false, windowTopmost: false, foregroundTopmost: false,
            foregroundClass: "UnityWndClass"));
    }

    [Theory]
    [InlineData(true, true, false, false, "UnityWndClass")]    // 自己进程的窗口（引导窗等）
    [InlineData(false, false, false, false, "UnityWndClass")]  // 前台窗口不可见
    [InlineData(false, true, true, false, "UnityWndClass")]    // 前台窗口已最小化
    [InlineData(false, true, false, true, "UnityWndClass")]    // 分层 / 透明叠加层不算盖住
    [InlineData(false, true, false, false, "Progman")]         // 桌面
    [InlineData(false, true, false, false, "WorkerW")]         // 桌面壁纸层
    [InlineData(false, true, false, false, "Shell_TrayWnd")]   // 任务栏
    public void 这些情况不算遮挡(bool own, bool visible, bool minimized, bool layered, string cls)
    {
        Assert.False(WindowOcclusion.Decide(Mine, FullScreen, own, visible, minimized,
            layered, windowTopmost: false, foregroundTopmost: false, cls));
    }

    [Fact]
    public void 本窗口置顶且前台窗口不置顶时不算遮挡()
    {
        Assert.False(WindowOcclusion.Decide(Mine, FullScreen, false, true, false,
            false, windowTopmost: true, foregroundTopmost: false, "UnityWndClass"));
        Assert.True(WindowOcclusion.Decide(Mine, FullScreen, false, true, false,
            false, windowTopmost: true, foregroundTopmost: true, "UnityWndClass"));
    }

    [Fact]
    public void 前台窗口没盖住本窗口时不算遮挡()
    {
        // 控制中心在副屏、游戏只占主屏：两块屏的矩形不相交
        Assert.False(WindowOcclusion.Decide(R(2000, 100, 2500, 400), FullScreen, false, true, false,
            false, false, false, "UnityWndClass"));
    }

    [Theory]
    [InlineData("Progman", true)]
    [InlineData("WorkerW", true)]
    [InlineData("Shell_TrayWnd", true)]
    [InlineData("Shell_SecondaryTrayWnd", true)]
    [InlineData("Chrome_WidgetWin_1", false)]
    [InlineData("UnityWndClass", false)]
    [InlineData(null, false)]
    public void 壳窗口类名识别(string? cls, bool want)
        => Assert.Equal(want, WindowOcclusion.IsShellClass(cls));
}
