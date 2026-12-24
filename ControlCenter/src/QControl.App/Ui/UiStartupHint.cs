using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace QControl.App.Ui;

// 新建窗口在变为前台之前可能被当成后台任务调度。仅在首帧前请求正常执行速度。
// 不改变优先级、CPU 亲和性、系统电源计划，也不覆盖已有的显式执行速度策略。
internal sealed class UiStartupHint : IDisposable
{
    private const int ProcessPowerThrottling = 4;
    private const uint ExecutionSpeed = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct Policy
    {
        public uint Version, ControlMask, StateMask;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessInformation(SafeProcessHandle process, int kind, ref Policy value, int size);

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessInformation(SafeProcessHandle process, int kind, ref Policy value, int size);

    private readonly SafeProcessHandle _handle;
    private readonly object _gate = new();
    private Timer? _timeout;
    private static readonly int Size = Marshal.SizeOf<Policy>();

    private UiStartupHint(SafeProcessHandle handle) => _handle = handle;

    internal static UiStartupHint? Begin(Process child)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 16299)) return null;
        try
        {
            var hint = new UiStartupHint(child.SafeHandle);
            var policy = new Policy { Version = 1 };
            if (!GetProcessInformation(hint._handle, ProcessPowerThrottling, ref policy, Size) ||
                (policy.ControlMask & ExecutionSpeed) != 0) return null;

            policy.ControlMask |= ExecutionSpeed;
            policy.StateMask &= ~ExecutionSpeed;
            if (!SetProcessInformation(hint._handle, ProcessPowerThrottling, ref policy, Size)) return null;
            // 窗口启动失败或未发出 ContentRendered，也不能长期占用高性能调度。
            hint._timeout = new Timer(_ => hint.Dispose(), null, 5000, Timeout.Infinite);
            return hint;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception
                                   or EntryPointNotFoundException) { return null; }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_timeout == null) return;
            var policy = new Policy { Version = 1 };
            // 保留其他策略的最新值。外部已接管执行速度时尊重其选择。
            if (GetProcessInformation(_handle, ProcessPowerThrottling, ref policy, Size) &&
                (policy.ControlMask & ExecutionSpeed) != 0 && (policy.StateMask & ExecutionSpeed) == 0)
            {
                policy.ControlMask &= ~ExecutionSpeed;
                SetProcessInformation(_handle, ProcessPowerThrottling, ref policy, Size);
            }
            _timeout.Dispose();
            _timeout = null;
        }
    }
}
