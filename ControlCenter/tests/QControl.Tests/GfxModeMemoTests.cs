using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 未适配机型显卡模式的跨重启备忘（`state\gfx-modes.json`）。
///
/// 真正有运行时写入方的只有 `Acknowledge`（勾选按机器记一次）；accepted/rejected
/// 是兼容既有备忘的字段，0x0203 写后回读读到的是上次开机的 SAPD，不能拿来记账。
/// 一旦勾选记错，症状是"写成功过的档位每次都要重新勾选"；所以这里逐条钉死读写与隔离。
/// </summary>
public class GfxModeMemoTests
{
    private static string TempFile()
        => Path.Combine(Path.GetTempPath(), "qcontrol-gfxmemo-" + Guid.NewGuid().ToString("N")[..8],
                        "state", "gfx-modes.json");

    private static void Cleanup(string path)
    {
        try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
    }

    [Fact]
    public void 勾选承认按机器记一次_新实例还读得到()
    {
        var path = TempFile();
        try
        {
            var first = new GfxModeMemo(path);
            Assert.False(first.IsAcknowledged("a|b|c"));
            Assert.True(first.Acknowledge("a|b|c"));
            Assert.False(first.Acknowledge("a|b|c"));      // 记过就不再写盘

            var second = new GfxModeMemo(path);
            Assert.True(second.IsAcknowledged("a|b|c"));
            Assert.False(second.IsAcknowledged("x|y|z"));  // 别的机器不沾光
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 勾选承认与档位结论互不覆盖()
    {
        var path = TempFile();
        try
        {
            var memo = new GfxModeMemo(path);
            memo.Acknowledge("a|b|c");
            memo.Record("a|b|c", 2, accepted: true);

            var again = new GfxModeMemo(path);
            Assert.True(again.IsAcknowledged("a|b|c"));
            Assert.Equal([2], again.Accepted("a|b|c"));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 记下的结论新实例还读得到()
    {
        var path = TempFile();
        try
        {
            var first = new GfxModeMemo(path);
            Assert.Empty(first.Accepted("a|b|c"));
            Assert.True(first.Record("a|b|c", 2, accepted: true));

            var second = new GfxModeMemo(path);
            Assert.Equal([2], second.Accepted("a|b|c"));
            Assert.Empty(second.Rejected("a|b|c"));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 同一个档位只会待在一边()
    {
        var path = TempFile();
        try
        {
            var memo = new GfxModeMemo(path);
            memo.Record("a|b|c", 3, accepted: false);
            Assert.Equal([3], memo.Rejected("a|b|c"));

            // 后来换了个固件 / 重试成功：从 rejected 摘掉，记进 accepted
            memo.Record("a|b|c", 3, accepted: true);
            Assert.Equal([3], memo.Accepted("a|b|c"));
            Assert.Empty(memo.Rejected("a|b|c"));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 结论没变就不重复写盘()
    {
        var path = TempFile();
        try
        {
            var memo = new GfxModeMemo(path);
            Assert.True(memo.Record("a|b|c", 2, accepted: true));
            Assert.False(memo.Record("a|b|c", 2, accepted: true));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 不同机器互不影响()
    {
        var path = TempFile();
        try
        {
            var memo = new GfxModeMemo(path);
            memo.Record("a|b|c", 2, accepted: true);
            memo.Record("x|y|z", 3, accepted: false);

            Assert.Equal([2], memo.Accepted("a|b|c"));
            Assert.Empty(memo.Rejected("a|b|c"));
            Assert.Empty(memo.Accepted("x|y|z"));
            Assert.Equal([3], memo.Rejected("x|y|z"));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 脏值不记_没有身份也不记()
    {
        var path = TempFile();
        try
        {
            var memo = new GfxModeMemo(path);
            Assert.False(memo.Record("a|b|c", 0, accepted: true));
            Assert.False(memo.Record("a|b|c", 9, accepted: true));
            Assert.False(memo.Record(null, 2, accepted: true));
            Assert.Empty(memo.Accepted("a|b|c"));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 备忘里有非对象条目时不炸()
    {
        var path = TempFile();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var rows = new JsonObject();
            for (var i = 0; i < 40; i++) rows[$"bad{i}"] = 1;
            File.WriteAllText(path, new JsonObject { ["machines"] = rows }.ToJsonString());

            var memo = new GfxModeMemo(path);
            Assert.True(memo.Acknowledge("a|b|c"));   // 触发 Trim
            Assert.True(memo.IsAcknowledged("a|b|c"));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 两个实例各自记的确认不会互相覆盖()
    {
        // 绿色版被拷成两份同时跑时，写盘互斥只挡住原子替换，挡不住"各自拿着旧快照写回"。
        // 先写的那台必须还在，否则用户会看到"明明勾过又要勾"。
        var path = TempFile();
        try
        {
            var a = new GfxModeMemo(path);
            var b = new GfxModeMemo(path);

            Assert.True(a.Acknowledge("machine|A"));
            Assert.True(b.Acknowledge("machine|B"));

            var reopened = new GfxModeMemo(path);
            Assert.True(reopened.IsAcknowledged("machine|A"));
            Assert.True(reopened.IsAcknowledged("machine|B"));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 两个实例各自记的档位结论不会互相覆盖()
    {
        var path = TempFile();
        try
        {
            var a = new GfxModeMemo(path);
            var b = new GfxModeMemo(path);

            Assert.True(a.Record("machine", 1, accepted: true));
            Assert.True(b.Record("machine", 2, accepted: true));

            var reopened = new GfxModeMemo(path);
            Assert.Equal([1, 2], reopened.Accepted("machine"));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 文件坏了当作没记过()
    {
        var path = TempFile();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{ 这不是 JSON");

            var memo = new GfxModeMemo(path);
            Assert.Empty(memo.Accepted("a|b|c"));
            Assert.True(memo.Record("a|b|c", 1, accepted: true));   // 还能正常重写
        }
        finally { Cleanup(path); }
    }
}
