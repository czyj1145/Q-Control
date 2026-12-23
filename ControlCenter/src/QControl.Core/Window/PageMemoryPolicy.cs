namespace QControl.Core.Window;

/// <summary>合并连续建页。只有新建页面才会启动一轮检查，常规刷新不会反复触发。</summary>
public sealed class PageMemoryPolicy
{
    private long _due;
    private long _nextAllowed;
    private long _baseline;
    private bool _pending;

    public void Building(long now, long allocated)
    {
        if (!_pending) _baseline = allocated;
        _pending = true;
        _due = Math.Max(now + 2000, _nextAllowed);
    }

    public bool Take(long now, long allocated)
    {
        if (!_pending || now < _due) return false;
        _pending = false;
        if (allocated - _baseline < 8L * 1024 * 1024) return false;
        _nextAllowed = now + 30_000;
        return true;
    }
}
