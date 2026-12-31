using QControl.App.Mem;

namespace QControl.Tests;

public sealed class HeapPolicyTests
{
    private const long MiB = 1024 * 1024;

    [Fact]
    public void BackgroundNeedsSlackGrowthAndCooldown()
    {
        Assert.False(HeapPolicy.CompactBackground(119_999, 8 * MiB, 5 * MiB, 3 * MiB));
        Assert.False(HeapPolicy.CompactBackground(120_000, 8 * MiB, 5 * MiB, 3 * MiB - 1));
        Assert.False(HeapPolicy.CompactBackground(120_000, 8 * MiB, 6 * MiB, 3 * MiB));
        Assert.False(HeapPolicy.CompactBackground(120_000, 5 * MiB, 0, 4 * MiB));
        Assert.True(HeapPolicy.CompactBackground(120_000, 8 * MiB, 5 * MiB, 3 * MiB));
    }

    [Fact]
    public void IdleWindowRequiresGrowthAboveLiveHeapAndCooldown()
    {
        Assert.False(HeapPolicy.CompactIdleWindow(59_999, 12 * MiB, 5 * MiB));
        Assert.False(HeapPolicy.CompactIdleWindow(60_000, 8 * MiB - 1, 4 * MiB));
        Assert.True(HeapPolicy.CompactIdleWindow(60_000, 8 * MiB, 5 * MiB));
        Assert.False(HeapPolicy.CompactIdleWindow(90_000, 12 * MiB, 10 * MiB));
        Assert.True(HeapPolicy.CompactIdleWindow(90_000, 13 * MiB, 10 * MiB));
    }

    [Fact]
    public void YoungCollectionRequiresBackgroundGrowthAndCooldown()
    {
        Assert.False(HeapPolicy.CollectYoung(true, 10 * MiB, 60_000));
        Assert.False(HeapPolicy.CollectYoung(false, 2 * MiB - 1, 60_000));
        Assert.False(HeapPolicy.CollectYoung(false, 3 * MiB, 19_999));
        Assert.True(HeapPolicy.CollectYoung(false, 2 * MiB, 20_000));
    }

    [Fact]
    public void HeapGrowthRespectsLiveSetAndCooldown()
    {
        Assert.False(HeapPolicy.Compact(true, 0, 119_999, 16 * MiB, 8 * MiB));
        Assert.False(HeapPolicy.Compact(true, 0, 120_000, 16 * MiB, 13 * MiB));
        Assert.True(HeapPolicy.Compact(true, 0, 120_000, 16 * MiB, 10 * MiB));
        Assert.False(HeapPolicy.Compact(false, 0, 120_000, 11 * MiB, 0));
    }

    [Theory]
    [InlineData(false, 6, 60_000, false)]
    [InlineData(false, 8, 29_999, false)]
    [InlineData(false, 8, 30_000, true)]
    [InlineData(true, 6, 120_000, false)]
    [InlineData(true, 7, 120_000, true)]
    [InlineData(true, 24, 119_999, false)]
    [InlineData(true, 24, 120_000, true)]
    public void CompactOnlyWithEnoughSlack(bool open, int free, int ms, bool expected)
        => Assert.Equal(expected, HeapPolicy.Compact(open, free * MiB, ms));
}
