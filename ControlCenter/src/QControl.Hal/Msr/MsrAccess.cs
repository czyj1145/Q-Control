using System.Runtime.InteropServices;
using QControl.Hal.PawnIo;
// ⚠️ `PawnIo` 既是命名空间又是类名，直接写 PawnIoApi.Available 会撞成命名空间；用别名钉死。
using PawnIoApi = QControl.Hal.PawnIo.PawnIo;

namespace QControl.Hal.Msr;

/// <summary>
/// 全局唯一的 MSR 读写通道 —— 走 PawnIO 的官方 `IntelMSR` 模块。
///
/// **为什么是 PawnIO，而不是 ThrottleStop**（2026-11-28 实测，别再改回去）：
///   · 用户退出 ThrottleStop 时，它会把自己的驱动**服务注册项与 .sys 一起删掉**
///     （现场验证：`Win32_SystemDriver` 里 ThrottleStop 消失、`drivers\ThrottleStop.sys` 也没了）。
///     于是"退出 TS 想自己调"这件事永远做不到 —— 设备打不开，我们的 PL/欠压整块跟着消失；
///   · 更致命的是反过来的那一半：TS 主程序**开着**时它是守护模式，把 MSR 改成它自己的设定值
///     （实测写 70/70，六秒后读回 80/80）⇒ 它要么不在（没驱动）、要么在（抢旋钮），没有中间态。
///   · 而 PawnIO 本来就是这个项目的依赖（温度 / 功耗 / PL 全走它），是**随装随走的常驻内核驱动**，
///     没有 GUI、没有宿主、`ioctl_write_msr` 实测放行 0x610 与 0x150 ⇒ 一条通道全包。
///
/// ⚠️ 并发：`PawnIoModule` 的 execute 不是线程安全的（一个句柄一条命令通道），
///    所以每次读写都在这把锁里。单次 execute 是微秒级，抢占代价可以忽略。
/// ⚠️ 拿不到就返回 null / false，**绝不拿 0 顶替**；上层据此整块隐藏。
/// </summary>
public static class MsrAccess
{
    private const string ServiceName = "PawnIO";

    private static readonly object Gate = new();
    private static PawnIoModule? _mod;
    private static bool _tried;
    private static long _retryAt;
    private static string? _detail;

    /// <summary>上一次不可用的原因（人话，诊断口 / 界面提示用）。</summary>
    public static string? LastError { get { lock (Gate) { return _detail; } } }

    /// <summary>通道能不能用（模块已装载且设备可开）。失败后 60 秒再试，不每拍撞设备。</summary>
    public static bool Available
    {
        get
        {
            lock (Gate)
            {
                if (_mod is not null) return true;
                if (_tried && Environment.TickCount64 < _retryAt) return false;
                return TryLoadLocked();
            }
        }
    }

    /// <summary>把模块装进来（调用方已持锁）。</summary>
    private static bool TryLoadLocked()
    {
        _tried = true;

        if (!PawnIoApi.Available)
        {
            // 设备节点不在（ERROR_FILE_NOT_FOUND）不是"没装"：驱动服务可能刚被停、或 PnP 正在
            // 重新枚举驱动（装/更新驱动时会短暂拆掉设备对象，实测几秒内自己回来）。
            // 这时只"启动已存在的服务"再试一次，别让界面把几秒的重建当成分钟级硬故障。
            if (PawnIoApi.LastHr == PawnIoApi.HrFileNotFound)
            {
                StartExistingService();
                System.Threading.Thread.Sleep(300);
            }

            if (!PawnIoApi.Available)
            {
                _detail = PawnIoApi.LastError ?? "PawnIO 设备打不开（没安装，或当前不是管理员）";
                _retryAt = Environment.TickCount64
                           + (PawnIoApi.LastHr == PawnIoApi.HrFileNotFound ? 5_000 : 60_000);
                return false;
            }
        }

        _retryAt = Environment.TickCount64 + 60_000;   // 模块装不上就别每拍重试

        _mod = PawnIoApi.LoadModule("IntelMSR");
        if (_mod is null)
        {
            _detail = PawnIoApi.LastError ?? "IntelMSR 模块装不上";
            return false;
        }

        _detail = null;
        return true;
    }

    /// <summary>
    /// 确保可用：不行就先启动**已经存在**的 PawnIO 服务，再重试几秒。
    ///
    /// 为什么只 StartService：PawnIO 的服务是它自己安装的（StartMode=Manual）。
    /// 我们**绝不 CreateService / ChangeServiceConfig** —— 自己造孤儿服务会把
    /// ACPI 句柄搞成空指针（这个项目里有过 0x50 蓝屏的教训，见 CpuPowerBoot 旧注释）。
    /// </summary>
    public static bool EnsureDriver()
    {
        if (Available) return true;

        StartExistingService();

        for (var i = 0; i < 20; i++)
        {
            if (Available) return true;
            System.Threading.Thread.Sleep(150);
        }
        return Available;
    }

    /// <summary>读一条 MSR。通道不在 / 模块不放行 ⇒ null。</summary>
    public static ulong? Read(uint msr)
    {
        lock (Gate)
        {
            if (_mod is null && !TryLoadLocked()) return null;
            if (_mod!.TryReadMsr(msr, out var v)) return v;

            // 句柄失效（驱动重装 / 休眠唤醒 / 设备被拆过）：丢掉缓存，60 秒后重新加载。
            // 以前失败只返回 null、模块一直挂着 —— 那种情况只能重启程序才恢复（2026-12-03）。
            DropLocked();
            return null;
        }
    }

    /// <summary>写一条 MSR。**不做边界检查**（调用方自己钳），返回模块是否放行。</summary>
    public static bool Write(uint msr, ulong value)
    {
        lock (Gate)
        {
            if (_mod is null && !TryLoadLocked()) return false;
            if (_mod!.TryWriteMsr(msr, value)) return true;

            DropLocked();
            return false;
        }
    }

    /// <summary>
    /// 丢掉缓存的模块并立即允许重试（唤醒 / 驱动重装 / 用户点「重读通道」时用）。
    /// 正常情况下读写失败已经会自动丢弃 + 60 秒退避，这里只是把退避清零。
    /// </summary>
    public static void Reset()
    {
        lock (Gate)
        {
            try { _mod?.Dispose(); } catch { /* 设备已经没了，关不掉也无所谓 */ }
            _mod = null;
            _tried = false;
            _retryAt = 0;
            _detail = null;
        }
    }

    /// <summary>丢弃失效的模块，60 秒后重新加载（调用方已持锁）。</summary>
    private static void DropLocked()
    {
        try { _mod?.Dispose(); } catch { }
        _mod = null;
        _tried = true;
        _retryAt = Environment.TickCount64 + 60_000;
        _detail = "MSR 句柄失效，已丢弃缓存（60 秒后自动重载）";
    }

    // ---- SCM：只"启动"已存在的服务，不创建、不改配置 ----

    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_QUERY_STATUS = 0x0004;
    private const uint SERVICE_START = 0x0010;
    private const uint SERVICE_RUNNING = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr svc, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartServiceW(IntPtr svc, uint argc, IntPtr argv);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr h);

    private static void StartExistingService()
    {
        IntPtr scm = IntPtr.Zero, svc = IntPtr.Zero;
        try
        {
            scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return;

            svc = OpenServiceW(scm, ServiceName, SERVICE_QUERY_STATUS | SERVICE_START);
            if (svc == IntPtr.Zero) return;          // 没装 PawnIO ⇒ 什么都不做

            var st = new SERVICE_STATUS();
            if (QueryServiceStatus(svc, ref st) && st.dwCurrentState != SERVICE_RUNNING)
                StartServiceW(svc, 0, IntPtr.Zero);
        }
        catch
        {
            // 起不来就等于"这块功能隐藏"，不该影响启动
        }
        finally
        {
            if (svc != IntPtr.Zero) CloseServiceHandle(svc);
            if (scm != IntPtr.Zero) CloseServiceHandle(scm);
        }
    }
}
