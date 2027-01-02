using System.Runtime.InteropServices;

namespace QControl.App.Power;

/// <summary>
/// 系统级睡眠/唤醒通知（<c>PowerRegisterSuspendResumeNotification</c>），不依赖窗口句柄，
/// 也不走需要 STA 线程的 <c>SystemEvents.PowerModeChanged</c>。
///
/// <para>
/// 回调线程属于系统电源通知链路，不能在那里做 EC 往返（可能阻塞数秒），
/// 只把「进睡眠 / 已唤醒」投到线程池，由 AppState 串行处理。
/// </para>
/// </summary>
internal sealed class SuspendGuard : IDisposable
{
    private const int DeviceNotifyCallback = 2;
    private const int PbtApmSuspend = 4;
    private const int PbtApmResumeAutomatic = 18;
    private const int PbtApmResumeSuspend = 7;

    private delegate uint DeviceNotifyCallbackFn(IntPtr context, uint eventType, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public DeviceNotifyCallbackFn Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerRegisterSuspendResumeNotification(
        uint flags, ref DeviceNotifySubscribeParameters parameters, out IntPtr registration);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registration);

    private readonly DeviceNotifyCallbackFn _callback; // 保住委托，防止回调被 GC 回收
    private readonly Action<bool> _onSuspend;
    private readonly object _gate = new();
    private IntPtr _registration;
    private bool _disposed;

    public SuspendGuard(Action<bool> onSuspend)
    {
        _onSuspend = onSuspend;
        _callback = OnNotification;
    }

    /// <summary>注册通知。失败返回 false（只记日志，不阻断后端启动）。</summary>
    public bool Start()
    {
        lock (_gate)
        {
            if (_disposed || _registration != IntPtr.Zero) return false;
            var parameters = new DeviceNotifySubscribeParameters
            {
                Callback = _callback,
                Context = IntPtr.Zero,
            };
            var rc = PowerRegisterSuspendResumeNotification(
                DeviceNotifyCallback, ref parameters, out var reg);
            if (rc != 0) return false;
            _registration = reg;
            return true;
        }
    }

    private uint OnNotification(IntPtr context, uint eventType, IntPtr setting)
    {
        bool? suspend = eventType switch
        {
            PbtApmSuspend => true,
            PbtApmResumeAutomatic or PbtApmResumeSuspend => false,
            _ => null,
        };
        if (suspend is not { } value) return 0;
        var action = _onSuspend;
        ThreadPool.UnsafeQueueUserWorkItem(
            static state => { try { state.Action(state.Suspend); } catch { } },
            (Action: action, Suspend: value), preferLocal: false);
        return 0;
    }

    public void Dispose()
    {
        IntPtr reg;
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            reg = _registration;
            _registration = IntPtr.Zero;
        }
        if (reg != IntPtr.Zero)
        {
            try { PowerUnregisterSuspendResumeNotification(reg); } catch { }
        }
    }
}
