using QControl.App.Mem;

namespace QControl.App.Tests;

public class HeapPolicyTests
{
    private const long MiB = 1024 * 1024;

    // ================================================================ CompactIdleWindow

    [Theory]
    [InlineData(59_999L, 100L, 0L, false)]    // 时间不到 60 秒
    [InlineData(60_000L, 100L, 0L, true)]     // 刚好 60 秒且堆够高
    [InlineData(60_000L, 8L, 0L, true)]       // committed 刚好 8 MiB 下限
    [InlineData(60_000L, 7L, 0L, false)]      // 低于 8 MiB 下限（即使高于 baseline + 3 MiB）
    [InlineData(60_000L, 12L, 10L, false)]    // baseline + 3 MiB = 13 MiB，差 1 MiB
    [InlineData(60_000L, 13L, 10L, true)]     // 刚好到 baseline + 3 MiB
    [InlineData(60_000L, 8L, 6L, false)]      // baseline + 3 MiB = 9 MiB 压过 8 MiB 下限
    [InlineData(60_000L, 9L, 6L, true)]
    [InlineData(60_000L, 6L, 0L, false)]      // baseline 0 时也要过 8 MiB
    public void 空闲窗口压缩_时间与堆高两条边界(long elapsedMs, long committedMiB, long baselineMiB, bool expected)
        => Assert.Equal(expected, HeapPolicy.CompactIdleWindow(elapsedMs, committedMiB * MiB, baselineMiB * MiB));

    [Fact]
    public void 空闲窗口压缩_committed差一字节也不行()
    {
        Assert.False(HeapPolicy.CompactIdleWindow(60_000, 8 * MiB - 1, 0));
        Assert.True(HeapPolicy.CompactIdleWindow(60_000, 8 * MiB, 0));
        Assert.False(HeapPolicy.CompactIdleWindow(59_999, long.MaxValue, 0));
    }

    // ================================================================ CompactBackground

    [Theory]
    [InlineData(119_999L, 100L, 0L, 100L, false)]  // 时间不到 120 秒
    [InlineData(120_000L, 6L, 0L, 3L, true)]       // 三条下限刚好都踩线
    [InlineData(120_000L, 5L, 0L, 3L, false)]      // 低于 6 MiB 下限
    [InlineData(120_000L, 100L, 0L, 2L, false)]    // slack 差 1 MiB
    [InlineData(120_000L, 12L, 10L, 3L, false)]    // baseline + 3 MiB = 13 MiB
    [InlineData(120_000L, 13L, 10L, 3L, true)]
    [InlineData(120_000L, 6L, 6L, 3L, false)]      // baseline + 3 MiB = 9 MiB 压过 6 MiB 下限
    [InlineData(120_000L, 9L, 6L, 3L, true)]
    public void 后台压缩_时间堆高与slack三条边界(long elapsedMs, long committedMiB, long baselineMiB,
                                                    long slackMiB, bool expected)
        => Assert.Equal(expected, HeapPolicy.CompactBackground(
            elapsedMs, committedMiB * MiB, baselineMiB * MiB, slackMiB * MiB));

    [Fact]
    public void 后台压缩_slack差一字节也不行()
    {
        Assert.False(HeapPolicy.CompactBackground(120_000, 6 * MiB, 0, 3 * MiB - 1));
        Assert.True(HeapPolicy.CompactBackground(120_000, 6 * MiB, 0, 3 * MiB));
        Assert.False(HeapPolicy.CompactBackground(119_999, long.MaxValue, 0, long.MaxValue));
    }

    // ================================================================ Compact

    [Theory]
    // 第一支：slack > 6 MiB，按 open 取 120s / 30s 门槛
    [InlineData(false, 6L, 30_000L, 0L, 0L, false)]      // slack 刚好 6 MiB 不算“大于”
    [InlineData(false, 7L, 29_999L, 0L, 0L, false)]
    [InlineData(false, 7L, 30_000L, 0L, 0L, true)]       // 关窗 30 秒即触发
    [InlineData(true, 7L, 119_999L, 0L, 0L, false)]      // 开窗要等 120 秒
    [InlineData(true, 7L, 120_000L, 0L, 0L, true)]
    // 第二支：回收后实际提交量够高，不看 slack
    [InlineData(false, 0L, 119_999L, 12L, 0L, false)]
    [InlineData(false, 0L, 120_000L, 12L, 0L, true)]
    [InlineData(true, 0L, 120_000L, 12L, 0L, true)]      // 与 open 无关
    [InlineData(false, 0L, 120_000L, 11L, 0L, false)]    // 低于 12 MiB 下限
    [InlineData(false, 0L, 120_000L, 15L, 10L, false)]   // baseline + 6 MiB = 16 MiB
    [InlineData(false, 0L, 120_000L, 16L, 10L, true)]
    [InlineData(false, 6L, 30_000L, 12L, 0L, false)]     // slack 不满足时第二支要求 120 秒
    [InlineData(false, 0L, 30_000L, 12L, 0L, false)]     // 时间不够两支都不走
    public void 紧凑压缩_两支路径与边界(bool open, long slackMiB, long elapsedMs,
                                        long committedMiB, long baselineMiB, bool expected)
        => Assert.Equal(expected, HeapPolicy.Compact(
            open, slackMiB * MiB, elapsedMs, committedMiB * MiB, baselineMiB * MiB));

    [Fact]
    public void 紧凑压缩_slack与committed差一字节都不行()
    {
        Assert.False(HeapPolicy.Compact(false, 6 * MiB, 30_000));
        Assert.True(HeapPolicy.Compact(false, 6 * MiB + 1, 30_000));
        Assert.False(HeapPolicy.Compact(true, 0, 120_000, 12 * MiB - 1, 0));
        Assert.True(HeapPolicy.Compact(true, 0, 120_000, 12 * MiB, 0));
        Assert.False(HeapPolicy.Compact(false, 0, 120_000, 16 * MiB - 1, 10 * MiB));
        Assert.True(HeapPolicy.Compact(false, 0, 120_000, 16 * MiB, 10 * MiB));
    }

    // ================================================================ CollectYoung

    [Theory]
    [InlineData(false, 2L, 20_000L, true)]    // 三条正好踩线
    [InlineData(false, 1L, 20_000L, false)]   // growth 不够
    [InlineData(false, 2L, 19_999L, false)]   // 时间不够
    [InlineData(true, 100L, 100_000L, false)] // 窗口打开时不收年轻代
    [InlineData(true, 2L, 20_000L, false)]
    public void 年轻代回收_关窗与增长和时间门槛(bool open, long growthMiB, long elapsedMs, bool expected)
        => Assert.Equal(expected, HeapPolicy.CollectYoung(open, growthMiB * MiB, elapsedMs));

    [Fact]
    public void 年轻代回收_growth差一字节也不行()
    {
        Assert.False(HeapPolicy.CollectYoung(false, 2 * MiB - 1, 20_000));
        Assert.True(HeapPolicy.CollectYoung(false, 2 * MiB, 20_000));
        Assert.False(HeapPolicy.CollectYoung(false, 2 * MiB, 19_999));
    }
}
