using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 「这台机器实测是三路风扇」的跨重启备忘（`state\fan-count.json`）。
///
/// 为什么值得单测：它只在**别人的机器**上生效（本机两风扇），一旦记错，
/// 症状是"某台两风扇机上凭空多一个 SYS 圈"或者"重启后照样丢"。
/// 这里钉死三件事：写得进/读得出（重启 = 新实例）、身份键不同的机器互不影响、
/// 文件坏了当作没记过（绝不能因为备忘把读状态搞崩）。
/// </summary>
public class FanCountMemoTests
{
    private static string TempFile()
        => Path.Combine(Path.GetTempPath(), "qcontrol-memo-" + Guid.NewGuid().ToString("N")[..8],
                        "state", "fan-count.json");

    [Fact]
    public void 记下的路数新实例还读得到()
    {
        var path = TempFile();
        try
        {
            var first = new FanCountMemo(path);
            Assert.Null(first.Get("a|b|c"));
            Assert.True(first.Set("a|b|c", 3, "sys_probe", 0x33));

            // 新实例 = 重启后重新读盘
            var second = new FanCountMemo(path);
            Assert.Equal(3, second.Get("a|b|c"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
        }
    }

    [Fact]
    public void SKU值跨重启还读得到()
    {
        // 0x0201 读空时要用它重走档案升级（只顶风扇路数会丢 Logo 灯 / 背光分区）
        var path = TempFile();
        try
        {
            var first = new FanCountMemo(path);
            Assert.Null(first.GetSku("a|b|c"));
            Assert.True(first.Set("a|b|c", 3, "sku", 0x33));

            var second = new FanCountMemo(path);          // 新实例 = 重启后重新读盘
            Assert.Equal(0x33u, second.GetSku("a|b|c"));
            Assert.Equal(3, second.Get("a|b|c"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void 实测判出的备忘不会被当成SKU证据(bool withSku)
    {
        // sys_probe 那条路会顺手记下当时的 SKU（可能是串帧脏值）。
        // 不管带不带，都不能拿它去升档案 —— 那会把 Logo 灯/背光分区也带出来。
        var path = TempFile();
        try
        {
            var memo = new FanCountMemo(path);
            Assert.True(memo.Set("a|b|c", 3, "sys_probe", withSku ? 0x33 : null));
            Assert.Null(memo.GetSku("a|b|c"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
        }
    }

    [Fact]
    public void 不同机器的记录互不影响()
    {
        var path = TempFile();
        try
        {
            var memo = new FanCountMemo(path);
            memo.Set(FanCountMemo.KeyFor("Colorful", "G16 Pro", "NL5"), 3, "sys_probe");
            memo.Set(FanCountMemo.KeyFor("Thunderobot", "Leiren 16", "NL5"), 2, "sku");

            var again = new FanCountMemo(path);
            Assert.Equal(3, again.Get(FanCountMemo.KeyFor("Colorful", "G16 Pro", "NL5")));
            Assert.Equal(2, again.Get(FanCountMemo.KeyFor("Thunderobot", "Leiren 16", "NL5")));
            Assert.Null(again.Get(FanCountMemo.KeyFor("Other", "Laptop", "X")));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
        }
    }

    [Fact]
    public void 身份键归一化大小写与空白()
    {
        Assert.Equal("colorful|g16 pro|nl5",
            FanCountMemo.KeyFor("  Colorful ", "G16 Pro", "NL5 "));
        // 三项全空 ⇒ 没有身份，别记（记了也认不回是哪台机）
        Assert.Null(FanCountMemo.KeyFor(null, "", "   "));
    }

    [Fact]
    public void 文件坏了当作没记过()
    {
        var path = TempFile();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "{ 这不是 JSON");

            var memo = new FanCountMemo(path);
            Assert.Null(memo.Get("a|b|c"));
            // 坏文件不影响后续写入
            Assert.True(memo.Set("a|b|c", 3, "sys_probe"));
            Assert.Equal(3, new FanCountMemo(path).Get("a|b|c"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
        }
    }

    [Fact]
    public void 运行时探测不抹掉SKU认领的证据()
    {
        // SKU 认领是权威来源；sys_probe 顺手记的 SKU 可能来自串帧，不能把 source/sku 顶掉。
        // 否则下次开机 0x0201 读空时 GetSku 恒为 null，Logo 灯与背光分区又退回家族档案。
        var path = TempFile();
        try
        {
            var memo = new FanCountMemo(path);
            Assert.True(memo.Set("a|b|c", 3, "sku", 0x33));
            memo.Set("a|b|c", 3, "sys_probe", 0x38);

            Assert.Equal(0x33u, new FanCountMemo(path).GetSku("a|b|c"));
            Assert.Equal(3, new FanCountMemo(path).Get("a|b|c"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
        }
    }

    [Fact]
    public void 备忘里有非对象条目时不炸()
    {
        // 与 fan-rpm-peak 同一类坑：Trim 直接对 machines 的每个值取 at，
        // 标量条目会让 JsonNode 的索引器抛 InvalidOperationException。
        var path = TempFile();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var rows = new JsonObject();
            for (var i = 0; i < 40; i++) rows[$"bad{i}"] = 1;
            File.WriteAllText(path, new JsonObject { ["machines"] = rows }.ToJsonString());

            var memo = new FanCountMemo(path);
            Assert.True(memo.Set("a|b|c", 3, "sys_probe"));
            Assert.Equal(3, memo.Get("a|b|c"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(5)]
    [InlineData(-1)]
    public void 非法路数不记(int fans)
    {
        var path = TempFile();
        try
        {
            var memo = new FanCountMemo(path);
            Assert.False(memo.Set("a|b|c", fans, "sys_probe"));
            Assert.Null(new FanCountMemo(path).Get("a|b|c"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
        }
    }

    [Fact]
    public void 两个实例各自记的路数不会互相覆盖()
    {
        // 绿色版被拷成两份同时跑时，写盘互斥只挡住原子替换，挡不住"各自拿着旧快照写回"。
        // 先写的那台必须还在，否则用户看到的是"重启后第三个风扇又不见了"。
        var path = TempFile();
        try
        {
            var a = new FanCountMemo(path);
            var b = new FanCountMemo(path);

            Assert.True(a.Set("machine|A", 3, "sku", 0x33));
            Assert.True(b.Set("machine|B", 2, "sys_probe"));

            var reopened = new FanCountMemo(path);
            Assert.Equal(3, reopened.Get("machine|A"));
            Assert.Equal(0x33u, reopened.GetSku("machine|A"));
            Assert.Equal(2, reopened.Get("machine|B"));
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
        }
    }

    [Fact]
    public void 同一台机器同一路数不重复写盘()
    {
        var path = TempFile();
        try
        {
            var memo = new FanCountMemo(path);
            Assert.True(memo.Set("a|b|c", 3, "sys_probe"));
            Assert.False(memo.Set("a|b|c", 3, "sys_probe"));   // 没变 ⇒ 不写
            Assert.True(memo.Set("a|b|c", 4, "sys_probe"));    // 变了 ⇒ 写
        }
        finally
        {
            try { Directory.Delete(Path.GetDirectoryName(Path.GetDirectoryName(path))!, true); } catch { }
        }
    }
}
