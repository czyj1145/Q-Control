namespace QControl.Core.Ec;

/// <summary>同步写批只属于发起线程和指定通道，读操作及其他线程不能占用批内间隔。</summary>
public sealed class EcWriteBurst : IDisposable
{
    [ThreadStatic] private static EcWriteBurst? _current;
    private readonly EcWriteBurst? _parent;
    private readonly object _channel;
    private readonly double _gap;
    private ushort? _sub;
    private volatile bool _closed;

    public EcWriteBurst(object channel, double gap)
    {
        _channel = channel;
        _gap = Math.Clamp(gap, 0.001, 5.0);
        _parent = Current();
        _current = this;
    }

    private static EcWriteBurst? Current()
    {
        while (_current is { _closed: true } old) _current = old._parent;
        return _current;
    }

    public static double? GapFor(object channel, ushort sub)
    {
        var batch = Current();
        if (batch is null || !ReferenceEquals(channel, batch._channel)) return null;
        return (batch._sub ??= sub) == sub ? batch._gap : null;
    }

    public void Dispose()
    {
        _closed = true;
        Current();
    }
}
