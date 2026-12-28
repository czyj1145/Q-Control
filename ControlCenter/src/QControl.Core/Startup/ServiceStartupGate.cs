namespace QControl.Core.Startup;

/// <summary>启动门结论：只有 <see cref="Owner"/> 允许创建 AppState 和碰硬件。</summary>
public enum ServiceStartupDecision
{
    /// <summary>拿到所有权且端口已绑定：可以继续初始化。</summary>
    Owner,

    /// <summary>已有实例在跑：本次只唤醒界面，不初始化。</summary>
    ExistingInstance,

    /// <summary>别的进程持有所有权但尚未开始应答（正在启动）：等待，不初始化。</summary>
    Starting,

    /// <summary>端口被别的程序占着：如实报错，不初始化。</summary>
    ForeignPort,

    /// <summary>提权接管失败（旧实例不退 / 不是我们）：不初始化。</summary>
    TakeoverFailed,
}

public sealed record ServiceStartupResult(ServiceStartupDecision Decision, IServiceOwner? Owner, string Detail);

/// <summary>
/// 可注入的启动门。把“抢所有权 → 绑端口 → 判断端口上是自己还是别人 → 唤醒 / 接管”
/// 这段顺序抽出来，是为了用假后端验证三种并发场景，而不必真起 AppState 或真碰 EC。
///
/// 顺序是硬要求：端口占用必须在 AppState 的写盘、崩溃恢复和硬件接管之前暴露。
/// </summary>
public sealed class ServiceStartupGate
{
    private readonly Func<int, IServiceOwner> _acquire;
    private readonly Func<int, bool> _isOurInstance;
    private readonly Func<int, bool> _instanceIsReadOnly;
    private readonly Func<int, (bool Ok, string Detail)> _handover;
    private readonly Action<int> _wake;
    private readonly Func<int, bool> _bind;
    private readonly Func<int, bool> _portListening;
    private readonly Func<int, int, bool> _waitOurInstance;
    private readonly Action<int>? _onBound;
    private readonly bool _elevated;
    private readonly bool _takeOverRequested;

    public ServiceStartupGate(Func<int, IServiceOwner> acquire,
                              Func<int, bool> isOurInstance,
                              Func<int, bool> instanceIsReadOnly,
                              Func<int, (bool Ok, string Detail)> handover,
                              Action<int> wake,
                              Func<int, bool> bind,
                              Func<int, bool> portListening,
                              Func<int, int, bool> waitOurInstance,
                              bool elevated,
                              bool takeOverRequested,
                              Action<int>? onBound = null)
    {
        _acquire = acquire;
        _isOurInstance = isOurInstance;
        _instanceIsReadOnly = instanceIsReadOnly;
        _handover = handover;
        _wake = wake;
        _bind = bind;
        _portListening = portListening;
        _waitOurInstance = waitOurInstance;
        _elevated = elevated;
        _takeOverRequested = takeOverRequested;
        _onBound = onBound;
    }

    public ServiceStartupResult Enter(int port)
    {
        // 显式 --takeover：先请旧实例退，等它让出端口与所有权，再抢锁。
        if (_takeOverRequested && _portListening(port))
        {
            if (!_isOurInstance(port))
                return new ServiceStartupResult(ServiceStartupDecision.ForeignPort, null,
                    "端口上的程序不是本程序，不能接管");
            var (ok, detail) = _handover(port);
            if (!ok)
                return new ServiceStartupResult(ServiceStartupDecision.TakeoverFailed, null, detail);
        }

        var owner = _acquire(port);
        // 显式接管：旧实例可能已经让出端口但还在释放所有权，等它完成再判定。
        if (!owner.IsOwner && _takeOverRequested)
            owner.WaitForRelease(5000);
        if (!owner.IsOwner)
        {
            // 第二实例：走已有的唤醒窗口。对方可能刚拿到所有权、还没开始应答，
            // 这时 portListening 为真而 IsOurInstance 为假 —— 等它就绪，而不是当外来占用。
            if (_waitOurInstance(port, 5000))
            {
                _wake(port);
                owner.Dispose();
                return new ServiceStartupResult(ServiceStartupDecision.ExistingInstance, null,
                    "已有实例在跑，已唤醒界面");
            }
            owner.Dispose();
            return new ServiceStartupResult(
                _portListening(port) ? ServiceStartupDecision.Starting : ServiceStartupDecision.ExistingInstance,
                null,
                _portListening(port) ? "另一个实例持有服务所有权但尚未就绪" : "另一个实例正在启动");
        }

        // 端口占用必须在任何 AppState 副作用之前处理。绑定本身抛异常也按占用处理，
        // 绝不能让异常穿过启动门、把所有权和半截资源留在原地。
        bool bound;
        try { bound = _bind(port); }
        catch { bound = false; }
        if (bound)
        {
            // 凭据文件这类写盘副作用只在绑定成功后发生；它失败同样不能把异常放过启动门，
            // 否则所有权与半截监听会留在原地，挡住下一次启动。
            return AfterBound(port, owner, "已取得所有权并绑定端口");
        }

        if (!_isOurInstance(port))
        {
            owner.Dispose();
            return new ServiceStartupResult(ServiceStartupDecision.ForeignPort, null,
                "端口被别的程序占用");
        }

        // 提权实例遇到只读实例：请它退，等它完成退出路径再重试绑定。
        if (_elevated && _instanceIsReadOnly(port))
        {
            var (ok, detail) = _handover(port);
            if (!ok)
            {
                owner.Dispose();
                return new ServiceStartupResult(ServiceStartupDecision.TakeoverFailed, null, detail);
            }
            bool rebound;
            try { rebound = _bind(port); }
            catch { rebound = false; }
            if (rebound)
                return AfterBound(port, owner, "接管后已绑定端口");
            owner.Dispose();
            return new ServiceStartupResult(ServiceStartupDecision.TakeoverFailed, null, "旧实例退出后仍无法绑定端口");
        }

        _wake(port);
        owner.Dispose();
        return new ServiceStartupResult(ServiceStartupDecision.ExistingInstance, null, "已有实例在跑，已唤醒界面");
    }

    private ServiceStartupResult AfterBound(int port, IServiceOwner owner, string detail)
    {
        try { _onBound?.Invoke(port); }
        catch (Exception ex)
        {
            owner.Dispose();
            return new ServiceStartupResult(ServiceStartupDecision.TakeoverFailed, null,
                "绑定端口后初始化失败：" + ex.Message);
        }
        return new ServiceStartupResult(ServiceStartupDecision.Owner, owner, detail);
    }
}
