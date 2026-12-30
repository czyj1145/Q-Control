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

    [Fact]
    public void 路由表与令牌保护双向对齐_新增写口不会漏保护()
    {
        var endpoints = Router.AllEndpoints.ToList();
        var registered = endpoints.Select(e => (e.Method, e.Path)).ToHashSet();
        var writes = endpoints
            .Where(e => e.Method == "POST" && e.Path != "/api/app/quit")
            .Select(e => e.Path)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.NotEmpty(writes);
        foreach (var path in writes)
            Assert.True(ApiAuth.RequiresToken("POST", path), $"POST 写口漏了令牌保护：{path}");

        // 唯一豁免的退出口必须真的注册、且确实豁免（否则普通用户的 stop.cmd 会失效）
        Assert.Contains(("POST", "/api/app/quit"), registered);
        Assert.False(ApiAuth.RequiresToken("POST", "/api/app/quit"));

        // GET 调试口虽然只读，但会绕过常规通道 / 大量写盘；路径必须与路由表一致，
        // 否则 RequiresToken 里写错一个字符就会让保护静默落空。
        foreach (var path in new[] { "/api/debug/ecram", "/api/debug/acpi" })
        {
            Assert.Contains(("GET", path), registered);
            Assert.True(ApiAuth.RequiresToken("GET", path), $"调试口漏了令牌保护：{path}");
        }
    }
}

public class RouterContractTests
{
    [Fact]
    public void 对象响应直接输出原契约的UTF8字节()
    {
        var body = new JsonObject { ["中文"] = "引号\"、换行\n和反斜杠\\", ["缺失"] = null, ["值"] = 1.25 };
        var expected = System.Text.Json.JsonSerializer.Serialize(body, ApiResponse.JsonOptions);
        var response = ApiResponse.Json(body, 409);
        Assert.Equal(409, response.Status);
        Assert.Equal(ApiResponse.JsonContentType, response.ContentType);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(expected), response.Body);
        Assert.Equal(response.Body, ApiResponse.Json(expected).Body);
    }

    [Fact]
    public void 自动化端点已注册且方法唯一()
    {
        var endpoints = Router.AllEndpoints.ToList();
        Assert.Contains(endpoints, e => e.Method == "GET" && e.Path == "/api/automation");
        Assert.Contains(endpoints, e => e.Method == "POST" && e.Path == "/api/automation");
        Assert.Equal(endpoints.Count, endpoints.Select(e => (e.Method, e.Path)).Distinct().Count());
    }
}
