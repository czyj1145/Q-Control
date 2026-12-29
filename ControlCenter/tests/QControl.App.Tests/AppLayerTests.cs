using System.Text.Json.Nodes;
using QControl.App.Http;

namespace QControl.App.Tests;

public class CliTests
{
    [Fact]
    public void 解析端口与json开关()
    {
        var inv = CliArgs.Parse(["mode", "game", "--port", "9000", "--json"]);
        Assert.Equal("mode", inv.Command);
        Assert.Equal(9000, inv.Port);
        Assert.True(inv.Json);
        Assert.Equal(["game"], inv.Args);
    }

    [Fact]
    public void 默认端口与帮助命令()
    {
        var inv = CliArgs.Parse([]);
        Assert.Equal("help", inv.Command);
        Assert.Equal(8765, inv.Port);
        Assert.False(inv.Json);
    }

    [Theory]
    [InlineData("office", 1)]
    [InlineData("GAME", 2)]
    [InlineData(" beast ", 3)]
    [InlineData("turbo", null)]
    public void 模式名映射(string name, int? expected)
        => Assert.Equal(expected, Cli.MapMode(name));

    [Fact]
    public void 状态摘要包含模式供电与读数()
    {
        var node = JsonNode.Parse("""
            {"perf":{"mode":"game"},"battery":{"plugged":true,"percent":80},
             "cpu":{"temp":62,"power":35,"usage":12},
             "gpu":{"temp":50,"power":20,"usage":3}}
            """);
        var text = Cli.FormatStatus(node);
        Assert.Contains("mode=game", text);
        Assert.Contains("power=AC", text);
        Assert.Contains("battery=80%", text);
        Assert.Contains("cpu: temp=62", text);
        Assert.Contains("gpu: temp=50", text);
    }

    [Fact]
    public void 缺字段时用占位符而不抛异常()
    {
        var text = Cli.FormatStatus(JsonNode.Parse("{}"));
        Assert.Contains("mode=?", text);
        Assert.Contains("power=?", text);
    }
}

public class ApiAuthTests
{
    [Theory]
    [InlineData("POST", "/api/automation", true)]
    [InlineData("GET", "/api/automation", false)]
    [InlineData("POST", "/api/app/quit", false)]
    [InlineData("GET", "/api/debug/ecram", true)]
    [InlineData("GET", "/api/status", false)]
    public void 写接口与调试直读需要令牌(string method, string path, bool expected)
        => Assert.Equal(expected, ApiAuth.RequiresToken(method, path));

    [Fact]
    public void 令牌头支持直接头与Bearer()
    {
        var direct = new Dictionary<string, string> { ["X-QC-Token"] = " abc " };
        Assert.Equal("abc", ApiAuth.TokenOf(direct));

        var bearer = new Dictionary<string, string> { ["Authorization"] = "Bearer xyz" };
        Assert.Equal("xyz", ApiAuth.TokenOf(bearer));

        Assert.Null(ApiAuth.TokenOf(new Dictionary<string, string>()));
    }
}

public class RouterContractTests
{
    [Fact]
    public void 自动化端点已注册且方法唯一()
    {
        var endpoints = Router.AllEndpoints.ToList();
        Assert.Contains(endpoints, e => e.Method == "GET" && e.Path == "/api/automation");
        Assert.Contains(endpoints, e => e.Method == "POST" && e.Path == "/api/automation");
        Assert.Equal(endpoints.Count, endpoints.Select(e => (e.Method, e.Path)).Distinct().Count());
    }
}
