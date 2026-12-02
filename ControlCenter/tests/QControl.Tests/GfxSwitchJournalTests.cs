using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 显卡模式切换的一次性记账与**重启后**判定。
///
/// 这块的难点不是"比两个数"，而是三条边界：
///   ① 写完立刻回读读到的是旧档，所以判定**只能在重启后**做 —— 记账必须跨进程留下；
///   ② 读不到 SAPD（EC 没就绪）时**不能丢账**，否则这次切换永远没人验证；
///   ③ 判过就清，不能每次开机把同一件事再报一遍。
/// </summary>
public sealed class GfxSwitchJournalTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 19, 0, 0, TimeSpan.FromHours(8));

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), "qcontrol-gfx-" + Guid.NewGuid().ToString("N") + ".json");

    private static void Cleanup(string p)
    {
        try { if (File.Exists(p)) File.Delete(p); } catch { }
        try { if (File.Exists(p + ".tmp")) File.Delete(p + ".tmp"); } catch { }
    }

    [Fact]
    public void 没切过就什么都不判()
    {
        var p = TempPath();
        try
        {
            var j = new GfxSwitchJournal(p);
            Assert.Null(j.Pending);
            Assert.Null(j.Last);
            Assert.Null(j.Evaluate(1, T0));
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 请求与本次开机的SAPD一致就是生效()
    {
        var p = TempPath();
        try
        {
            var j = new GfxSwitchJournal(p);
            j.RecordPending(2, fromMode: 1, T0);
            Assert.Equal(2, j.Pending!.Value.Mode);
            Assert.Equal(1, j.Pending!.Value.From);

            var r = j.Evaluate(2, T0.AddMinutes(5));
            Assert.NotNull(r);
            Assert.True(r!.Value.Applied);
            Assert.Equal(2, r.Value.Requested);
            Assert.Equal(2, r.Value.Current);

            Assert.Null(j.Pending);                       // 一次性：判过就清
            Assert.True(j.Last!.Value.Applied);           // 结论留档
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 请求了但SAPD还是旧档就是没生效()
    {
        var p = TempPath();
        try
        {
            var j = new GfxSwitchJournal(p);
            j.RecordPending(2, fromMode: 1, T0);

            var r = j.Evaluate(1, T0.AddMinutes(5));
            Assert.False(r!.Value.Applied);
            Assert.Equal(2, r.Value.Requested);
            Assert.Equal(1, r.Value.Current);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 读不到SAPD时保留记账_留到下次开机()
    {
        var p = TempPath();
        try
        {
            var j = new GfxSwitchJournal(p);
            j.RecordPending(3, fromMode: 1, T0);

            Assert.Null(j.Evaluate(null, T0.AddMinutes(2)));
            Assert.Equal(3, j.Pending!.Value.Mode);        // 账还在，下次再判
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 再切一次以最后一次为准()
    {
        var p = TempPath();
        try
        {
            var j = new GfxSwitchJournal(p);
            j.RecordPending(2, fromMode: 1, T0);
            j.RecordPending(3, fromMode: 1, T0.AddMinutes(1));

            Assert.Equal(3, j.Pending!.Value.Mode);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 文件坏了当作没记过_绝不抛()
    {
        var p = TempPath();
        try
        {
            File.WriteAllText(p, "{ 坏的");
            var j = new GfxSwitchJournal(p);
            Assert.Null(j.Pending);
            Assert.Null(j.Evaluate(1, T0));
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 非法档位不当作待验证()
    {
        var p = TempPath();
        try
        {
            File.WriteAllText(p, """{"pending":{"mode":9,"at":"x"}}""");
            var j = new GfxSwitchJournal(p);
            Assert.Null(j.Pending);
            Assert.Null(j.Evaluate(1, T0));                // 也不会把 9 写进 last
            Assert.Null(j.Last);
        }
        finally { Cleanup(p); }
    }
}
