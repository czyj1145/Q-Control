namespace QControl.Hal.Pdh;

/// <summary>单计数器查询。调用方持锁完成采样和取值，路径仅在打开查询时解析。</summary>
internal sealed class PdhCounter(Func<(string? Path, string? Error)> resolvePath, int minCollects)
{
    private IntPtr _query;
    private int _collects;
    private double _retryAt;

    public IntPtr Handle { get; private set; }
    public string? Path { get; private set; }
    public string? Why { get; set; }

    public bool Collect()
    {
        var now = Now();
        if (_query == IntPtr.Zero)
        {
            if (now < _retryAt) return false;
            if (!Open())
            {
                _retryAt = now + PdhNative.RetrySeconds;
                return false;
            }
        }

        if (PdhNative.PdhCollectQueryData(_query) != PdhNative.ErrorSuccess)
        {
            Reset("PdhCollectQueryData 失败");
            return false;
        }

        return ++_collects >= minCollects;
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private bool Open()
    {
        var (path, error) = resolvePath();
        if (path is null)
        {
            Why = error;
            return false;
        }

        var st = PdhNative.PdhOpenQueryW(null, 0, out var hq);
        if (st != PdhNative.ErrorSuccess)
        {
            Why = $"PdhOpenQuery 失败 0x{st:X}";
            return false;
        }

        // 通配符路径直接加：PDH 允许，取值时用 PdhGetFormattedCounterArrayW 拿全组
        st = PdhNative.PdhAddEnglishCounterW(hq, path, 0, out var hc);
        if (st != PdhNative.ErrorSuccess)
        {
            Why = $"PdhAddEnglishCounter 失败 0x{st:X}";
            PdhNative.PdhCloseQuery(hq);
            return false;
        }

        _query = hq;
        Handle = hc;
        Path = path;
        _collects = 0;
        Why = null;
        return true;
    }

    public void Reset(string why)
    {
        if (_query != IntPtr.Zero)
        {
            try { PdhNative.PdhCloseQuery(_query); } catch { }
        }
        _query = IntPtr.Zero;
        Handle = IntPtr.Zero;
        Path = null;
        _collects = 0;
        Why = why;
        _retryAt = Now() + PdhNative.RetrySeconds;
    }
}
