using System.IO;
using System.Net;
using QControl.App.Updates;
using QControl.Core.Updates;

namespace QControl.App.Tests;

/// <summary>
/// 更新下载通道的拼装与优先级：默认 GitHub 优先、Gitee 作回退，
/// 并在某一家 API 没给地址时用镜像模板补齐。
/// </summary>
public sealed class UpdateDownloadChannelTests
{
    [Theory]
    [InlineData(42L, 42L, 42L)]
    [InlineData(42L, null, 42L)]
    [InlineData(0L, 42L, 42L)]
    [InlineData(0L, null, 0L)]
    [InlineData(524288000L, null, 524288000L)]
    public void 下载长度兼容分块传输和未知发布大小(long published, long? header, long expected)
        => Assert.Equal(expected, UpdateDownload.DownloadSize(published, header));

    [Theory]
    [InlineData(42L, 41L)]
    [InlineData(42L, 43L)]
    [InlineData(0L, 0L)]
    [InlineData(524288001L, null)]
    [InlineData(0L, 524288001L)]
    public void 写入前拒绝不一致或超限的安装包(long published, long? header)
        => Assert.Throws<System.IO.InvalidDataException>(() => UpdateDownload.DownloadSize(published, header));

    private const string Name = "QControl-0.5.1-setup-win-x64.exe";
    private const string GhUrl = "https://github.com/czyj1145/Q-Control/releases/download/v0.5.1/" + Name;
    private const string GiteeUrl = "https://gitee.com/czyj1145/Q-Control/releases/download/v0.5.1/" + Name;

    private static ReleaseAsset Asset(string url) => new(Name, 3_600_000, url);

    private static ReleaseAsset HashAsset(string url) => new("SHA256.txt", 200, url);

    private static ReleaseInfo Info(params ReleaseAsset[] assets) =>
        new("v0.5.1", "Q-Control 0.5.1", "notes", "https://example.com/release", "2026-12-31", false, assets);

    private const string GhHashUrl = "https://github.com/czyj1145/Q-Control/releases/download/v0.5.1/SHA256.txt";
    private const string GiteeHashUrl = "https://gitee.com/czyj1145/Q-Control/releases/download/v0.5.1/SHA256.txt";

    private static (FeedKind, ReleaseInfo)[] BothSources(ReleaseInfo gh, ReleaseInfo gitee) =>
        [(FeedKind.GitHub, gh), (FeedKind.Gitee, gitee)];

    [Fact]
    public void 两家都给地址时GitHub优先_Gitee作回退()
    {
        var latest = Info(Asset(GhUrl));
        var found = new (FeedKind, ReleaseInfo)[]
        {
            (FeedKind.GitHub, latest),
            (FeedKind.Gitee, Info(Asset(GiteeUrl))),
        };

        var channels = UpdateDownload.BuildChannels(latest, Asset(GhUrl), found, allowMirrors: true);

        Assert.Equal(["GitHub", "Gitee"], channels.Select(c => c.Name));
        Assert.Equal(GhUrl, channels[0].Url);
        Assert.Equal(GiteeUrl, channels[1].Url);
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

    [Fact]
    public void 校验和来源与下载通道同源优先()
    {
        var gh = Info(Asset(GhUrl), HashAsset(GhHashUrl));
        var gitee = Info(Asset(GiteeUrl), HashAsset(GiteeHashUrl));
        var candidates = BothSources(gh, gitee);
        var ghChannel = new DownloadChannel("GitHub", GhUrl, 0);
        var giteeChannel = new DownloadChannel("Gitee", GiteeUrl, 1);

        Assert.Equal([GiteeHashUrl, GhHashUrl],
                     UpdateDownload.BuildHashUrls(gh, giteeChannel, candidates));
        Assert.Equal([GhHashUrl, GiteeHashUrl],
                     UpdateDownload.BuildHashUrls(gh, ghChannel, candidates));
    }

    [Fact]
    public void 通道元数据与校验和都归属同一发布源()
    {
        var gh = Info(Asset(GhUrl), HashAsset(GhHashUrl));
        var gitee = Info(Asset(GiteeUrl), HashAsset(GiteeHashUrl));
        var candidates = BothSources(gh, gitee);
        var giteeChannel = new DownloadChannel("Gitee", GiteeUrl, 1);
        var ghChannel = new DownloadChannel("GitHub", GhUrl, 0);
        var fallback = Asset(GhUrl);

        Assert.Equal(GiteeUrl, UpdateDownload.AssetForChannel(fallback, giteeChannel, candidates).Url);
        Assert.Equal(GhUrl, UpdateDownload.AssetForChannel(fallback, ghChannel, candidates).Url);
        Assert.Equal(FeedKind.Gitee, UpdateDownload.SourceOf(giteeChannel));
        Assert.Equal(FeedKind.GitHub, UpdateDownload.SourceOf(ghChannel));
        Assert.Null(UpdateDownload.SourceOf(new DownloadChannel("本地测试源", "https://127.0.0.1/x.exe", 9)));
    }

    [Fact]
    public void 换发布源就放弃断点_同源或未知来源不放弃()
    {
        Assert.True(UpdateDownload.ShouldDropResumeOnSourceSwitch(
            FeedKind.GitHub, FeedKind.Gitee));
        Assert.True(UpdateDownload.ShouldDropResumeOnSourceSwitch(
            FeedKind.Gitee, FeedKind.GitHub));
        Assert.False(UpdateDownload.ShouldDropResumeOnSourceSwitch(
            FeedKind.GitHub, FeedKind.GitHub));
        Assert.False(UpdateDownload.ShouldDropResumeOnSourceSwitch(null, FeedKind.Gitee));
        Assert.False(UpdateDownload.ShouldDropResumeOnSourceSwitch(FeedKind.GitHub, null));
    }
}

/// <summary>断点续传的准入判定和体积校验，决定慢网中途断流后能否接着下而不重头再来。</summary>
public sealed class UpdateDownloadResumeTests
{
    private const long Size = 3_600_000;

    [Fact]
    public void Http206且起点和整包体积一致才续传()
    {
        Assert.True(UpdateDownload.CanResume(HttpStatusCode.PartialContent, 1000, Size, 1000, Size));
        Assert.True(UpdateDownload.CanResume(HttpStatusCode.PartialContent, 1000, null, 1000, Size));

        Assert.False(UpdateDownload.CanResume(HttpStatusCode.OK, null, null, 1000, Size));
        Assert.False(UpdateDownload.CanResume(HttpStatusCode.PartialContent, 500, Size, 1000, Size));
        Assert.False(UpdateDownload.CanResume(HttpStatusCode.PartialContent, 1000, Size + 1, 1000, Size));
        Assert.False(UpdateDownload.CanResume(HttpStatusCode.PartialContent, 1000, Size, 0, Size));
    }

    [Fact]
    public void 体积与发布不符或超限直接拒绝()
    {
        Assert.Equal(Size, UpdateDownload.DownloadSize(Size, Size));
        Assert.Equal(Size, UpdateDownload.DownloadSize(0, Size));
        Assert.Throws<InvalidDataException>(() => UpdateDownload.DownloadSize(Size, Size - 1));
        Assert.Throws<InvalidDataException>(() => UpdateDownload.DownloadSize(0, 0));
    }
}
