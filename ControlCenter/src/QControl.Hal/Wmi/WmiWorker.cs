namespace QControl.Hal.Wmi;

/// <summary>
/// 单次只接受一个调用。调用方持有通道锁并负责超时，工作线程不占用线程池。
/// 挂起的 COM 调用不能中断，退役只通知线程在返回后退出，绝不等它或排队补发。
/// </summary>
internal sealed class WmiWorker<T> : IDisposable
{
    private readonly object _gate = new();
    private Func<T>? _operation;
    private TaskCompletionSource<T>? _completion;
    private bool _retired;

    public WmiWorker()
    {
        var thread = new Thread(Loop) { IsBackground = true, Name = "cc-wmi" };
        thread.UnsafeStart();
    }

    public Task<T> Start(Func<T> operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_retired, this);
            if (_completion is not null) throw new InvalidOperationException("WMI 往返尚未结束");
            _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _operation = operation;
            Monitor.Pulse(_gate);
            return _completion.Task;
        }
    }

    private void Loop()
    {
        while (true)
        {
            Func<T> operation;
            lock (_gate)
            {
                while (!_retired && _operation is null) Monitor.Wait(_gate);
                if (_retired) return;
                operation = _operation!;
                _operation = null;
            }

            // 不持锁进入 COM，以便看门狗在超时时仍能退役本线程。
            T result;
            try { result = operation(); }
            catch (Exception error) { Complete(default!, error); continue; }
            Complete(result, null);
        }
    }

    private void Complete(T result, Exception? error)
    {
        lock (_gate)
        {
            var completion = _completion!;
            _completion = null;
            if (error is null) completion.SetResult(result);
            else completion.SetException(error);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _retired = true;
            if (_operation is not null)
            {
                _operation = null;
                _completion!.TrySetCanceled();
                _completion = null;
            }
            Monitor.Pulse(_gate);
        }
    }
}
