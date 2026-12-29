using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using QControl.Core.Localization;

namespace QControl.App;

internal sealed record CliInvocation(string Command, int Port, bool Json, IReadOnlyList<string> Args);

/// <summary>CLI 参数解析（纯逻辑，单测直接打这里）。</summary>
internal static class CliArgs
{
    public static CliInvocation Parse(string[] argv)
    {
        var port = 8765;
        var json = false;
        var rest = new List<string>();
        for (var i = 0; i < argv.Length; i++)
        {
            var a = argv[i];
            if (a == "--port" && i + 1 < argv.Length
                && int.TryParse(argv[i + 1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var p)
                && p is > 0 and < 65536)
            {
                port = p;
                i++;
            }
            else if (a == "--json") json = true;
            else rest.Add(a);
        }
        var cmd = rest.Count > 0 ? rest[0].ToLowerInvariant() : "help";
        return new CliInvocation(cmd, port, json, rest.Skip(1).ToList());
    }
}

internal sealed class CliClient(int port)
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly string _base = $"http://127.0.0.1:{port}";

    public (int Status, string Body) Send(string method, string path, string? json = null)
    {
        using var req = new HttpRequestMessage(new HttpMethod(method), _base + path);
        if (json is not null) req.Content = new StringContent(json, Encoding.UTF8, "application/json");
        if (method == "POST")
        {
            var token = ReadToken();
            if (token is null)
                throw new InvalidOperationException(
                    $"读不到写凭据 .api-token-{port}（仅管理员可读）；请在管理员终端运行，或改用界面。");
            req.Headers.TryAddWithoutValidation("X-QC-Token", token);
        }
        using var resp = _http.Send(req);
        using var reader = new StreamReader(resp.Content.ReadAsStream(), Encoding.UTF8);
        return ((int)resp.StatusCode, reader.ReadToEnd());
    }

    private string? ReadToken()
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, ".api-token-" + port);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch { return null; }
    }
}

/// <summary>
/// `QControl.exe --cli …`：通过本地 HTTP API 操作**正在运行**的实例（不另起后端、不提权）。
/// 写命令需要读取管理员凭据文件，所以要在管理员终端里跑；只读命令（status / get）不受限。
/// </summary>
internal static class Cli
{
    public static int Run(string[] argv)
    {
        var inv = CliArgs.Parse(argv);
        var client = new CliClient(inv.Port);
        try
        {
            return inv.Command switch
            {
                "status" => Status(client, inv),
                "mode" => Mode(client, inv),
                "brightness" => Brightness(client, inv),
                "automation" => Automation(client, inv),
                "get" => Get(client, inv),
                "post" => Post(client, inv),
                "help" or "-h" or "--help" => Help(),
                _ => Unknown(inv.Command),
            };
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("CLI: " + e.Message);
            return 2;
        }
    }

    internal static int? MapMode(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "office" => 1,
        "game" => 2,
        "beast" => 3,
        _ => null,
    };

    internal static string FormatStatus(JsonNode? node)
    {
        if (node is not JsonObject root) return "(no status)";
        static string V(JsonObject? o, string key)
            => o?[key] is JsonValue v ? v.ToString() : "?";
        var mode = root["perf"]?["mode"] is JsonValue mv ? mv.ToString() : "?";
        var batt = root["battery"] as JsonObject;
        var power = batt?["plugged"] is JsonValue pv && pv.TryGetValue<bool>(out var plugged)
            ? (plugged ? "AC" : "battery") : "?";
        var percent = V(batt, "percent");
        var cpu = root["cpu"] as JsonObject;
        var gpu = root["gpu"] as JsonObject;
        return string.Join(Environment.NewLine,
            $"mode={mode}  power={power}  battery={percent}%",
            $"cpu: temp={V(cpu, "temp")}  power={V(cpu, "power")}  usage={V(cpu, "usage")}",
            $"gpu: temp={V(gpu, "temp")}  power={V(gpu, "power")}  usage={V(gpu, "usage")}");
    }

    private static int Status(CliClient c, CliInvocation inv)
    {
        var r = c.Send("GET", "/api/status");
        if (r.Status != 200) return Fail(r);
        Console.WriteLine(inv.Json ? r.Body : FormatStatus(JsonNode.Parse(r.Body)));
        return 0;
    }

    private static int Mode(CliClient c, CliInvocation inv)
    {
        if (inv.Args.Count == 0)
        {
            var r = c.Send("GET", "/api/status");
            if (r.Status != 200) return Fail(r);
            Console.WriteLine(JsonNode.Parse(r.Body)?["perf"]?["mode"]?.ToString() ?? "?");
            return 0;
        }
        if (MapMode(inv.Args[0]) is not { } number)
        {
            Console.Error.WriteLine("用法: --cli mode [office|game|beast]");
            return 2;
        }
        return Print(c.Send("POST", "/api/ec/perf", new JsonObject { ["mode"] = number }.ToJsonString()));
    }

    private static int Brightness(CliClient c, CliInvocation inv)
    {
        if (inv.Args.Count != 1
            || !int.TryParse(inv.Args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var level)
            || level is < 0 or > 100)
        {
            Console.Error.WriteLine("用法: --cli brightness <0-100>");
            return 2;
        }
        return Print(c.Send("POST", "/api/display/brightness", new JsonObject { ["level"] = level }.ToJsonString()));
    }

    private static int Automation(CliClient c, CliInvocation inv)
    {
        var sub = inv.Args.Count > 0 ? inv.Args[0].ToLowerInvariant() : "show";
        switch (sub)
        {
            case "show":
                return Print(c.Send("GET", "/api/automation"));
            case "enable":
            case "disable":
            {
                var r = c.Send("GET", "/api/automation");
                if (r.Status != 200) return Fail(r);
                if (JsonNode.Parse(r.Body) is not JsonObject node) return Fail(r);
                node["enabled"] = sub == "enable";
                foreach (var extra in new[] { "ok", "active_rule_id", "last_event", "last_error" })
                    node.Remove(extra);
                return Print(c.Send("POST", "/api/automation", node.ToJsonString()));
            }
            case "set":
            {
                if (inv.Args.Count < 2 || !File.Exists(inv.Args[1]))
                {
                    Console.Error.WriteLine("用法: --cli automation set <rules.json>");
                    return 2;
                }
                var json = File.ReadAllText(inv.Args[1]);
                if (JsonNode.Parse(json) is not JsonObject)
                {
                    Console.Error.WriteLine("rules.json 必须是 JSON 对象（{enabled, rules}）");
                    return 2;
                }
                return Print(c.Send("POST", "/api/automation", json));
            }
            default:
                Console.Error.WriteLine("用法: --cli automation [show|enable|disable|set <rules.json>]");
                return 2;
        }
    }

    private static int Get(CliClient c, CliInvocation inv)
    {
        if (inv.Args.Count != 1)
        {
            Console.Error.WriteLine("用法: --cli get <path>");
            return 2;
        }
        return Print(c.Send("GET", inv.Args[0]));
    }

    private static int Post(CliClient c, CliInvocation inv)
    {
        if (inv.Args.Count < 1)
        {
            Console.Error.WriteLine("用法: --cli post <path> [json]");
            return 2;
        }
        var json = inv.Args.Count > 1 ? inv.Args[1] : "{}";
        return Print(c.Send("POST", inv.Args[0], json));
    }

    private static int Print((int Status, string Body) r)
    {
        if (r.Status is >= 200 and < 300)
        {
            Console.WriteLine(r.Body);
            return 0;
        }
        return Fail(r);
    }

    private static int Fail((int Status, string Body) r)
    {
        Console.Error.WriteLine($"HTTP {r.Status}: {r.Body}");
        return 1;
    }

    private static int Help()
    {
        Console.WriteLine("""
            用法: QControl.exe --cli <命令> [--port <n>] [--json]

              status                 当前模式 / 供电 / 电池 / CPU·GPU 读数
              mode [office|game|beast]  查看或切换性能模式
              brightness <0-100>     内建屏亮度
              automation show        查看自动化规则与运行态
              automation enable|disable  开关自动化
              automation set <file>  用 JSON 文件替换规则（{enabled, rules}）
              get <path>             调只读接口（如 /api/status、/api/guard）
              post <path> [json]     调写接口（需管理员终端，凭据从程序目录读取）

            写命令不另起后端，只操作正在运行的实例（默认 127.0.0.1:8765）。
            """);
        return 0;
    }

    private static int Unknown(string command)
    {
        Console.Error.WriteLine($"未知命令：{command}（--cli help 查看用法）");
        return 2;
    }
}
