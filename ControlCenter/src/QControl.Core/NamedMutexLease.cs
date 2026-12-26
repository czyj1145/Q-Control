namespace QControl.Core;

/// <summary>命名互斥体必须由取得它的线程释放，因此由专用线程持有到 Dispose。</summary>
internal sealed class NamedMutexLease : IDisposable
{
    private readonly Mutex? _mux;
    private readonly string _threadName;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly ManualResetEventSlim _decided = new(false);
    private Thread? _thread;
    private volatile bool _owned;
    private bool _disposed;

    public string Name { get; }
    public bool IsOwner => _owned;
    public bool IsDisposed => _disposed;
    public bool Available => _mux is not null;

    public NamedMutexLease(string baseName, bool allowSessionFallback, string threadName, int waitMs)
    {
        (_mux, Name) = OpenMutex(baseName, allowSessionFallback);
        _threadName = threadName;
        Begin(waitMs);
    }

    // 生产环境只用 Global，避免不同会话分别取得同一资源。Local 回退仅供测试。
    private static (Mutex? Mux, string Name) OpenMutex(string baseName, bool allowSessionFallback)
    {
        var prefixes = allowSessionFallback
            ? new[] { @"Global\", @"Local\" }
            : new[] { @"Global\" };
        foreach (var prefix in prefixes)
        {
            var name = prefix + baseName;
            try { return (new Mutex(false, name), name); }
            catch (UnauthorizedAccessException)
            {
                try { return (Mutex.OpenExisting(name), name); }
                catch { /* 这个前缀不可用 */ }
            }
            catch { /* 名字非法 / 平台不支持 */ }
        }
        return (null, "");
    }

    public void Begin(int waitMs)
    {
        if (_mux is null || _disposed) return;
        _decided.Reset();
        _thread = new Thread(() =>
        {
            try
            {
                bool got;
                try { got = _mux.WaitOne(waitMs); }
                catch (AbandonedMutexException) { got = true; }   // 旧主人崩了，内核直接交给我们
                _owned = got;
            }
            catch { _owned = false; }
            finally { _decided.Set(); }

            if (!_owned) return;
            _stop.Wait();                       // 同一条线程上等、同一条线程上放
            try { _mux.ReleaseMutex(); } catch { }
            _owned = false;
        })
        {
            IsBackground = true,
            Name = _threadName,
        };
        _thread.Start();
        _decided.Wait(Math.Max(100, waitMs + 1000));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Set();

        // ⚠️ **只有确认持有线程已经退出，才销毁那两个事件**（2026-12-10 审查）。
        //    `Join(1000)` 超时（线程被长时间抢占、或正卡在 ReleaseMutex）时，worker 随后还要
        //    走 `finally { _decided.Set(); }`：对已 Dispose 的 ManualResetEventSlim 调 Set()
        //    抛 ObjectDisposedException，而这个异常出自 finally，**同级 catch 拦不到**，
        //    一路冒到线程根部 ⇒ 整个进程被未处理异常带走。
        //    这两个事件没有内核句柄（除非有人取过 WaitHandle），晚点交给终结器无害；
        //    相比之下"退出时把主进程炸掉"是不可接受的。
        bool finished;
        try { finished = _thread?.Join(1000) ?? true; } catch { finished = false; }
        if (!finished) return;

        _stop.Dispose();
        _decided.Dispose();
        try { _mux?.Dispose(); } catch { }
    }
}
