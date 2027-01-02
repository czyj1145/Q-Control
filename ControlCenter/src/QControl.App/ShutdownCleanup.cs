namespace QControl.App;

/// <summary>
/// 只让一次清理真正执行：正常退出路径与 <see cref="AppDomain.ProcessExit"/> 都会走到
/// 同一份收尾，若不做门禁，风扇交回 / 托盘摘除 / 服务所有权释放会被并发或重入调用两次。
///
/// 退出途中任何一步抛异常都不能挡住后面的清理，也不能让异常漏出线程把进程带崩。
/// </summary>
internal sealed class ShutdownOnce
{
    private int _done;

    public bool Done => Volatile.Read(ref _done) != 0;

    public bool Run(Action action)
    {
        if (Interlocked.Exchange(ref _done, 1) != 0) return false;
        action();
        return true;
    }
}

/// <summary>
/// 退出收尾的限时隔离：WMI / EC / 原生驱动（含第三方注入 DLL）在进程收尾时可能长时间不返回，
/// 若正卡在原生调用里让 CLR 开始卸载，常见结局就是快速异常终止（Fail Fast）。
/// 把资源释放放到独立线程并设上限：风扇已在此之前交回固件，到点就如实记一行、让进程正常落地。
/// </summary>
internal static class ShutdownCleanup
{
    public static bool RunBounded(Action action, int timeoutMs, Action<string>? onError, Action? onTimeout)
    {
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { error = e; }
        })
        {
            IsBackground = true,
            Name = "cc-shutdown",
        };
        thread.Start();
        if (thread.Join(timeoutMs))
        {
            if (error is not null) onError?.Invoke(error.Message);
            return true;
        }
        onTimeout?.Invoke();
        return false;
    }
}
