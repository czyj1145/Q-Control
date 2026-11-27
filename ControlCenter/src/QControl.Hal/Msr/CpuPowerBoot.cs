using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace QControl.Hal.Msr;

/// <summary>
/// 开机把上次设的功耗墙写回去，必要时先把 ThrottleStop 的驱动拉起来。
///
/// 为什么需要这个：MSR 是**易失**的，重启后 PL 回到固件默认。而 ThrottleStop 的驱动服务
/// 是 `StartMode=Manual`，重启也不会自己加载 —— 不处理的话每次开机都得手动开一次 TS。
///
/// 这里只做两件**不改变系统配置**的事：
///   1. `StartService("ThrottleStop")` —— 启动一个**已经存在**的服务（不创建、不改 binPath）；
///   2. 把上次的值写回 MSR。
/// 服务不存在（没装 TS）或驱动文件被清掉时就安静地什么都不做，界面照旧走降级分支。
/// ⚠️ 绝不 `CreateService`/`ChangeServiceConfig`：OpenRevo 源码里那句警告是对的 ——
///    自己造一个 iocbios2 式的孤儿服务会让 ACPI 句柄空指针，直接 0x50 蓝屏。
/// </summary>
public static class CpuPowerBoot
{
    private const string ServiceName = "ThrottleStop";

    private static string StorePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Q-Control", "cpu-power.json");

    // ---- SC manager ----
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
    private static extern IntPtr OpenSCManagerW(string machine, string database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr svc, ref SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartServiceW(IntPtr svc, uint argc, IntPtr argv);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr h);

    /// <summary>
    /// 确保驱动就绪：先看设备能不能开，不能就尝试启动已存在的服务。
    /// 返回"最终设备可用吗"。全程不抛异常 —— 这一步失败只意味着功能隐藏，不该影响启动。
    /// </summary>
    public static bool EnsureDriver()
    {
        if (ThrottleStopMsr.Available()) return true;

        IntPtr scm = IntPtr.Zero, svc = IntPtr.Zero;
        try
        {
            scm = OpenSCManagerW(null!, null!, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return false;

            svc = OpenServiceW(scm, ServiceName, SERVICE_QUERY_STATUS | SERVICE_START);
            if (svc == IntPtr.Zero) return false;      // 服务不存在 = 没装 TS

            var st = new SERVICE_STATUS();
            if (QueryServiceStatus(svc, ref st) && st.dwCurrentState != SERVICE_RUNNING)
                StartServiceW(svc, 0, IntPtr.Zero);

            // 驱动加载是异步的，给它一点时间（实测 200~800ms）
            for (var i = 0; i < 20; i++)
            {
                if (ThrottleStopMsr.Available()) return true;
                System.Threading.Thread.Sleep(150);
            }
            return false;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (svc != IntPtr.Zero) CloseServiceHandle(svc);
            if (scm != IntPtr.Zero) CloseServiceHandle(scm);
        }
    }

    /// <summary>上次由 Q-Control 写入的功耗墙（null = 从没设过）。</summary>
    public static (int Pl1, int Pl2)? Load()
    {
        try
        {
            if (!File.Exists(StorePath)) return null;
            var n = JsonNode.Parse(File.ReadAllText(StorePath));
            var a = n?["pl1_w"]?.GetValue<int>();
            var b = n?["pl2_w"]?.GetValue<int>();
            return a is { } x && b is { } y ? (x, y) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>记住这次写入的值（同名文件只留一份，值小、写得少）。</summary>
    public static void Save(int pl1Watts, int pl2Watts)
    {
        try
        {
            var dir = Path.GetDirectoryName(StorePath)!;
            Directory.CreateDirectory(dir);
            var n = new JsonObject
            {
                ["pl1_w"] = pl1Watts,
                ["pl2_w"] = pl2Watts,
                ["saved_at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
            File.WriteAllText(StorePath, n.ToJsonString());
        }
        catch
        {
            // 存不上不影响功能本身，下次开机不重放而已
        }
    }

    /// <summary>
    /// 开机应用：拉驱动 → 写回上次的值。**失败静默**（没装 TS / 驱动被清 / MSR 被锁都属正常）。
    /// 返回 (驱动可用, 是否真的写进去了)。
    /// </summary>
    public static (bool DriverReady, bool Applied) ApplySaved()
    {
        var saved = Load();
        if (saved is not { } v) return (false, false);

        if (!EnsureDriver()) return (false, false);

        var (ok, _, _) = ThrottleStopMsr.Write(v.Pl1, v.Pl2);
        return (true, ok);
    }
}
