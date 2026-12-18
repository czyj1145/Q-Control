using QControl.Core.Logs;

namespace QControl.Tests;

/// <summary>
/// 自动记录的温度触发防抖。
///
/// 现场（2026-12-18）：0.3.1 / 0.3.2 的自动记录段头写「CPU 91°C ≥ 90°C」，
/// 可导出的 20 秒里 CPU 只有 58~68 ℃ —— DTS 偶发单拍毛刺直接触发开录，
/// 一天刷出大量假 capture。温度要连续 ≥ 阈值满 HoldMs 才放行。
/// </summary>
public sealed class AutoCaptureGateTests
{
    [Fact]
    public void 单拍毛刺不触发()
    {
        // 上一拍 65℃（不热），这一拍闪到 91℃：只记起点，不放行。
        Assert.False(AutoCaptureGate.Feed(null, hot: true, nowMs: 1000, out var since));
        Assert.Equal(1000, since);

        // 下一秒回到 64℃：计时清零。
        Assert.False(AutoCaptureGate.Feed(since, hot: false, nowMs: 2000, out since));
        Assert.Null(since);
    }

    [Fact]
    public void 连续满两秒才触发()
    {
        Assert.False(AutoCaptureGate.Feed(null, true, 0, out var since));
        Assert.False(AutoCaptureGate.Feed(since, true, 1000, out since));
        Assert.False(AutoCaptureGate.Feed(since, true, 1999, out since));
        Assert.True(AutoCaptureGate.Feed(since, true, 2000, out _));
    }

    [Fact]
    public void 中途掉下阈值要重新计时()
    {
        Assert.False(AutoCaptureGate.Feed(null, true, 0, out var since));
        Assert.True(AutoCaptureGate.Feed(since, true, 2000, out _));

        // 触发前掉一拍：重新从 3000 算起，不能拿旧的起点立刻放行。
        Assert.False(AutoCaptureGate.Feed(since, false, 2500, out since));
        Assert.Null(since);
        Assert.False(AutoCaptureGate.Feed(since, true, 3000, out since));
        Assert.False(AutoCaptureGate.Feed(since, true, 4500, out since));
        Assert.True(AutoCaptureGate.Feed(since, true, 5000, out _));
    }

    [Fact]
    public void 时钟倒退按重新起算_不误触()
    {
        Assert.False(AutoCaptureGate.Feed(null, true, 10_000, out var since));
        Assert.Equal(10_000, since);
        // 现在时刻比起点还小：不能算成"已经持续很久"。
        Assert.False(AutoCaptureGate.Feed(since, true, 5_000, out since));
        Assert.Equal(5_000, since);
    }

    [Fact]
    public void 阈值只要求持续_不要求更高温度()
    {
        // 刚好等于阈值也算热（与旧逻辑一致），但同样要连续满两秒。
        Assert.False(AutoCaptureGate.Feed(null, true, 0, out var since));
        Assert.False(AutoCaptureGate.Feed(since, true, 1000, out since));
        Assert.True(AutoCaptureGate.Feed(since, true, 2000, out _));
    }
}
