using System.IO;
using System.Text.Json.Nodes;

namespace QControl.App.Tests;

/// <summary>
/// `QControl.exe --replay &lt;pack&gt;` 的退出码契约（CI 就靠这三个码判红绿）：
///   0 = 回放一致；1 = 与包内记录有差异；2 = 包读不了 / 不是 JSON 对象 / 不是采集包。
///
/// 用仓库里的夹具 <c>ControlCenter/tests/fixtures/replay-pack.json</c>（由 Core 的
/// <c>PackReplayTests</c> 同一套构造器生成、并与当前推断逻辑自洽）。
/// </summary>
public sealed class ReplayCliTests
{
    private const string Prefix = "qcontrol-replay-test-";

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ControlCenter", "QControl.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根（ControlCenter/QControl.slnx），起点：" + AppContext.BaseDirectory);
    }

    private static string Fixture() => Path.Combine(RepoRoot(), "ControlCenter", "tests", "fixtures", "replay-pack.json");

    private static string TempFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), Prefix + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public void 夹具回放一致时退出码为零()
    {
        Assert.Equal(ReplayCli.ExitConsistent, ReplayCli.Run(Fixture()));
    }

    [Fact]
    public void 包内结论被改坏时退出码为一()
    {
        var pack = JsonNode.Parse(File.ReadAllText(Fixture()))!.AsObject();
        pack["observation"]!["guide"]!.AsArray()[0]!["value"] = "APMD 9";   // 与重算结果对不上
        var path = TempFile(pack.ToJsonString());
        try { Assert.Equal(ReplayCli.ExitDiff, ReplayCli.Run(path)); }
        finally { File.Delete(path); }
    }

    [Fact]
    public void 找不到包时退出码为二()
    {
        var missing = Path.Combine(Path.GetTempPath(), Prefix + Guid.NewGuid().ToString("N") + ".json");
        Assert.Equal(ReplayCli.ExitBadPack, ReplayCli.Run(missing));
    }

    [Theory]
    [InlineData("{ 这不是 json")]
    [InlineData("[1, 2, 3]")]                                            // 顶层不是对象
    [InlineData("{\"schema\":\"other\",\"identity\":{\"system_product\":\"x\"}}")] // 不是采集包
    public void 不是合法采集包时退出码为二(string body)
    {
        var path = TempFile(body);
        try { Assert.Equal(ReplayCli.ExitBadPack, ReplayCli.Run(path)); }
        finally { File.Delete(path); }
    }
}
