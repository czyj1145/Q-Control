using QControl.Hal.Sys;

namespace QControl.Tests;

public class ProcessMatchTests
{
    [Fact]
    public void NamesAreExactOrderedAndUnique()
    {
        string[] wanted = ["controlcenter.exe", "daemon.exe"];
        var hits = new string?[2];
        ProcessMatch.Match("MyControlCenter.exe", wanted, hits);
        Assert.Null(hits[0]);
        ProcessMatch.Match("Daemon.exe", wanted, hits);
        ProcessMatch.Match("DAEMON.EXE", wanted, hits);
        ProcessMatch.Match("ControlCenter.exe", wanted, hits);
        Assert.Equal("ControlCenter.exe", hits[0]);
        Assert.Equal("Daemon.exe", hits[1]);
    }

    [Fact]
    public void SnapshotFindsOwnProcess()
    {
        if (!OperatingSystem.IsWindows()) return;
        var name = Path.GetFileName(Environment.ProcessPath!);
        var hits = ProcessMatch.Scan([name, Guid.NewGuid() + ".exe"]);
        Assert.NotNull(hits);
        Assert.Equal(name, hits[0], ignoreCase: true);
        Assert.Null(hits[1]);
    }
}
