using QControl.App.Updates;
using QControl.Core.Updates;

namespace QControl.App.Tests;

/// <summary>
/// 更新下载通道的拼装与优先级：国内用户直连 GitHub 发布附件经常超时，
/// 通道列表必须把 Gitee 放前头，并在某一家 API 没给地址时用镜像模板补齐。
/// </summary>
public sealed class UpdateDownloadChannelTests
{
    private const string Name = "QControl-0.5.1-setup-win-x64.exe";
    private const string GhUrl = "https://github.com/czyj1145/Q-Control/releases/download/v0.5.1/" + Name;
    private const string GiteeUrl = "https://gitee.com/czyj1145/Q-Control/releases/download/v0.5.1/" + Name;

    private static ReleaseAsset Asset(string url) => new(Name, 3_600_000, url);

    private static ReleaseInfo Info(params ReleaseAsset[] assets) =>
        new("v0.5.1", "Q-Control 0.5.1", "notes", "https://example.com/release", "2026-12-31", false, assets);

    [Fact]
    public void 两家都给地址时Gitee优先于GitHub()
    {
        var latest = Info(Asset(GhUrl));
        var found = new (FeedKind, ReleaseInfo)[]
        {
            (FeedKind.GitHub, latest),
            (FeedKind.Gitee, Info(Asset(GiteeUrl))),
        };

        var channels = UpdateDownload.BuildChannels(latest, Asset(GhUrl), found, allowMirrors: true);

        Assert.Equal(["Gitee", "GitHub"], channels.Select(c => c.Name));
        Assert.Equal(GiteeUrl, channels[0].Url);
        Assert.Equal(GhUrl, channels[1].Url);
        Assert.True(channels[0].Priority < channels[1].Priority);
    }

    [Fact]
    public void 只有一家API可用时用镜像模板补齐另一家()
    {
        var latest = Info(Asset(GhUrl));

        var channels = UpdateDownload.BuildChannels(
            latest, Asset(GhUrl), [(FeedKind.GitHub, latest)], allowMirrors: true);

        Assert.Equal(["GitHub", "Gitee"], channels.Select(c => c.Name));
        Assert.Equal(GiteeUrl, channels[1].Url);
    }

    [Fact]
    public void 调试假源不加真仓库镜像()
    {
        const string url = "https://127.0.0.1:9876/" + Name;
        var latest = Info(Asset(url));
        var asset = Asset(url);

        var channels = UpdateDownload.BuildChannels(
            latest, asset, [(FeedKind.GitHub, latest)], allowMirrors: false);

        Assert.Single(channels);
        Assert.Equal(url, channels[0].Url);
    }

    [Fact]
    public void 非https地址与重复地址都被拦下()
    {
        var latest = Info(Asset("http://github.com/bad/" + Name), Asset(GhUrl), Asset(GhUrl));

        var channels = UpdateDownload.BuildChannels(
            latest, Asset(GhUrl), [(FeedKind.GitHub, latest)], allowMirrors: false);

        Assert.Single(channels);
        Assert.Equal(GhUrl, channels[0].Url);
    }
}
