using QControl.Core.Devices;

namespace QControl.Tests;

public sealed class VendorManualLaunchTests
{
    [Theory]
    [InlineData(true, false, true, false, true)]
    [InlineData(false, false, true, false, false)]   // 界面没开：不补
    [InlineData(true, true, true, false, false)]     // 守护已在：不重复拉
    [InlineData(true, false, false, false, false)]   // 没抑制自启：不替用户拉
    [InlineData(true, false, true, true, false)]     // 关机让路中：不动进程
    public void Needs_daemon_only_when_ui_open_without_daemon_and_suppressed(
        bool ui, bool daemon, bool suppressed, bool shuttingDown, bool expected)
    {
        var queries = 0;
        bool QuerySuppression()
        {
            queries++;
            return suppressed;
        }

        Assert.Equal(expected, VendorManualLaunch.NeedsDaemon(ui, daemon, QuerySuppression, shuttingDown));
        Assert.Equal(ui && !daemon && !shuttingDown ? 1 : 0, queries);
    }
}
