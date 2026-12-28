using QControl.Core.Startup;

namespace QControl.Tests;

/// <summary>
/// 启动顺序的假后端验证：抢所有权 → 绑端口 → 才允许副作用。
/// 这里不碰 AppState / EC / 真端口，全部用委托替身。
/// </summary>
public class ServiceStartupGateTests
{
    private sealed class FakeOwner(bool owner, bool releaseOnWait = false) : IServiceOwner
    {
        public bool IsOwner { get; private set; } = owner;
        public bool WaitReleaseCalled { get; private set; }
        public bool TryAcquire(int waitMs = 0) => IsOwner;
        public bool WaitForRelease(int timeoutMs)
        {
            WaitReleaseCalled = true;
            if (releaseOnWait) IsOwner = true;
            return IsOwner;
        }
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;
    }

    private sealed class Backend
    {
        public Queue<IServiceOwner> Owners { get; } = new();
        public Func<int, bool>? IsOurInstance { get; set; }
        public Func<int, bool>? InstanceIsReadOnly { get; set; }
        public Func<int, (bool, string)>? Handover { get; set; }
        public Func<int, bool>? Bind { get; set; }
        public Action<int>? OnBound { get; set; }
        public List<string> Steps { get; } = [];
        public bool PortListening { get; set; } = true;
        public int WakeCount { get; private set; }
        public int SideEffects { get; private set; }
        public int StopCount { get; private set; }
        public void Stop() => StopCount++;

        public ServiceStartupGate Gate(bool elevated = false, bool takeover = false) => new(
            _ => Owners.Dequeue(),
            p => IsOurInstance?.Invoke(p) ?? false,
            p => InstanceIsReadOnly?.Invoke(p) ?? false,
            p => Handover?.Invoke(p) ?? (true, "ok"),
            _ => WakeCount++,
            p =>
            {
                var bound = Bind?.Invoke(p) ?? true;
                if (bound) Steps.Add("bind");
                return bound;
            },
            _ => PortListening,
            (_, _) => IsOurInstance?.Invoke(0) ?? false,
            elevated, takeover,
            p => { Steps.Add("onBound"); OnBound?.Invoke(p); });

        public void Enter(ServiceStartupGate gate, int port)
        {
            var result = gate.Enter(port);
            if (result.Decision == ServiceStartupDecision.Owner) SideEffects++;
        }
    }

    [Fact]
    public void 同端口并发启动只有所有者进入副作用区()
    {
        var first = new FakeOwner(true);
        var second = new FakeOwner(false);
        var b = new Backend
        {
            IsOurInstance = _ => true,   // 老实例正在应答
            Bind = _ => true,
        };
        b.Owners.Enqueue(first);
        b.Owners.Enqueue(second);

        b.Enter(b.Gate(), 8765);
        b.Enter(b.Gate(), 8765);

        Assert.Equal(1, b.SideEffects);                     // 只有拿所有权的那份初始化
        Assert.Equal(1, b.WakeCount);                       // 第二份只唤醒已有界面
        Assert.True(second.Disposed);                       // 第二份的所有权对象被收掉
        Assert.False(first.Disposed);                       // 第一份仍持有
    }

    [Fact]
    public void 外来程序占用端口时不产生副作用()
    {
        var owner = new FakeOwner(true);
        var b = new Backend
        {
            IsOurInstance = _ => false,
            Bind = _ => false,
        };
        b.Owners.Enqueue(owner);

        var result = b.Gate().Enter(8765);

        Assert.Equal(ServiceStartupDecision.ForeignPort, result.Decision);
        Assert.Equal(0, b.SideEffects);
        Assert.Equal(0, b.WakeCount);
        Assert.True(owner.Disposed);                        // 端口没绑成就把所有权还回去
    }

    [Fact]
    public void 提权接管等旧实例退出后再绑定()
    {
        var oldGone = false;
        var owner = new FakeOwner(true);
        var b = new Backend
        {
            IsOurInstance = _ => true,
            InstanceIsReadOnly = _ => true,
            Handover = _ => { oldGone = true; return (true, "旧实例已退出"); },
            Bind = _ => oldGone,
        };
        b.Owners.Enqueue(owner);

        var result = b.Gate(elevated: true).Enter(8765);

        Assert.Equal(ServiceStartupDecision.Owner, result.Decision);
        Assert.True(oldGone);
    }

    [Fact]
    public void 显式接管等待旧实例释放所有权()
    {
        var owner = new FakeOwner(owner: false, releaseOnWait: true);
        var b = new Backend
        {
            IsOurInstance = _ => true,
            Handover = _ => (true, "旧实例已退出"),
            Bind = _ => true,
        };
        b.Owners.Enqueue(owner);

        var result = b.Gate(takeover: true).Enter(8765);

        Assert.Equal(ServiceStartupDecision.Owner, result.Decision);
        Assert.True(owner.WaitReleaseCalled);
        Assert.True(owner.IsOwner);
    }

    [Fact]
    public void 绑定阶段抛异常按占用处理且不产生副作用()
    {
        var owner = new FakeOwner(true);
        var b = new Backend
        {
            IsOurInstance = _ => false,
            Bind = _ => throw new IOException("bind failed"),
        };
        b.Owners.Enqueue(owner);

        var result = b.Gate().Enter(8765);

        Assert.Equal(ServiceStartupDecision.ForeignPort, result.Decision);
        Assert.True(owner.Disposed);
        Assert.Equal(0, b.SideEffects);
    }

    [Fact]
    public void 初始化中途异常收掉所有权与已启动服务()
    {
        var owner = new FakeOwner(true);
        var b = new Backend();
        b.Owners.Enqueue(owner);
        var result = b.Gate().Enter(8765);
        Assert.Equal(ServiceStartupDecision.Owner, result.Decision);

        var session = new ServiceStartupSession(result, b.Stop);
        Assert.Throws<IOException>(() => session.Run(() => throw new IOException("init failed")));

        Assert.True(owner.Disposed);
        Assert.Equal(1, b.StopCount);
    }

    [Fact]
    public void 绑定失败时不创建写凭据()
    {
        foreach (var bind in new Func<int, bool>[] { _ => false, _ => throw new IOException("bind failed") })
        {
            var owner = new FakeOwner(true);
            var b = new Backend
            {
                IsOurInstance = _ => false,
                Bind = bind,
            };
            b.Owners.Enqueue(owner);

            var result = b.Gate().Enter(8765);

            Assert.Equal(ServiceStartupDecision.ForeignPort, result.Decision);
            Assert.Empty(b.Steps);
            Assert.True(owner.Disposed);
        }
    }

    [Fact]
    public void 绑定成功后才创建写凭据()
    {
        var oldGone = false;
        var owner = new FakeOwner(true);
        var b = new Backend
        {
            IsOurInstance = _ => true,
            InstanceIsReadOnly = _ => true,
            Handover = _ => { oldGone = true; return (true, "旧实例已退出"); },
            Bind = _ => oldGone,
        };
        b.Owners.Enqueue(owner);

        var result = b.Gate(elevated: true).Enter(8765);

        Assert.Equal(ServiceStartupDecision.Owner, result.Decision);
        Assert.Equal(["bind", "onBound"], b.Steps);   // 接管后的第二次绑定同样排在凭据之前
    }

    [Fact]
    public void 绑定后回调抛异常不能穿过启动门或泄漏所有权()
    {
        var owner = new FakeOwner(true);
        var b = new Backend
        {
            OnBound = _ => throw new IOException("凭据写入失败"),
        };
        b.Owners.Enqueue(owner);

        var result = b.Gate().Enter(8765);

        Assert.Equal(ServiceStartupDecision.TakeoverFailed, result.Decision);
        Assert.Null(result.Owner);
        Assert.True(owner.Disposed);
        Assert.Contains("凭据写入失败", result.Detail);
    }

    [Fact]
    public void 接管后绑定回调抛异常同样释放所有权()
    {
        var oldGone = false;
        var owner = new FakeOwner(true);
        var b = new Backend
        {
            IsOurInstance = _ => true,
            InstanceIsReadOnly = _ => true,
            Handover = _ => { oldGone = true; return (true, "旧实例已退出"); },
            Bind = _ => oldGone,
            OnBound = _ => throw new IOException("凭据写入失败"),
        };
        b.Owners.Enqueue(owner);

        var result = b.Gate(elevated: true).Enter(8765);

        Assert.Equal(ServiceStartupDecision.TakeoverFailed, result.Decision);
        Assert.Null(result.Owner);
        Assert.True(owner.Disposed);
    }
}
