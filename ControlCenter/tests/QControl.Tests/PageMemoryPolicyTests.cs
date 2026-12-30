using QControl.Core.Window;

namespace QControl.Tests;

public class PageMemoryPolicyTests
{
    [Fact]
    public void StartupReviewWaitsForIdleAndDoesNotRepeat()
    {
        var policy = new PageMemoryPolicy();
        Assert.False(policy.TakeStartupReview(14_999, false));
        Assert.False(policy.TakeStartupReview(15_000, true));
        policy.Building(16_000, 0);
        Assert.False(policy.TakeStartupReview(17_000, false));
        policy.Take(18_000, 0);
        Assert.True(policy.TakeStartupReview(20_000, false));
        Assert.False(policy.TakeStartupReview(25_000, false));
        Assert.True(policy.ReviewDue(45_000, false));
        Assert.False(policy.TakeStartupReview(60_000, false));
    }

    [Fact]
    public void StartupReviewExpiresDuringSustainedInteraction()
    {
        var policy = new PageMemoryPolicy();
        Assert.False(policy.TakeStartupReview(60_000, true));
        Assert.False(policy.TakeStartupReview(60_001, false));
        Assert.True(policy.ReviewDue(60_001, false));
    }

    [Fact]
    public void LongSessionChecksWaitForIdleAndPageBuild()
    {
        var policy = new PageMemoryPolicy();
        Assert.False(policy.ReviewDue(44999, false));
        Assert.False(policy.ReviewDue(45000, true));
        policy.Building(46000, 0);
        Assert.False(policy.ReviewDue(46500, false));
        policy.Take(48000, 0);
        Assert.True(policy.ReviewDue(48000, false));
        Assert.False(policy.ReviewDue(62999, false));
        Assert.True(policy.ReviewDue(63000, false));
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
