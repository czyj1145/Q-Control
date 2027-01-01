using System.Management;
using System.Threading;

namespace QControl.App.HotKey;

/// <summary>
/// 订阅 `root\WMI` 下的一个事件类（`GMC_WMIEvent` / `WMI2Event`）。
///
/// 为什么用 `ManagementEventWatcher` 而不是照搬早先实现的
/// `ExecNotificationQuery` + `NextEvent(500)` 轮询：
///   ① 早先实现那套 500ms 超时轮询是为了让 `stop` 能及时生效，还要自己分辨
///      "超时"和"订阅断了"（`_is_wmi_timeout` 那堆注释就是这么来的）；
///   ② `ManagementEventWatcher` 自带后台线程推送 `EventArrived`，`Stop()` 即刻返回，
///      没有"超时被误判成断线 ⇒ 反复重订阅 ⇒ 事件在空窗期丢失"这类问题。
///
/// 多进程同时订阅是安全的（纯只读监听，互不抢占），不会影响原厂软件。
///
/// ⚠️ 状态字段由 WMI 回调线程写、HTTP 状态线程读：Count 走 Interlocked，
///    其余走 _state 锁（见 2026-12-01 审查）。事件处理器必须在 Dispose 里退订，
///    否则回调会一直拽着宿主对象；Start 重复调用要挡住，别静默漏掉旧 watcher。
/// </summary>
internal sealed class WmiEventWatcher : IDisposable
{
    private readonly object _state = new();
    private readonly string _className;
    private ManagementEventWatcher? _watcher;
    private EventArrivedEventHandler? _arrived;
    private StoppedEventHandler? _stopped;

    private long _count;
    private double _lastAt;
    private string? _lastError;
    private bool _available;
    private bool _running;

    public string? LastError
    {
        get { lock (_state) return _lastError; }
        private set { lock (_state) _lastError = value; }
    }

    public bool Available
    {
        get { lock (_state) return _available; }
        private set { lock (_state) _available = value; }
    }

    public bool Running
    {
        get { lock (_state) return _running; }
        private set { lock (_state) _running = value; }
    }

    public long Count => Interlocked.Read(ref _count);

    public double? LastAt
    {
        get { lock (_state) return _lastAt > 0d ? _lastAt : null; }
        private set { lock (_state) _lastAt = value ?? 0d; }
    }

    public WmiEventWatcher(string className) => _className = className;

    /// <summary>
    /// 开始监听。`onEvent` 拿到的是 `EventDetail` 的原始字节（事件里唯一有信息量
    /// 的属性）。失败返回 false 并在 `LastError` 里说明 —— 调用方只记日志，不阻断启动。
    /// </summary>
    public bool Start(Action<byte[]> onEvent)
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\WMI");
            scope.Connect();

            // ⚠️ 必须用 (scope, query) 这个构造：`new ManagementEventWatcher(string)`
            //    会把整串当 WQL 解析，而 `new ManagementObjectSearcher(string, ObjectQuery)`
            //    这种重载根本就不存在（编译不过）。
            var watcher = new ManagementEventWatcher(scope, new EventQuery($"SELECT * FROM {_className}"));
            // 占位、订阅、启动都在同一把锁内：否则 Dispose 可能在 _watcher 已赋值、
            // 委托还没写回时插进来，既退订不到回调，又会让 Start 对已释放的 watcher 订阅。
            lock (_state)
            {
                if (_watcher is not null)
                {
                    watcher.Dispose();
                    _lastError = "已经启动，重复 Start 被忽略";
                    return false;
                }
                _watcher = watcher;

                _arrived = (_, e) =>
                {
                    try
                    {
                        Interlocked.Increment(ref _count);
                        LastAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
                        onEvent(ReadDetail(e.NewEvent));
                    }
                    catch (Exception ex)
                    {
                        // 回调里的异常绝不能打死监听线程
                        LastError = "onEvent: " + ex.Message;
                    }
                };
                // 订阅断了（WMI 服务重启等）：记下来，不自动重建 —— 重建逻辑在
                // 早先实现里踩过一串坑，这里先如实暴露，等真机验到再说。
                _stopped = (_, e) =>
                {
                    Running = false;
                    LastError = "订阅停止：" + e.Status;
                };
                watcher.EventArrived += _arrived;
                watcher.Stopped += _stopped;

                watcher.Start();
                Available = true;
                Running = true;
                return true;
            }
        }
        catch (Exception e)
        {
            LastError = e.Message;
            Available = false;
            Running = false;
            Dispose();                 // 半途失败也别把还没启起来的 watcher 留在字段里
            return false;
        }
    }

    /// <summary>
    /// 取 `EventDetail`。CIM 里它是 `uint8[]`：System.Management 一般给 `byte[]`，
    /// 个别包装会给 `object[]`（元素是 byte/ushort）—— 两种都兜住。
    /// </summary>
    private static byte[] ReadDetail(ManagementBaseObject ev)
    {
        try
        {
            var value = ev.Properties["EventDetail"]?.Value;
            switch (value)
            {
                case byte[] bytes:
                    return bytes;
                case object[] arr:
                {
                    var outBytes = new byte[arr.Length];
                    for (var i = 0; i < arr.Length; i++)
                        outBytes[i] = arr[i] is IConvertible c ? Convert.ToByte(c) : (byte)0;
                    return outBytes;
                }
                default:
                    return [];
            }
        }
        catch
        {
            return [];
        }
    }

    public void Dispose()
    {
        ManagementEventWatcher? watcher;
        EventArrivedEventHandler? arrived;
        StoppedEventHandler? stopped;
        lock (_state)
        {
            watcher = _watcher;
            arrived = _arrived;
            stopped = _stopped;
            _watcher = null;
            _arrived = null;
            _stopped = null;
            _running = false;
        }
        if (watcher is null) return;

        // 先退订再 Stop/Dispose：Stop 自己也会抛 Stopped 事件，
        // 不退订的话回调会在对象已经"死掉"之后还改一次状态。
        try { if (arrived is not null) watcher.EventArrived -= arrived; } catch { }
        try { if (stopped is not null) watcher.Stopped -= stopped; } catch { }
        try { watcher.Stop(); } catch { }
        try { watcher.Dispose(); } catch { }
    }
}
