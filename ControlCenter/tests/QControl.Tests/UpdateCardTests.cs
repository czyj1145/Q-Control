using QControl.Core.Updates;

namespace QControl.Tests;

/// <summary>
/// 「检查更新」卡片的判定。原先这些都散在 <c>AboutView.RenderNewer</c> 里，
/// 界面项目不进测试工程 ⇒ "拿旧包去装"这种错只能靠人看出来。
/// </summary>
public class UpdateCardTests
{
    // ---- SameRelease：必须比 tag，且忽略大小写 ----

    [Fact]
    public void 同一个tag算同一版()
        => Assert.True(UpdateCard.SameRelease("v0.2.0", "v0.2.0"));

    [Fact]
    public void tag大小写不同也算同一版()
        => Assert.True(UpdateCard.SameRelease("V0.2.0", "v0.2.0"));

    [Fact]
    public void 版本不同就是旧包()
        => Assert.False(UpdateCard.SameRelease("v0.2.0", "v0.3.0"));

    [Theory]
    [InlineData(null, "v0.2.0")]
    [InlineData("v0.2.0", null)]
    [InlineData("v0.2.0", "")]
    [InlineData("v0.2.0", "   ")]
    public void 缺一边就不认(string? dlVersion, string? latestTag)
        => Assert.False(UpdateCard.SameRelease(dlVersion, latestTag));

    // ---- Stage：子状态 ----

    [Theory]
    [InlineData("probing", UpdateCardStage.Probing)]
    [InlineData("downloading", UpdateCardStage.Downloading)]
    [InlineData("cancelling", UpdateCardStage.Cancelling)]
    [InlineData("verifying", UpdateCardStage.Verifying)]
    [InlineData("ready", UpdateCardStage.Ready)]
    [InlineData("installing", UpdateCardStage.Installing)]
    [InlineData("error", UpdateCardStage.DownloadFailed)]
    [InlineData("idle", UpdateCardStage.Newer)]
    [InlineData(null, UpdateCardStage.Newer)]
    [InlineData("某个以后才加的状态", UpdateCardStage.Newer)]
    public void 同一版的下载状态映射(string? state, UpdateCardStage want)
        => Assert.Equal(want, UpdateCard.Stage(sameRelease: true, state));

    [Fact]
    public void 旧包不管什么状态都回到还没下()
    {
        Assert.Equal(UpdateCardStage.Newer, UpdateCard.Stage(false, "downloading"));
        Assert.Equal(UpdateCardStage.Newer, UpdateCard.Stage(false, "ready"));
    }

    [Theory]
    [InlineData("probing", true)]
    [InlineData("downloading", true)]
    [InlineData("verifying", true)]
    [InlineData("cancelling", false)]
    [InlineData("ready", false)]
    [InlineData("idle", false)]
    [InlineData(null, false)]
    public void 取消按钮只在真能取消的状态生效(string? state, bool want)
        => Assert.Equal(want, UpdateCard.CancelApplies(state));

    // ---- PickInstallerIndex：优先 setup，其次第一个 exe ----

    [Fact]
    public void 线上那三个附件选中setup包()
    {
        var names = new List<string?>
        {
            "QControl-0.1.0-setup-win-x64.exe",
            "QControl-0.1.0-portable-win-x64.zip",
            "SHA256.txt",
        };
        Assert.Equal(0, UpdateCard.PickInstallerIndex(names));
    }

    [Fact]
    public void setup不在第一位也优先选它()
    {
        var names = new List<string?> { "portable.exe", "QControl-0.2.0-Setup.exe" };
        Assert.Equal(1, UpdateCard.PickInstallerIndex(names));
    }

    [Fact]
    public void 没有setup就取第一个exe()
    {
        var names = new List<string?> { "a.zip", "first.exe", "second.exe" };
        Assert.Equal(1, UpdateCard.PickInstallerIndex(names));
    }

    [Fact]
    public void 没有exe返回负一()
    {
        Assert.Equal(-1, UpdateCard.PickInstallerIndex(new List<string?> { "a.zip", "SHA256.txt" }));
        Assert.Equal(-1, UpdateCard.PickInstallerIndex(new List<string?>()));
    }

    [Fact]
    public void 空名字与大小写后缀都要认()
    {
        var names = new List<string?> { null, "", "SETUP.EXE" };
        Assert.Equal(2, UpdateCard.PickInstallerIndex(names));
    }

    [Fact]
    public void 文件名里带exe但不是exe后缀的不算()
    {
        var names = new List<string?> { "setup.exe.txt", "real.exe" };
        Assert.Equal(1, UpdateCard.PickInstallerIndex(names));
    }

    // ---- ReadyTip：悬停详情的拼法 ----

    [Fact]
    public void 四条信息齐全时按顺序各占一行()
    {
        var tip = UpdateCard.ReadyTip(
            target: @"C:\Program Files\Q-Control",
            portable: false,
            file: "QControl-0.2.0-setup-win-x64.exe",
            sha256: "abc123",
            tag: "v0.2.0",
            version: "0.2.0");

        var lines = tip.Split('\n');
        Assert.Equal(3, lines.Length);   // 目标 / 安装包 / 校验和（非便携版不追加提醒）
        Assert.StartsWith("安装到：", lines[0]);
        Assert.Equal("安装包：QControl-0.2.0-setup-win-x64.exe", lines[1]);
        Assert.Equal("SHA256：abc123", lines[2]);
    }

    [Fact]
    public void 便携版多一句提醒()
    {
        var tip = UpdateCard.ReadyTip(null, portable: true, null, null, "v0.2.0", "0.2.0");
        Assert.Contains("不是安装版", tip);
    }

    [Fact]
    public void 什么都没有时退回发布号_tag优先()
    {
        Assert.Equal("发布 v0.2.0", UpdateCard.ReadyTip(null, false, null, null, "v0.2.0", "0.2.0"));
        Assert.Equal("发布 0.2.0", UpdateCard.ReadyTip(null, false, null, null, null, "0.2.0"));
    }

    [Fact]
    public void 空字符串与null等价_都当没有()
    {
        Assert.Equal("发布 v0.2.0",
            UpdateCard.ReadyTip("", false, "", "", "v0.2.0", null));
    }

    // ---- Pending：从本机版本起、所有还没装的版本（更新说明按它分节）----

    private static ReleaseInfo Rel(string tag, bool pre = false)
        => new(tag, tag, "正文", "https://example.com/" + tag, null, pre, []);

    [Fact]
    public void 隔了几个版本时每一版都留下且最新在前()
    {
        var all = new[] { Rel("v0.1.1"), Rel("v0.3.0"), Rel("v0.2.0"), Rel("v0.1.0") };

        Assert.Equal(["0.3.0", "0.2.0", "0.1.1"],
            UpdateCard.Pending(all, "0.1.0", "v0.3.0").Select(r => r.Version));
    }

    [Fact]
    public void 本机这一版和更旧的都不进列表()
    {
        var all = new[] { Rel("v0.1.0"), Rel("v0.0.9") };
        Assert.Empty(UpdateCard.Pending(all, "0.1.0", "v0.1.0"));
    }

    [Fact]
    public void 别的预发布不混进来_要装的那一版除外()
    {
        var all = new[] { Rel("v0.4.0-beta.1", pre: true), Rel("v0.3.0") };

        // 这次要装的是正式版 0.3.0：beta 的说明不该出现（用户根本装不到它）
        Assert.Equal(["0.3.0"],
            UpdateCard.Pending(all, "0.2.0", "v0.3.0").Select(r => r.Version));

        // 这次要装的正是那个 beta：它就是"待更新"的那一版
        Assert.Equal(["0.4.0-beta.1", "0.3.0"],
            UpdateCard.Pending(all, "0.2.0", "v0.4.0-beta.1").Select(r => r.Version));
    }

    [Fact]
    public void 比latest还新的条目丢掉()
    {
        // 列表与 latest 不一致（刚发了新版、latest 还是缓存的）：装不到的版本别在说明里承诺
        var all = new[] { Rel("v0.5.0"), Rel("v0.4.0") };
        Assert.Equal(["0.4.0"], UpdateCard.Pending(all, "0.3.0", "v0.4.0").Select(r => r.Version));
    }

    [Fact]
    public void 重复版本只留一条_版本号认不出的丢掉()
    {
        var all = new[] { Rel("v0.2.0"), Rel("v0.2.0"), Rel("nightly") };
        Assert.Equal(["0.2.0"], UpdateCard.Pending(all, "0.1.0", "v0.2.0").Select(r => r.Version));
    }

    [Fact]
    public void 最多只留max节()
    {
        var all = new[] { Rel("v0.2.0"), Rel("v0.3.0"), Rel("v0.4.0"), Rel("v0.5.0") };
        Assert.Equal(2, UpdateCard.Pending(all, "0.1.0", "v0.5.0", max: 2).Count);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nightly")]
    public void 本机版本号认不出时一律返回空(string? current)
        => Assert.Empty(UpdateCard.Pending([Rel("v0.2.0")], current, "v0.2.0"));

    [Fact]
    public void 空列表或null都不抛()
    {
        Assert.Empty(UpdateCard.Pending(null, "0.1.0", "v0.2.0"));
        Assert.Empty(UpdateCard.Pending([], "0.1.0", "v0.2.0"));
    }
}
