using QControl.Core.Startup;

namespace QControl.Tests;

/// <summary>
/// 进程运行标记（state\running-&lt;port&gt;.json）的路径、序列化与解析。
/// 用来辨"上次没走到正常退出"（崩溃 / 被强杀 / 断电）—— 残留文件在但读不出内容时，
/// 调用方也要当"有残留"报出来，不能被当成没有残留。
/// </summary>
public class RunMarkerTests
{
    [Fact]
    public void PathForScopesByPortAndSkipsWithoutConfigDir()
    {
        Assert.Null(RunMarker.PathFor(null, 8765));
        Assert.Null(RunMarker.PathFor("", 8765));

        var p = RunMarker.PathFor(@"C:\ProgramData\Q-Control", 8765);
        Assert.Equal(Path.Combine(@"C:\ProgramData\Q-Control", "state", "running-8765.json"), p);
        Assert.NotEqual(RunMarker.PathFor(@"C:\ProgramData\Q-Control", 8765),
                        RunMarker.PathFor(@"C:\ProgramData\Q-Control", 9000));
    }

    [Fact]
    public void SerializeThenParseRoundTrips()
    {
        var started = new DateTimeOffset(2026, 12, 18, 11, 50, 15, TimeSpan.FromHours(8));
        var json = RunMarker.Serialize(4321, "0.3.0", started);

        var back = RunMarker.Parse(json);
        Assert.NotNull(back);
        Assert.Equal(4321, back!.Pid);
        Assert.Equal("0.3.0", back.Version);
        Assert.Equal("2026-12-18T11:50:15+08:00", back.Started);
    }

    [Fact]
    public void ParseRejectsGarbageAndEmptyRecords()
    {
        Assert.Null(RunMarker.Parse(null));
        Assert.Null(RunMarker.Parse(""));
        Assert.Null(RunMarker.Parse("not json"));
        Assert.Null(RunMarker.Parse("[]"));
        Assert.Null(RunMarker.Parse("{}"));
        Assert.Null(RunMarker.Parse("{\"other\":1}"));
    }

    [Fact]
    public void ParseKeepsPartialRecords()
    {
        var prev = RunMarker.Parse("{\"pid\":42}");
        Assert.NotNull(prev);
        Assert.Equal(42, prev!.Pid);
        Assert.Equal("", prev.Version);
        Assert.Equal("", prev.Started);
        Assert.Contains("pid=42", prev.Describe());
        Assert.Contains("版本未知", prev.Describe());
    }

    [Fact]
    public void DescribeReadsNaturally()
    {
        var text = new PreviousRun(7, "0.3.0", "2026-12-18T11:50:15+08:00").Describe();
        Assert.Contains("pid=7", text);
        Assert.Contains("版本 0.3.0", text);
        Assert.Contains("启动于 2026-12-18T11:50:15+08:00", text);
    }
}
