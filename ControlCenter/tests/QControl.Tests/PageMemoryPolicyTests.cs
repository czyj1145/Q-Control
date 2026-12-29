using QControl.Core.Window;

namespace QControl.Tests;

public class PageMemoryPolicyTests
{
    [Fact]
    public void LongSessionChecksWaitForIdleAndPageBuild()
    {
        var policy = new PageMemoryPolicy();
        Assert.False(policy.ReviewDue(119999, false));
        Assert.False(policy.ReviewDue(120000, true));
        policy.Building(121000, 0);
        Assert.False(policy.ReviewDue(121500, false));
        policy.Take(123000, 0);
        Assert.True(policy.ReviewDue(123000, false));
        Assert.False(policy.ReviewDue(137999, false));
        Assert.True(policy.ReviewDue(138000, false));
    }

    private const long MiB = 1024 * 1024;

    [Fact]
    public void ManyNewPagesCanReleaseEarlyButWaitForResize()
    {
        var policy = new PageMemoryPolicy();
        policy.Building(0, 0);
        Assert.True(policy.Take(2000, 9 * MiB));
        for (int i = 0; i < 4; i++) policy.Building(3000 + i * 100, 10 * MiB);
        Assert.False(policy.Take(5299, 32 * MiB));
        Assert.False(policy.Take(5300, 32 * MiB, resizing: true));
        Assert.False(policy.Take(7299, 32 * MiB));
        Assert.True(policy.Take(7300, 32 * MiB));
        Assert.False(policy.Take(40000, 64 * MiB));
    }

    [Fact]
    public void BurstIsMeasuredFromFirstBuildAndWaitsForLastPage()
    {
        var policy = new PageMemoryPolicy();
        policy.Building(100, 10 * MiB);
        policy.Building(1600, 15 * MiB);
        Assert.False(policy.Take(3500, 20 * MiB));
        Assert.True(policy.Take(3600, 20 * MiB));
        Assert.False(policy.Take(60000, 100 * MiB));
    }

    [Fact]
    public void SmallBuildExpiresAndHeavyBuildsRespectCooldown()
    {
        var policy = new PageMemoryPolicy();
        policy.Building(0, 0);
        Assert.False(policy.Take(2000, MiB));
        Assert.False(policy.Take(3000, 20 * MiB));
        policy.Building(4000, 20 * MiB);
        Assert.True(policy.Take(6000, 28 * MiB));
        policy.Building(7000, 28 * MiB);
        Assert.False(policy.Take(9000, 40 * MiB));
        Assert.True(policy.Take(36000, 40 * MiB));
    }
}
