using System.Diagnostics;
using QControl.Core.Localization;

namespace QControl.Core.Startup;

/// <summary>服务所有权的最小契约，便于启动门用假对象验证顺序。</summary>
public interface IServiceOwner : IDisposable
{
    bool IsOwner { get; }
    bool TryAcquire(int waitMs = 0);
    bool WaitForRelease(int timeoutMs);
}

/// <summary>
/// 整机唯一的“控制中心服务”所有权（按端口区分）。
///
/// 为什么需要它（2026-12-21）：`IsOurInstance(port)` 问的是“端口上已经有个会回 /api/status
/// 的进程吗”。两个进程同时冷启动时，谁都还没绑端口，两边都会得到 false，于是双双进入
/// AppState：各自迁移配置、判崩溃、接管风扇，最后才有一个绑上 8765 —— 副作用已经发生两遍。
/// EC 通道有自己的 <c>EcOwner</c>，但它只在 AppState 构造到一半时才申请，拦不住写盘与迁移。
///
/// 做法：启动最前面先抢一个命名互斥体（端口写进名字，不同端口互不影响）。抢不到的进程
/// 不创建 AppState、不碰配置、不碰硬件，只走“唤醒已有实例 / 等它就绪”的窗口。
/// </summary>
public sealed class ServiceOwner : IServiceOwner
{
    /// <summary>互斥体基名前缀（真正名字是 <c>Global\&lt;前缀&gt;&lt;端口&gt;</c>）。</summary>
    public const string NamePrefix = "QControl-ServiceOwner-";

    public static string BusyMessage => Loc.T("另一个控制中心正在启动或已经运行，本次不重复初始化。");

    public string Name { get; }
    public bool IsOwner => _owned;

    private readonly Mutex? _mux;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly ManualResetEventSlim _decided = new(false);
    private readonly object _takeLock = new();
    private Thread? _thread;
    private volatile bool _owned;
    private bool _disposed;

    private ServiceOwner(Mutex? mux, string name)
    {
        _mux = mux;
        Name = name;
    }

    /// <summary>
    /// 申请所有权。<paramref name="waitMs"/> = 0 时只试一次；拿不到不抛（第二实例是正常状态）。
    /// <paramref name="allowSessionFallback"/> 只给单测在非管理员环境里用，生产必须 false。
    /// </summary>
    public static ServiceOwner Start(int port, int waitMs = 0, bool allowSessionFallback = false)
    {
        var (mux, name) = OpenMutex(NamePrefix + port, allowSessionFallback);
        var owner = new ServiceOwner(mux, name);
        owner.Begin(waitMs);
        return owner;
    }

    /// <summary>再试一次（接管时用）。不设 30 秒节流 —— 等旧实例退出本来就要反复试。</summary>
    public bool TryAcquire(int waitMs = 0)
    {
        if (_mux is null || _disposed) return false;
        if (_owned) return true;
        lock (_takeLock)
        {
            if (_owned || _disposed) return _owned;
            Begin(waitMs);
            return _owned;
        }
    }

    /// <summary>等旧主人释放所有权（提权接管用）；返回是否拿到。</summary>
    public bool WaitForRelease(int timeoutMs)
    {
        if (_owned) return true;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (TryAcquire(200)) return true;
            Thread.Sleep(200);
        }
        return _owned;
    }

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

    private void Begin(int waitMs)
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
            Name = "qcontrol-service-owner",
        };
        _thread.Start();
        _decided.Wait(Math.Max(100, waitMs + 1000));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Set();

        // 与 EcOwner 同一条铁律：持有线程没退出前不能销毁事件，否则 worker 的 finally
        // 对已 Dispose 的事件 Set() 会把整个进程带崩。
        bool finished;
        try { finished = _thread?.Join(1000) ?? true; } catch { finished = false; }
        if (!finished) return;
        _stop.Dispose();
        _decided.Dispose();
        try { _mux?.Dispose(); } catch { }
    }
}
