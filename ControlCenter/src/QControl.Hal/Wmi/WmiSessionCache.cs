namespace QControl.Hal.Wmi;

/// <summary>
/// Keeps a healthy session between calls. Each operation exclusively owns its
/// session; reset/dispose never releases objects still used by an abandoned call.
/// </summary>
internal sealed class WmiSessionCache<T>(Func<T> create) : IDisposable where T : class, IDisposable
{
    private readonly object _sync = new();
    private T? _cached;
    private long _generation;
    private bool _disposed;

    public TResult Run<TResult>(Func<T, TResult> operation)
    {
        T? session;
        long generation;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            generation = _generation;
            session = _cached;
            _cached = null;
        }
        session ??= create();
        var success = false;
        try
        {
            var result = operation(session);
            success = true;
            return result;
        }
        finally
        {
            lock (_sync)
            {
                if (success && !_disposed && generation == _generation && _cached is null)
                {
                    _cached = session;
                    session = null;
                }
            }
            session?.Dispose();
        }
    }

    public void Reset() => Retire(dispose: false);
    public void Dispose() => Retire(dispose: true);

    private void Retire(bool dispose)
    {
        T? cached;
        lock (_sync)
        {
            _disposed |= dispose;
            _generation++;
            cached = _cached;
            _cached = null;
        }
        cached?.Dispose();
    }
}
