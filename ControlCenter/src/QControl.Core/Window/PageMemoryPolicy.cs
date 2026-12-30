namespace QControl.Core.Window;

/// <summary>合并连续建页，分开安排启动后的单次检查和长会话的堆检查。</summary>
public sealed class PageMemoryPolicy
{
    private long _due;
    private long _nextAllowed;
    private long _baseline;
    private int _builds;
    private long _nextReview = 45_000;
    private bool _startupReviewed;

    // 启动热身结束后只检查一次。用户一直在操作时让本次机会过期。
    public bool TakeStartupReview(long elapsedMs, bool busy)
    {
        if (_startupReviewed || elapsedMs < 15_000 || busy || _builds != 0) return false;
        _startupReviewed = true;
        return elapsedMs <= 60_000;
    }

    // 由前台窗口的启动秒表计时。只安排检查，是否压缩仍由堆增长量和冷却时间决定。
    public bool ReviewDue(long elapsedMs, bool busy)
    {
        if (busy || _builds != 0 || elapsedMs < _nextReview) return false;
        _nextReview = elapsedMs + 15_000;
        return true;
    }

    public void Building(long now, long allocated)
    {
        if (_builds++ == 0) _baseline = allocated;
        // 连续首次打开多个页面会集中创建模板，最后一次建页后统一检查。
        _due = _builds >= 4 ? now + 2000 : Math.Max(now + 2000, _nextAllowed);
    }

    public bool Take(long now, long allocated, bool resizing = false)
    {
        if (_builds == 0) return false;
        if (resizing) _due = Math.Max(_due, now + 2000);
        if (now < _due) return false;
        _builds = 0;
        if (allocated - _baseline < 8L * 1024 * 1024) return false;
        _nextAllowed = now + 30_000;
        return true;
    }
}
