using System;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace QControl.Shared;

/// <summary>
/// 注册 / 校验 PawnIO 驱动 —— **安装器、绿色版引导器、主程序自愈三处共用的唯一一份实现**。
///
/// 为什么必须共用：三个入口都在做同一件事（把官方 inf/sys/cat 注册成 `Root\PawnIO`
/// 设备），以前各写一份，于是同一个 bug 修一处漏两处 —— 最典型的就是 2026-12-03
/// 那次：主程序里的自愈路径已经会「先把 INF 收进 DriverStore 再装」，两个安装路径
/// 还是直接把手里的 INF 扔给 API。
///
/// ⚠️ **只调 `UpdateDriverForPlugAndPlayDevices` 是装不上的**（这是 2026-12-03 报障
///    「重装系统后自带 PawnIO 不可用、自己装一个官方 PawnIO 就好了」的根因）：
///    那个 API 的语义是"给**已经存在**的设备换驱动"，硬件 ID 匹配不到任何设备实例时
///    直接返回 `ERROR_NO_SUCH_DEVINST`（MSDN：*the device is not plugged in*），
///    **它自己不会创建设备节点**。而重装过的系统上 `Root\PawnIO` 节点根本不存在
///    （没人创建过），所以整条安装链从第一步就失败了；官方 setup.exe 走的是
///    devcon 那套（先 `SetupDiCreateDeviceInfo` + `DIF_REGISTERDEVICE` 建节点，
///    再装驱动），所以"另外装一个 PawnIO 就正常了"。
///    结论：本文件必须自己建设备节点，顺序不能反 —— 先建节点，再装驱动。
///
/// ⚠️ 第二个坑（同一天查出来）：**驱动包的字节不能被动**。cat 里存的是
///    inf / sys 的逐字节哈希，装之前 Windows 会重新算一遍。仓库里 `pawnio.inf`
///    曾被 .gitattributes 的 `text=auto eol=lf` 规范成 LF（官方原件是 CRLF，
///    1214 → 1163 字节），装驱动恒失败于
///    `ERROR_FILE_HASH_NOT_IN_CATALOG (0xE000024B)`，一个字节都装不进去。
///    这类失败在"早就装过官方 PawnIO"的机器上看不出来（节点在、驱动在），
///    只有干净系统才暴露 —— 所以两个坑都得填。
///
/// ⚠️ 「装好了没有」不能看注册表里有没有 Enum 键、也不能看服务在不在：节点建好后
///    驱动可能因为签名 / 文件缺失根本没起来（设备管理器里一个黄色感叹号），
///    这两种判据都会说"已装"，于是永远不重试、读数永远空着。
///    这里用 `CM_Get_DevNode_Status` **加** 节点上的 `Service` 值：有配置问题码
///    （28 没驱动 / 39 驱动损坏 / 52 签名验证失败 …），或者节点根本没绑驱动服务，
///    都不算装好。
///    ⚠️ 只看 `CM_Get_DevNode_Status` 不够：自己建出来的空节点（没有 Service、
///    没有驱动）在 CM 眼里**没有** DN_HAS_PROBLEM，会被误判成"就绪"、永不重试。
///
/// ⚠️ 装驱动要管理员。非管理员调用会失败在 `SetupDiCallClassInstaller` /
///    `SetupCopyOEMInf` 上，错误码照实写进日志。
/// </summary>
internal static class PawnIoDriver
{
    /// <summary>硬件 ID（与官方 INF 的 `[Standard...]` 段一致）。</summary>
    public const string HardwareId = @"Root\PawnIO";

    /// <summary>驱动服务名（官方 INF 的 `AddService = PawnIO`）。</summary>
    public const string ServiceName = "PawnIO";

    /// <summary>驱动包目录名（安装目录 / 绿色版根下的 `PawnIO\`）。</summary>
    public const string PackDirName = "PawnIO";

    /// <summary>`SoftwareDevice` 类 GUID —— 建 `Root\` 设备节点时必须指明类。</summary>
    /// <remarks>返回副本而不是静态只读字段：下面几个 API 要 `ref Guid`，只读字段不能 by-ref 传。</remarks>
    private static Guid DeviceClassGuid() => new("62f9c741-b25a-46ce-b54c-9bccce08b6f2");

    // ---------------------------------------------------------------- 状态

    /// <summary>
    /// 设备当前的问题码：**0 = 正常可用**；大于 0 = 有配置问题（见 <see cref="DescribeProblem"/>）；
    /// `-1` = 没有可用的设备节点（干净系统 / 被卸载过 / 只有幽灵节点）。
    /// </summary>
    public static int Problem()
    {
        var present = 0;
        var worst = 0;

        foreach (var id in EnumerateInstances())
        {
            if (!CmLocateDevNode(out var dn, id, CmLocateNormal)) continue;   // 幽灵节点不算
            present++;

            // 节点在但没绑驱动服务 = 我们建设备节点那一步成功了、装驱动那一步没成功。
            // 这种空节点在 CM 眼里没有 DN_HAS_PROBLEM，只看状态会误判成"就绪"。
            if (!HasDriverBound(id))
            {
                if (worst == 0) worst = ProblemNoDriver;
                continue;
            }

            if (!CmGetDevNodeStatus(out var status, out var problem, dn))
            {
                // 状态读不出来 ≠ 没问题：worst 初值是 0，直接 continue 会让"节点在但
                // 谁都读不出状态"这种设备被报成就绪（与上面空节点的坑同形）。
                if (worst == 0) worst = ProblemNoDriver;
                continue;
            }
            if ((status & DnHasProblem) == 0) return 0;      // 找到一个真正能用的就够
            if (worst == 0) worst = (int)problem;
        }

        return present == 0 ? NoNode : worst;
    }

    /// <summary><see cref="Problem"/> 的"没有节点"。</summary>
    private const int NoNode = -1;

    /// <summary>`CM_PROB_FAILED_INSTALL`：节点在、驱动没装上。</summary>
    private const int ProblemNoDriver = 28;

    /// <summary>节点上有没有绑定驱动服务（`Enum\ROOT\PAWNIO\&lt;实例&gt;\Service` 非空）。</summary>
    private static bool HasDriverBound(string instanceId)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Enum\" + instanceId);
            return k?.GetValue("Service") is string s && s.Length > 0;
        }
        catch { return false; }
    }

    /// <summary>节点在、驱动也起来了（没有配置问题码）。</summary>
    public static bool IsInstalled => Problem() == 0;

    /// <summary>问题码 → 人话（日志与界面提示用）。</summary>
    public static string DescribeProblem(int problem) => problem switch
    {
        -1 => "没有可用的 Root\\PawnIO 设备节点（驱动没装、节点被删过，或只剩幽灵节点）",
        0 => "就绪",
        28 => "设备在，但没有安装驱动（配置问题码 28）",
        39 => "驱动文件损坏或被系统阻止加载（配置问题码 39）",
        52 => "驱动签名无法验证（配置问题码 52，系统策略/时间未同步常见）",
        24 => "设备不在位（配置问题码 24）",
        14 => "需要重启一次才生效（配置问题码 14）",
        10 => "设备无法启动（配置问题码 10）",
        _ => "设备配置有问题（配置问题码 " + problem.ToString(CultureInfo.InvariantCulture) + "）",
    };

    // ---------------------------------------------------------------- 安装

    /// <summary>
    /// 确保驱动可用：**没有设备节点就先建节点**，再收 INF 进 DriverStore、装驱动、
    /// 启动服务，最后按 `CM_Get_DevNode_Status` 复核。
    ///
    /// 返回 true = 复核通过（不是"API 说成功"）。所有异常内部兜住，原因写 <paramref name="log"/>。
    /// </summary>
    public static bool Ensure(string packDir, Action<string>? log)
    {
        try
        {
            var problem = Problem();
            if (problem == 0)
            {
                StartService(log);
                return true;
            }

            log?.Invoke("PawnIO：当前状态 = " + DescribeProblem(problem) + "，开始安装");

            if (!File.Exists(Path.Combine(packDir, "pawnio.inf"))
                || !File.Exists(Path.Combine(packDir, "PawnIO.sys")))
            {
                log?.Invoke("PawnIO：驱动包不全（缺 pawnio.inf / PawnIO.sys）：" + packDir);
                return false;
            }

            // 1) INF 收进 DriverStore。干净系统上 DriverStore 是空的，而驱动文件、目录
            //    都要从库里落地（INF 里 DestinationDirs=13 ⇒ System32\drivers）。
            //    ERROR_FILE_EXISTS(183) 表示库里已有同一份，正常继续。
            var storeInf = CopyInfToStore(packDir, log);

            // 2) 没有设备节点就先建一个 —— 少了这一步，下面那个 API 一定返回
            //    ERROR_NO_SUCH_DEVINST（"the device is not plugged in"）。
            var created = false;
            if (problem < 0)
            {
                created = CreateDeviceNode(log);
                if (!created) return false;
            }

            // 3) 装驱动。MSDN 明确要求传**发行目录里的** INF（不要传 %SystemRoot%\inf
            //    下的 oemXX.inf），所以首选驱动包里的那份；失败再试 DriverStore 里那份
            //    （少数机器上打包目录已被清理/只读，库里的那份才是完整包）。
            var ok = UpdateDriver(packDir, storeInf, log);
            if (!ok && created)
            {
                // 留着会变成设备管理器里的黄色感叹号，下次还可能被当成"已装"——
                // 装不上就撤掉刚建的节点，回到干净状态。
                RemoveDeviceNode(log);
            }
            if (!ok) return false;

            StartService(log);

            // 4) 复核：API 说成功不算数，配置问题码清掉了才算。
            var after = Problem();
            if (after != 0)
            {
                log?.Invoke("PawnIO：装完复核仍未就绪 —— " + DescribeProblem(after));
                return false;
            }
            log?.Invoke("PawnIO：驱动已就绪（Root\\PawnIO）");
            return true;
        }
        catch (Exception e)
        {
            log?.Invoke("PawnIO：安装异常：" + e.Message);
            return false;
        }
    }

    /// <summary>
    /// `SetupCopyOEMInf` 把 INF 收进 DriverStore，返回库里的 `oemXX.inf` 全路径
    /// （拿不到就返回 null —— 调用方据此决定要不要退回原始路径）。
    /// </summary>
    private static string? CopyInfToStore(string packDir, Action<string>? log)
    {
        var inf = Path.Combine(packDir, "pawnio.inf");
        var buf = new StringBuilder(520);
        if (SetupCopyOEMInf(inf, null, SpostPath, 0, buf, buf.Capacity, out _, out _))
        {
            var dst = buf.Length > 0 ? buf.ToString() : null;
            log?.Invoke("PawnIO：INF 已收进 DriverStore" + (dst is null ? "" : "（" + Path.GetFileName(dst) + "）"));
            return dst;
        }

        var err = Marshal.GetLastWin32Error();
        if (err == ErrorFileExists)
        {
            log?.Invoke("PawnIO：INF 已在 DriverStore 里（err=183），继续");
            return null;
        }
        // 不致命：下一步还会用驱动包里的 INF 直接装；这里只记账
        log?.Invoke("PawnIO：INF 收进 DriverStore 失败 " + DescribeError(err));
        return null;
    }

    /// <summary>
    /// Win32 / SetupAPI 错误码 → 日志文本。**一定要带十六进制**：SETUPAPI 的
    /// 0xE0xxxxxx 在十进制下是一串看不懂的负数，翻文档全靠这个十六进制值。
    /// </summary>
    private static string DescribeError(int err)
    {
        var hint = (uint)err switch
        {
            // 驱动包被改过：cat 里的哈希与实际文件对不上
            0xE000024Bu => "（文件哈希不在 cat 目录里：驱动包被改过，最常见的是 inf 的行尾被换行规范化动过）",
            0xE0000247u => "（INF 没有配套的 cat）",
            0xE0000248u => "（cat 的签名被系统策略拒绝）",
            0xE000020Bu => "（没有匹配的设备实例：设备节点还没建）",
            _ => "",
        };
        var text = "";
        try { text = new Win32Exception(err).Message; } catch { /* 忽略 */ }
        if (string.IsNullOrWhiteSpace(text) || text.StartsWith("Unknown", StringComparison.OrdinalIgnoreCase))
            text = "";
        return $"err=0x{err:X8}" + (text.Length > 0 ? "（" + text + "）" : "") + hint;
    }

    /// <summary>
    /// 为 `Root\PawnIO` 创建 PnP 设备节点（devcon install 的做法）：
    /// `SetupDiCreateDeviceInfoList` → `SetupDiCreateDeviceInfo` → 写硬件 ID →
    /// `SetupDiCallClassInstaller(DIF_REGISTERDEVICE)`。
    /// </summary>
    private static bool CreateDeviceNode(Action<string>? log)
    {
        var guid = DeviceClassGuid();
        var set = SetupDiCreateDeviceInfoList(ref guid, IntPtr.Zero);
        if (set == IntPtr.Zero || set == InvalidHandle)
        {
            log?.Invoke("PawnIO：建设备节点失败（CreateDeviceInfoList）" + DescribeError(Marshal.GetLastWin32Error()));
            return false;
        }

        try
        {
            var data = new SpDevInfoData { cbSize = Marshal.SizeOf<SpDevInfoData>() };
            if (!SetupDiCreateDeviceInfo(set, "PawnIO", ref guid, "PawnIO",
                                        IntPtr.Zero, DicdGenerateId, ref data))
            {
                log?.Invoke("PawnIO：建设备节点失败（CreateDeviceInfo）" + DescribeError(Marshal.GetLastWin32Error()));
                return false;
            }

            // 硬件 ID 是 REG_MULTI_SZ：两段 \0 结尾（字符串 + 空串）
            var id = Encoding.Unicode.GetBytes(HardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryProperty(set, ref data, SpdrpHardwareId, id, id.Length))
            {
                log?.Invoke("PawnIO：建设备节点失败（写硬件 ID）" + DescribeError(Marshal.GetLastWin32Error()));
                return false;
            }

            if (!SetupDiCallClassInstaller(DifRegisterDevice, set, ref data))
            {
                log?.Invoke("PawnIO：注册设备节点失败" + DescribeError(Marshal.GetLastWin32Error())
                            + "（非管理员会在这里被拒）");
                return false;
            }

            log?.Invoke("PawnIO：已创建 Root\\PawnIO 设备节点" + DeviceInstanceSuffix(data.DevInst));
            return true;
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(set);
        }
    }

    /// <summary>装不上时撤掉刚建的节点，别在设备管理器里留一个黄色感叹号。</summary>
    private static void RemoveDeviceNode(Action<string>? log)
    {
        // 空的设备信息集（不绑类）才能装任意类的实例：SetupDiCreateDeviceInfoList
        // 的第一个参数传 NULL。以前用 SetupDiGetClassDevs + DIGCF_ALLCLASSES，
        // 在"设备刚建、还没绑驱动"的实例上打不开，于是删除静默失败。
        foreach (var id in EnumerateInstances())
        {
            if (!CmLocateDevNode(out _, id, CmLocateNormal)) continue;

            var set = SetupDiCreateEmptyDeviceInfoList(IntPtr.Zero, IntPtr.Zero);
            if (set == IntPtr.Zero || set == InvalidHandle)
            {
                log?.Invoke("PawnIO：撤节点失败（建设备信息集）" + DescribeError(Marshal.GetLastWin32Error()));
                return;
            }
            try
            {
                var data = new SpDevInfoData { cbSize = Marshal.SizeOf<SpDevInfoData>() };
                if (!SetupDiOpenDeviceInfo(set, id, IntPtr.Zero, 0, ref data))
                {
                    log?.Invoke("PawnIO：撤节点失败（打开实例）" + DescribeError(Marshal.GetLastWin32Error()));
                    return;
                }
                if (!SetupDiCallClassInstaller(DifRemove, set, ref data))
                {
                    log?.Invoke("PawnIO：撤节点失败（DIF_REMOVE）" + DescribeError(Marshal.GetLastWin32Error()));
                    return;
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }

            log?.Invoke("PawnIO：已撤掉装不上的设备节点 " + id);
            return;
        }
    }

    private static string DeviceInstanceSuffix(int devInst)
    {
        var buf = new StringBuilder(256);
        return CmGetDeviceId((uint)devInst, buf, buf.Capacity)
            ? "（" + buf.ToString() + "）"
            : "";
    }

    private static bool UpdateDriver(string packDir, string? storeInf, Action<string>? log)
    {
        foreach (var inf in new[] { Path.Combine(packDir, "pawnio.inf"), storeInf })
        {
            if (string.IsNullOrEmpty(inf)) continue;
            if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, HardwareId, inf!, InstallFlagForce, out var reboot))
            {
                log?.Invoke("PawnIO：装驱动失败 " + DescribeError(Marshal.GetLastWin32Error()) + " ·INF=" + inf);
                continue;
            }
            if (reboot) log?.Invoke("PawnIO：驱动已装好，系统要求重启才生效");
            return true;
        }
        return false;
    }

    private static void StartService(Action<string>? log)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero)
        {
            log?.Invoke("PawnIO：打开服务管理器失败 err=" + Marshal.GetLastWin32Error());
            return;
        }
        try
        {
            var svc = OpenServiceW(scm, ServiceName, ServiceStart | ServiceQueryStatus);
            if (svc == IntPtr.Zero)
            {
                log?.Invoke("PawnIO：服务不存在 err=" + Marshal.GetLastWin32Error() + "（交给按需启动）");
                return;
            }
            try
            {
                if (StartServiceW(svc, 0, IntPtr.Zero)) log?.Invoke("PawnIO：服务已启动");
                else
                {
                    var err = Marshal.GetLastWin32Error();
                    // 1056 = 已在运行，不是错误
                    if (err != ErrorServiceAlreadyRunning)
                        log?.Invoke("PawnIO：启动服务失败 err=" + err + "（交给按需启动）");
                }
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    // ---------------------------------------------------------------- 枚举

    /// <summary>
    /// 注册表里登记过的 `Root\PawnIO` 实例 ID（`ROOT\PAWNIO\0000` 这种）。
    /// 只做"有哪些候选"，是不是真的在、有没有问题交给 `CM_*` 判。
    /// </summary>
    private static string[] EnumerateInstances()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Enum\ROOT\PAWNIO");
            if (key is null) return Array.Empty<string>();
            var names = key.GetSubKeyNames();
            var list = new string[names.Length];
            for (var i = 0; i < names.Length; i++) list[i] = @"ROOT\PAWNIO\" + names[i];
            return list;
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    // ---------------------------------------------------------------- P/Invoke

    private static readonly IntPtr InvalidHandle = new(-1);

    private const int SpostPath = 1;
    private const int ErrorFileExists = 183;
    private const int InstallFlagForce = 0x00000001;
    private const int DicdGenerateId = 0x00000001;
    private const int DifRegisterDevice = 0x00000019;   // 25
    private const int DifRemove = 0x00000005;
    private const int SpdrpHardwareId = 0x00000001;
    private const int CmLocateNormal = 0x00000000;
    private const uint DnHasProblem = 0x00000400;
    private const int ScManagerConnect = 0x0001;
    private const int ServiceStart = 0x0010;
    private const int ServiceQueryStatus = 0x0004;
    private const int ErrorServiceAlreadyRunning = 1056;

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public int cbSize;
        public Guid ClassGuid;
        public int DevInst;
        public IntPtr Reserved;
    }

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(IntPtr classGuid, IntPtr hwndParent);

    /// <summary>同上，但第一个参数可能为 NULL（空设备信息集，不绑类）。</summary>
    [DllImport("setupapi.dll", EntryPoint = "SetupDiCreateDeviceInfoList", SetLastError = true)]
    private static extern IntPtr SetupDiCreateEmptyDeviceInfoList(IntPtr classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwndParent);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCreateDeviceInfo(
        IntPtr deviceInfoSet, string deviceName, ref Guid classGuid, string? deviceDescription,
        IntPtr hwndParent, int creationFlags, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiSetDeviceRegistryProperty(
        IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData, int property,
        byte[] propertyBuffer, int propertyBufferSize);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiCallClassInstaller(
        int installFunction, IntPtr deviceInfoSet, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiOpenDeviceInfo(
        IntPtr deviceInfoSet, string deviceInstanceId, IntPtr hwndParent, int flags,
        ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupCopyOEMInf(
        string sourceInfFileName, string? oemSourceMediaLocation, int oemSourceMediaType,
        int copyStyle, StringBuilder? destinationInfFileName, int destinationInfFileNameSize,
        out int requiredSize, out IntPtr destinationInfFileNameComponent);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateDriverForPlugAndPlayDevices(
        IntPtr hwndParent, string hardwareId, string fullInfPath, int installFlags,
        [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, int flags);

    [DllImport("cfgmgr32.dll", SetLastError = true)]
    private static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, int flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int CM_Get_Device_IDW(uint devInst, StringBuilder buffer, int bufferLen, int flags);

    private static bool CmLocateDevNode(out uint devInst, string deviceId, int flags)
        => CM_Locate_DevNodeW(out devInst, deviceId, flags) == 0;

    private static bool CmGetDevNodeStatus(out uint status, out uint problem, uint devInst)
        => CM_Get_DevNode_Status(out status, out problem, devInst, 0) == 0;

    private static bool CmGetDeviceId(uint devInst, StringBuilder buffer, int len)
        => CM_Get_Device_IDW(devInst, buffer, len, 0) == 0;

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, int access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, int access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr service, int numArgs, IntPtr args);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
