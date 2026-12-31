using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 档案 <c>ec.ecram_read</c> 偏移表的解析：十六进制 / 十进制都认，
/// 形状不对或越界的项跳过（不整份报废），没声明 = 空表 = 功能关闭。
/// </summary>
public class EcramReadSpecTests
{
    [Fact]
    public void 十六进制与十进制偏移都能解析()
    {
        var spec = new EcSpec(JsonNode.Parse("""{"ecram_read":{"heatsink_temp":"0x59","fan1_duty":46}}"""));
        Assert.Equal(0x59, spec.EcramRead["heatsink_temp"]);
        Assert.Equal(46, spec.EcramRead["fan1_duty"]);
        Assert.Equal(2, spec.EcramRead.Count);
    }

    [Fact]
    public void 越界与形状不对的项跳过()
    {
        var spec = new EcSpec(JsonNode.Parse("""{"ecram_read":{"bad_negative":-1,"bad_over":"0x100","bad_bool":true,"bad_text":"x","ok":"0x2E"}}"""));
        var kv = Assert.Single(spec.EcramRead);
        Assert.Equal("ok", kv.Key);
        Assert.Equal(0x2E, kv.Value);
    }

    [Fact]
    public void 没声明就是空表功能关闭()
    {
        Assert.Empty(new EcSpec(JsonNode.Parse("{}")).EcramRead);
        Assert.Empty(new EcSpec(JsonNode.Parse("""{"ecram_read":{}}""")).EcramRead);
        Assert.Empty(new EcSpec(JsonNode.Parse("""{"ecram_read":[]}""")).EcramRead);
    }

    [Fact]
    public void 空键名跳过()
    {
        var spec = new EcSpec(JsonNode.Parse("""{"ecram_read":{"":"0x59"}}"""));
        Assert.Empty(spec.EcramRead);
    }
}
