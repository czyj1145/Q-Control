using System.Text.Json.Nodes;
using QControl.Core.Ec;
using QControl.Core.Model;

namespace QControl.Tests;

/// <summary>
/// 2026-12-07「不增体积降内存」那一批的两个纯函数改动。
///
/// 这两处都是**替换实现、不改语义**的热路径，所以测试要钉住的不是"新实现能跑"，
/// 而是"新实现与旧实现逐字节一致"：
///   · <see cref="EcFrame.Hex"/> 从 LINQ + 32 次 `ToString("X2")` 换成 `string.Create`，
///     它每拍都被读一次（快照的 `ec.raw`）—— 输出差一个空格，采集包与日志的对照就全错位；
///   · <see cref="JsonNumbers.Of"/> 从 `ToJsonString()` + 解析换成按装箱类型取值，
///     它每拍要读十来个数 —— 少认一种数值类型（比如 Int32）就会让"1 被当成读不到"，
///     而这个症状（配置明明写了却不生效）本项目已经踩过一次。
/// </summary>
public class MemAllocTests
{
    // ---------------------------------------------------------------- EcFrame.Hex

    [Fact]
    public void Hex_输出与旧写法逐字符一致()
    {
        var bytes = new byte[EcFrame.Size];
        for (var i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i * 7 + 0xA5);

        var expected = string.Join(" ", bytes.Select(x => x.ToString("X2")));
        Assert.Equal(expected, new EcFrame(bytes).Hex);
    }

    [Fact]
    public void Hex_全零帧是32个00()
    {
        var hex = EcFrame.Empty.Hex;
        Assert.Equal(95, hex.Length);                 // 32*2 + 31 个空格
        Assert.Equal(string.Join(" ", Enumerable.Repeat("00", 32)), hex);
    }

    [Fact]
    public void Hex_大写且空格分隔()
    {
        var bytes = new byte[EcFrame.Size];
        bytes[0] = 0xDE;
        bytes[1] = 0xAD;
        Assert.StartsWith("DE AD 00 00", new EcFrame(bytes).Hex);
    }

    // ---------------------------------------------------------------- JsonNumbers

    [Fact]
    public void 解析来的JSON数字能读成double()
    {
        var node = JsonNode.Parse("""{"a": 3.5, "b": 7, "c": "8"}""")!;
        Assert.Equal(3.5, JsonNumbers.Of(node["a"]));
        Assert.Equal(7, JsonNumbers.Of(node["b"]));
        Assert.Null(JsonNumbers.Of(node["c"]));       // 字符串不是数字节点（与旧实现一致）
    }

    [Fact]
    public void 强类型装箱的每种数值都能读()
    {
        // 这正是旧实现不敢用 TryGetValue<double> 的原因：Create(int) 底层是 Int32。
        Assert.Equal(1, JsonNumbers.Of(JsonValue.Create(1)));
        Assert.Equal(1, JsonNumbers.Of(JsonValue.Create(1L)));
        Assert.Equal(1, JsonNumbers.Of(JsonValue.Create((ulong)1)));
        Assert.Equal(1, JsonNumbers.Of(JsonValue.Create((short)1)));
        Assert.Equal(1, JsonNumbers.Of(JsonValue.Create((byte)1)));
        Assert.Equal(1, JsonNumbers.Of(JsonValue.Create((sbyte)1)));
        Assert.Equal(1, JsonNumbers.Of(JsonValue.Create(1u)));
        Assert.Equal(1, JsonNumbers.Of(JsonValue.Create((ushort)1)));
        Assert.Equal(1.5, JsonNumbers.Of(JsonValue.Create(1.5f)));
        Assert.Equal(1.5, JsonNumbers.Of(JsonValue.Create(1.5m)));
        Assert.Equal(1.5, JsonNumbers.Of(JsonValue.Create(1.5)));
    }

    [Fact]
    public void 非数字与空节点一律读不到()
    {
        Assert.Null(JsonNumbers.Of(null));
        Assert.Null(JsonNumbers.Of(JsonValue.Create(true)));
        Assert.Null(JsonNumbers.Of(JsonValue.Create("3")));
        Assert.Null(JsonNumbers.Of(new JsonObject()));
        Assert.Equal(-1, JsonNumbers.Or(JsonValue.Create("x"), -1));
    }

    [Fact]
    public void 负零与极大值不走样()
    {
        Assert.Equal(0, JsonNumbers.Of(JsonValue.Create(0)));
        Assert.Equal(-0.5, JsonNumbers.Of(JsonValue.Create(-0.5)));
        Assert.Equal(4294967295, JsonNumbers.Of(JsonValue.Create(uint.MaxValue)));
    }
}
