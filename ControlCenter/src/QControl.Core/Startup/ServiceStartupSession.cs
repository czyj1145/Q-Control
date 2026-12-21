namespace QControl.Core.Startup;

/// <summary>
/// 拿到服务所有权之后的那段初始化会话。
///
/// 为什么单独包一层：绑定端口之后、进入主循环之前抛异常，最容易留下"端口开着、
/// 所有权攥着、硬件线程还在跑"的半截实例。把清理动作绑在会话上，失败路径只调用
/// 一个 Dispose 就够了，也不会漏掉某个 return。
/// </summary>
public sealed class ServiceStartupSession : IDisposable
{
    private readonly Action? _stopServer;
    private bool _disposed;

    public ServiceStartupSession(ServiceStartupResult result, Action? stopServer = null)
    {
        Owner = result.Owner ?? throw new InvalidOperationException("没有所有权，不能建立初始化会话");
        _stopServer = stopServer;
    }

    public IServiceOwner Owner { get; }

    /// <summary>执行初始化；任何异常都先收掉已启动资源，再原样抛出。</summary>
    public void Run(Action initialize)
    {
        try { initialize(); }
        catch { Dispose(); throw; }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _stopServer?.Invoke(); } catch { /* 清理路径不抛 */ }
        Owner.Dispose();
    }
}
