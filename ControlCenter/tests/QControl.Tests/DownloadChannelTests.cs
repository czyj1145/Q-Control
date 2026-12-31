using QControl.Core.Updates;

namespace QControl.Tests;

/// <summary>
/// 下载通道的排序规则。用户看到的是"自动选最快"，背后是这一段判定 ——
/// 它错了就是"明明 Gitee 快 10 倍还给个 GitHub"，界面上看不出是代码错。
/// </summary>
public class DownloadChannelTests
{
    private static DownloadChannel Channel(string name, int priority = 0)
        => new(name, "https://example.com/" + name + ".exe", priority);

    private static ChannelProbe Probe(string name, long bytes, double secs, int priority = 0)
        => new(Channel(name, priority), bytes, secs);

    [Fact]
    public void 按实测速度降序_快的排第一()
    {
        var ranked = DownloadChannelPicker.Rank([
            Probe("github", 262144, 8),     // 32 KB/s
            Probe("gitee", 262144, 0.5),    // 512 KB/s
        ]);

        Assert.Equal("gitee", ranked[0].Name);
        Assert.Equal("github", ranked[1].Name);
    }

    [Fact]
    public void 速度接近时按发布源优先级()
    {
        var ranked = DownloadChannelPicker.Rank([
            Probe("gitee", 262144, 1.02, priority: 1),
            Probe("github", 262144, 1.00, priority: 0),
        ]);

        Assert.Equal("github", ranked[0].Name);
    }

    [Fact]
    public void GitHub略慢于Gitee仍优先_明显慢才换通道()
    {
        // 慢 15% 算"访问还行"：仍走 GitHub
        var slight = DownloadChannelPicker.Rank([
            Probe("gitee", 262144, 1.00, priority: 1),
            Probe("github", 262144, 1.15, priority: 0),
        ]);
        Assert.Equal("github", slight[0].Name);

        // 慢一半才算"访问困难"：换 Gitee
        var slow = DownloadChannelPicker.Rank([
            Probe("gitee", 262144, 1.00, priority: 1),
            Probe("github", 262144, 2.00, priority: 0),
        ]);
        Assert.Equal("gitee", slow[0].Name);
    }

    [Fact]
    public void 慢的通道仍留在回退列表里()
    {
        var ranked = DownloadChannelPicker.Rank([
            Probe("gitee", 262144, 0.5),
            Probe("github", 262144, 8),
        ]);

        Assert.Equal(2, ranked.Count);
        Assert.Equal("github", ranked[1].Name);
    }

    [Fact]
    public void 样本太小或耗时为零都不参与排名()
    {
        var ranked = DownloadChannelPicker.Rank([
            Probe("tiny", 1024, 0.001),
            Probe("zero", 262144, 0),
            Probe("good", 262144, 1),
        ]);

        Assert.Single(ranked);
        Assert.Equal("good", ranked[0].Name);
    }

    [Fact]
    public void 全部测速失败返回空_由调用方按原顺序回退()
        => Assert.Empty(DownloadChannelPicker.Rank([Probe("a", 0, 1), Probe("b", 1024, 2)]));
}
