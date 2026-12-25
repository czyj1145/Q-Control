using QControl.Core.Updates;

namespace QControl.Tests;

/// <summary>
/// 版本比较与 release 解析 —— 检查更新的全部"判断逻辑"都在这里，不联网。
///
/// 这些用例防的是**误报**：把测试版当正式版推、把没发布的仓库当新版本、
/// 把代理返回的 HTML 登录页当 JSON。误报的代价是用户点进一个空发布页，
/// 之后就再也不信这个提示了。
/// </summary>
public sealed class UpdateVersionTests
{
    // ---------------------------------------------------------------- SemVer

    [Theory]
    [InlineData("0.1.0", 0, 1, 0, null)]
    [InlineData("v0.2.0", 0, 2, 0, null)]
    [InlineData("V1.2.3", 1, 2, 3, null)]
    [InlineData("0.2", 0, 2, 0, null)]
    [InlineData("3", 3, 0, 0, null)]
    [InlineData("1.0.0-beta.2", 1, 0, 0, "beta.2")]
    [InlineData("1.0.0-rc-1", 1, 0, 0, "rc-1")]
    // 构建元数据不参与比较（那是源码链接，不是版本语义）
    [InlineData("0.1.0+617ceb3", 0, 1, 0, null)]
    public void 解析_认得各种写法(string text, int major, int minor, int patch, string? pre)
    {
        Assert.True(SemVer.TryParse(text, out var v));
        Assert.Equal(major, v.Major);
        Assert.Equal(minor, v.Minor);
        Assert.Equal(patch, v.Patch);
        Assert.Equal(pre, v.Pre);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("nightly")]
    [InlineData("v")]
    [InlineData("0.1.0.0")]          // 四段是 Windows 文件版本，不是语义版本
    [InlineData("1.0.0-beta..1")]    // 空段非法
    [InlineData("-1.0.0")]
    [InlineData("0.3. 6")]           // int.TryParse 认前导空白，SemVer 不认
    [InlineData("0.3 .6")]           // 段内尾随空白同理（整体 Trim 只管两端）
    [InlineData("+0.3.6")]           // int.TryParse 认正号，SemVer 不认
    public void 解析_不合法就老实说不知道(string? text)
    {
        Assert.False(SemVer.TryParse(text, out _));
    }

    [Theory]
    [InlineData("0.2.0", "0.1.0")]
    [InlineData("0.2.0", "0.2.0-beta")]
    [InlineData("0.2.0-beta", "0.2.0-alpha")]
    [InlineData("0.2.0-beta.2", "0.2.0-beta")]
    [InlineData("0.2.0-rc.1", "0.2.0-beta.2")]
    [InlineData("0.2.1", "0.2.0")]
    [InlineData("1.0.0", "0.99.99")]
    public void 比较_新的那个更大(string newer, string older)
    {
        Assert.True(SemVer.TryParse(newer, out var a));
        Assert.True(SemVer.TryParse(older, out var b));
        Assert.True(a.IsNewerThan(b), $"{newer} 应该比 {older} 新");
        Assert.False(b.IsNewerThan(a));
    }

    [Theory]
    // SemVer：数字标识符优先级低于字母数字标识符；"-1" 含连字符，不是数字段。
    [InlineData("1.0.0-rc.-1", "1.0.0-rc.1")]
    public void 比较_带符号的预发布段按字母数字段处理(string newer, string older)
    {
        Assert.True(SemVer.TryParse(newer, out var a));
        Assert.True(SemVer.TryParse(older, out var b));
        Assert.True(a.IsNewerThan(b), $"{newer} 应该比 {older} 新");
        Assert.False(b.IsNewerThan(a));
    }

    [Theory]
    [InlineData("0.2", "0.2.0")]
    [InlineData("v0.1.0", "0.1.0")]
    [InlineData("0.1.0+abc123", "0.1.0")]
    public void 比较_写法不同但语义相同(string a, string b)
    {
        Assert.True(SemVer.TryParse(a, out var x));
        Assert.True(SemVer.TryParse(b, out var y));
        Assert.Equal(0, x.CompareTo(y));
        Assert.False(x.IsNewerThan(y));
    }

    // ---------------------------------------------------------------- release 解析

    private const string Repo = "https://github.com/czyj1145/Q-Control";

    /// <summary>GitHub 的真实形状（只留我们用到的键）。</summary>
    private const string GitHubJson = """
    {
      "tag_name": "v0.2.0",
      "name": "0.2.0",
      "body": "散热页重做\n修复曲线回弹",
      "html_url": "https://github.com/czyj1145/Q-Control/releases/tag/v0.2.0",
      "published_at": "2026-10-20T12:00:00Z",
      "prerelease": false,
      "draft": false,
      "assets": [
        { "name": "QControl-0.2.0-setup-win-x64.exe", "size": 131072000,
          "browser_download_url": "https://github.com/czyj1145/Q-Control/releases/download/v0.2.0/QControl-0.2.0-setup-win-x64.exe" }
      ]
    }
    """;

    [Fact]
    public void GitHub_能认出新版与附件()
    {
        Assert.True(ReleaseFeed.TryParse(FeedKind.GitHub, GitHubJson, Repo, out var info, out var err));
        Assert.Null(err);
        Assert.NotNull(info);
        Assert.Equal("v0.2.0", info!.Tag);
        Assert.Equal("0.2.0", info.Version);          // 界面上不该出现前导 v
        Assert.Equal("2026-10-20T12:00:00Z", info.PublishedAt);
        Assert.False(info.Prerelease);
        Assert.Single(info.Assets);
        Assert.Equal(131072000, info.Assets[0].Size);
        Assert.StartsWith("https://github.com/", info.Assets[0].Url);
        Assert.Equal("https://github.com/czyj1145/Q-Control/releases/tag/v0.2.0", info.Url);
    }

    /// <summary>Gitee 的形状：没有 html_url（要自己拼），时间字段叫 created_at。</summary>
    private const string GiteeJson = """
    {
      "id": 123456,
      "tag_name": "v0.2.0",
      "target_commitish": "main",
      "prerelease": false,
      "name": "0.2.0",
      "body": "散热页重做",
      "created_at": "2026-10-20T12:00:00+08:00"
    }
    """;

    [Fact]
    public void Gitee_没有html_url_时自己拼发布页()
    {
        Assert.True(ReleaseFeed.TryParse(FeedKind.Gitee, GiteeJson,
            "https://gitee.com/czyj1145/Q-Control", out var info, out _));
        Assert.NotNull(info);
        Assert.Equal("0.2.0", info!.Version);
        Assert.Equal("2026-10-20T12:00:00+08:00", info.PublishedAt);
        Assert.Equal("https://gitee.com/czyj1145/Q-Control/releases/tag/v0.2.0", info.Url);
        Assert.Empty(info.Assets);
    }

    [Fact]
    public void 没发布过_返回失败并带上游原话()
    {
        // GitHub 私有仓库匿名访问就是这个响应 —— 必须说清"没发布"，而不是"解析失败"
        Assert.False(ReleaseFeed.TryParse(FeedKind.GitHub, """{"message":"Not Found"}""",
            Repo, out var info, out var err));
        Assert.Null(info);
        Assert.Contains("Not Found", err);
    }

    [Fact]
    public void 代理返回的_HTML不被当成JSON()
    {
        Assert.False(ReleaseFeed.TryParse(FeedKind.GitHub,
            "<html><body>请先登录企业网关</body></html>", Repo, out _, out var err));
        Assert.Contains("不是 JSON", err);
    }

    [Fact]
    public void 缺tag_name_算失败而不是猜成0点0点0()
    {
        // 猜成 0.0.0 会立刻变成"有新版"的误报 —— 宁可不显示
        Assert.False(ReleaseFeed.TryParse(FeedKind.GitHub, """{"name":"某个版本"}""",
            Repo, out _, out var err));
        Assert.Contains("tag_name", err);
    }

    // ---- 发布列表（一次拿回好几版，用来把跳过的版本写进更新说明）----

    [Fact]
    public void 发布列表_逐条解析并跳过缺版本号的条目()
    {
        var older = GitHubJson.Replace("0.2.0", "0.1.5");
        var json = "[" + GitHubJson + ",{\"name\":\"草稿，没有 tag\"}," + older + "]";

        Assert.True(ReleaseFeed.TryParseList(FeedKind.GitHub, json, Repo, out var list, out var err));
        Assert.Null(err);
        Assert.Equal(["v0.2.0", "v0.1.5"], list.Select(r => r.Tag));
        Assert.Equal("0.1.5", list[1].Version);
    }

    [Fact]
    public void 发布列表_忽略非对象并保留旧版附件字段()
    {
        const string json = """
            [null, 42, [], {"tag_name":" v1 ", "attach_files":[{"filename":"app.zip","download_url":"link"}]}]
            """;
        Assert.True(ReleaseFeed.TryParseList(FeedKind.Gitee, json, Repo, out var list, out var error));
        Assert.Null(error);
        var release = Assert.Single(list);
        Assert.Equal("v1", release.Tag);
        Assert.Equal(new ReleaseAsset("app.zip", 0, "link"), Assert.Single(release.Assets));
    }

    [Fact]
    public void 发布列表_空数组算失败()
    {
        Assert.False(ReleaseFeed.TryParseList(FeedKind.GitHub, "[]", Repo, out var list, out var err));
        Assert.Empty(list);
        Assert.Contains("没有带版本号", err);
    }

    [Fact]
    public void 发布列表_单个发布对象也能吃下()
    {
        // 有的源在没有列表时回一个单条发布：能认就认（少一节好过整段报错）
        Assert.True(ReleaseFeed.TryParseList(FeedKind.Gitee, GiteeJson,
            "https://gitee.com/czyj1145/Q-Control", out var list, out var err));
        Assert.Null(err);
        Assert.Single(list);
        Assert.Equal("v0.2.0", list[0].Tag);
    }

    [Fact]
    public void 发布列表_被代理拦下时如实失败()
    {
        Assert.False(ReleaseFeed.TryParseList(FeedKind.GitHub,
            "<html>请先登录</html>", Repo, out _, out var err));
        Assert.Contains("不是 JSON", err);
    }

    // ---------------------------------------------------------------- 更新卡片

    private static ReleaseInfo Rel(string tag) => new(tag, null, null, "", null, false, []);

    [Fact]
    public void 待更新列表按版本号去重_不按版本字符串()
    {
        // v0.3 / v0.3.0 / 0.3.0 是同一个版本：只该在「更新内容」里出现一节。
        var all = new[] { Rel("v0.3"), Rel("v0.3.0"), Rel("0.3.0"), Rel("v0.2.0") };

        var pending = UpdateCard.Pending(all, "0.2.0", "v0.3.0");

        var only = Assert.Single(pending);
        Assert.Equal("v0.3.0", only.Tag);
        Assert.Equal("0.3.0", only.Version);
    }
}
