using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.ServiceProcess;
using System.Text;
using System.Threading;

namespace QControl.Boot;

/// <summary>
/// 传感器驱动（PawnIO）的检测与安装 —— **绿色版专用**。
///
/// 为什么需要它（2026-11-28 用户：「绿色版运行 EXE 自动下载」）：
/// 控制中心已经不再依赖 HWiNFO，PCH 温度 / CPU 电压 / PL1·PL2 全走 PawnIO 的 ring0 通道；
/// 安装版由安装器负责装驱动，绿色版**没有安装器** —— 不补这一步，用户拿到的就是一个
/// "有几行莫名其妙永远空着"的程序。
///
/// 三条优先级（从最可靠往下退）：
/// <list type="number">
/// <item><b>本地驱动包</b>：绿色版包里带了 `PawnIO\pawnio.inf / PawnIO.sys / PawnIO.cat`
///   （官方 2.2.0 原件，共约 150 KB）⇒ 直接注册，**离线可装、无 GUI、几秒钟**；</item>
/// <item><b>下载官方安装包</b>：本地那三个文件被删了（精简包 / 杀软误删）⇒ 从
///   `pawnio.eu` 的 GitHub releases 拉 `PawnIO_setup.exe` 再跑它（会弹它自己的界面，
///   用户点一下才装完 —— 这是唯一带交互的路径，所以放在最后）；</item>
/// <item><b>放弃</b>：两条都失败就照常启动主程序，那三项读数整行隐藏，其它功能不受影响。</item>
/// </list>
///
/// ⚠️ 安装驱动要管理员。引导器自己**不带** requireAdministrator 清单（绿色版双击不该先弹
///    UAC），所以走 `runas` 把自己重新拉起一次、只做安装这一段（<see cref="InstallFlag"/>），
///   装完退出，原进程继续启动主程序。与装 .NET 运行时同一个思路。
/// ⚠️ 已装（服务在 / 官方目录有 PawnIOLib.dll）时 **一个字节都不写**，只花一次服务查询。
/// </summary>
internal static class PawnIoSetup
{
    /// <summary>提权子进程的开关：带上它就只装驱动、不启动主程序。</summary>
    public const string InstallFlag = "--install-pawnio";

    private const string ServiceName = "PawnIO";
    private const string HardwareId = @"Root\PawnIO";
    private const string LibName = "PawnIOLib.dll";

    private const string DownloadUrl =
        "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";

    /// <summary>
    /// 驱动是否已经可用。
    ///
    /// 判据三条（缺一不可）：**`Root\PawnIO` 设备节点在**、服务在或官方目录里有
    /// PawnIOLib.dll。
    ///
    /// ⚠️ 必须先看设备节点：服务在、INF 在库、但那个 PnP 设备被卸掉时（设备管理器里
    ///    "卸载设备"、驱动升级中断），每次 open 都是 `0x80070002`，
    ///    而 StartService 救不了 —— 没有设备对象可起。这种情况只有重装驱动能修，
    ///    所以这里必须当成"没装好"，不能因为服务在就跳过。
    ///
    /// ⚠️ 绝不能把绿色版包里的 `PawnIO\PawnIOLib.dll` 当证据 —— 那个文件每个包都带
    ///    （主程序要从它加载），拿它判"已装"会让驱动永远装不上，而读数一直空着。
    /// </summary>
    public static bool IsInstalled()
    {
        if (DeviceNodeExists() == false)
        {
            Log.Info("PawnIO：没有 Root\\PawnIO 设备节点，按未装处理（会重建）");
            return false;
        }

        try
        {
            using var sc = new ServiceController(ServiceName);
            _ = sc.Status;              // 不存在会抛 InvalidOperationException
            return true;
        }
        catch { /* 继续看官方目录 */ }

        foreach (var dir in new[]
                 {
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO"),
                     Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "PawnIO"),
                 })
        {
            try { if (File.Exists(Path.Combine(dir, LibName))) return true; }
            catch { /* 目录不可访问就当没有 */ }
        }
        return false;
    }

    /// <summary>
    /// `Root\PawnIO` 这个 PnP 设备实例在不在（注册表 Enum 下有子键）。
    /// `null` = 读不出来（权限/异常），此时不下结论、退回按服务判断。
    /// </summary>
    private static bool? DeviceNodeExists()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Enum\ROOT\PAWNIO");
            return k is not null && k.SubKeyCount > 0;
        }
        catch { return null; }
    }

    private static string[] ProbeDirs()
    {
        var list = new System.Collections.Generic.List<string>();
        var layout = AppLayout.Detect();
        list.Add(Path.Combine(layout.RootDir, "PawnIO"));
        list.Add(Path.Combine(layout.AppDir, "PawnIO"));
        list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO"));
        list.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "PawnIO"));
        return list.ToArray();
    }

    /// <summary>
    /// 启动主程序之前调一次。返回 true = 驱动可用（或本来就可用）。
    /// **不抛异常**：装不上只是少几项读数，绝不能因此拦住启动。
    /// </summary>
    public static bool EnsureInstalled()
    {
        if (IsInstalled())
        {
            Log.Info("PawnIO：已安装");
            return true;
        }

        Log.Info("PawnIO：未安装，开始补装（绿色版首次运行）");

        // 已提权（比如用户自己用管理员开的）：直接装
        if (IsElevated()) return DoInstall();

        // 未提权：把自己以管理员身份重新拉起一次，只做安装这一段
        try
        {
            var exe = Process.GetCurrentProcess().MainModule?.FileName
                      ?? System.Reflection.Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                Log.Error("PawnIO：拿不到引导器自身路径，跳过安装");
                return false;
            }

            var psi = new ProcessStartInfo(exe, InstallFlag)
            {
                UseShellExecute = true,
                Verb = "runas",                 // runas 只有 ShellExecute 认
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            };
            Log.Info("PawnIO：请求提权安装（会弹一次 UAC）");
            using var p = Process.Start(psi);
            if (p is null) { Log.Error("PawnIO：提权进程没起来"); return false; }
            p.WaitForExit(120_000);

            var ok = IsInstalled();
            Log.Info("PawnIO：提权安装结束，驱动" + (ok ? "已就绪" : "仍不可用"));
            return ok;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED：用户在 UAC 上点了「否」—— 这是他的选择，照常启动
            Log.Info("PawnIO：用户取消了 UAC，跳过安装");
            return false;
        }
        catch (Exception e)
        {
            Log.Error("PawnIO：提权安装异常：" + e.Message);
            return false;
        }
    }

    /// <summary>`--install-pawnio` 的入口：只装驱动，返回进程退出码。</summary>
    public static int ElevatedMain()
    {
        Log.Info("PawnIO：提权安装进程启动（管理员=" + IsElevated() + "）");
        var ok = DoInstall();
        Log.Info("PawnIO：安装" + (ok ? "成功" : "失败"));
        return ok ? 0 : 1;
    }

    // ---------------------------------------------------------------- 安装

    private static bool DoInstall()
    {
        try
        {
            if (IsInstalled()) return true;
            return InstallCore();
        }
        catch (Exception e)
        {
            // 提权子进程里抛异常会变成"未处理异常"退出码，父进程看到的就是一个莫名其妙的失败码；
            // 这里兜住，让它安静地回 false（父进程据此照常启动主程序）。
            Log.Error("PawnIO：安装流程异常：" + e.Message);
            return false;
        }
    }

    private static bool InstallCore()
    {
        // 1) 本地驱动包（首选）
        if (FindDriverPack() is { } pack)
        {
            Log.Info("PawnIO：使用本地驱动包 " + pack);
            if (InstallFromPack(pack)) return true;
            Log.Error("PawnIO：本地驱动包安装失败，改试下载官方安装包");
        }
        else
        {
            Log.Info("PawnIO：包里没有驱动文件，改试下载");
        }

        // 2) 下载官方安装包（兜底：会弹它自己的界面）
        return DownloadAndRun();
    }

    /// <summary>找 `PawnIO\pawnio.inf` 所在目录（绿色版根或 app\ 下）。</summary>
    private static string? FindDriverPack()
    {
        foreach (var dir in ProbeDirs())
        {
            try
            {
                if (File.Exists(Path.Combine(dir, "pawnio.inf"))
                    && File.Exists(Path.Combine(dir, "PawnIO.sys")))
                    return dir;
            }
            catch { /* 忽略不可访问目录 */ }
        }
        return null;
    }

    /// <summary>
    /// 用 Windows 自己的驱动安装接口注册：`SetupCopyOEMInf` 收进 DriverStore，
    /// `UpdateDriverForPlugAndPlayDevices` 为 `Root\PawnIO` 建设备节点并装驱动。
    /// （与安装器 `PawnIoInstall` 同一套做法，那边是 net48 的安装器、这里是引导器。）
    /// </summary>
    private static bool InstallFromPack(string packDir)
    {
        string temp = Path.Combine(Path.GetTempPath(), "qcontrol-pawnio-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            foreach (var name in new[] { "pawnio.inf", "PawnIO.sys", "PawnIO.cat" })
            {
                var src = Path.Combine(packDir, name);
                if (File.Exists(src)) File.Copy(src, Path.Combine(temp, name), overwrite: true);
            }

            string inf = Path.Combine(temp, "pawnio.inf");
            SetupCopyOEMInf(inf, null, SpostPath, 0, null, 0, out _, out _);
            // 收编失败也可能是"已经在库里"（ERROR_FILE_EXISTS），继续往下试

            if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, HardwareId, inf,
                                                   InstallFlagForce, out var reboot))
            {
                int err = Marshal.GetLastWin32Error();
                Log.Error($"PawnIO：装驱动失败 err={err}（{new Win32Exception(err).Message}）");
                return false;
            }

            if (reboot) Log.Info("PawnIO：驱动已安装，需要重启才生效");
            StartService();
            return true;
        }
        catch (Exception e)
        {
            Log.Error("PawnIO：本地安装异常：" + e.Message);
            return false;
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* 临时目录无所谓 */ }
        }
    }

    /// <summary>
    /// 下载官方安装包并运行它。**这是唯一带交互的路径**（它没有静默开关，会弹自己的窗口），
    /// 所以只在前一条路走不通时用。
    /// </summary>
    private static bool DownloadAndRun()
    {
        string exe = Path.Combine(Path.GetTempPath(),
            "qcontrol-pawnio-setup-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            Log.Info("PawnIO：下载 " + DownloadUrl);
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "QControl.Boot/1.0 (+https://github.com/czyj1145/Q-Control)");
                wc.DownloadFile(DownloadUrl, exe);
            }

            var len = new FileInfo(exe).Length;
            Log.Info($"PawnIO：下载完成 {len / 1024} KB → {exe}");
            if (len < 500 * 1024)        // 完整包约 3.2 MB；太小多半是错误页
            {
                Log.Error("PawnIO：下载到的文件太小，判定失败");
                return false;
            }

            using var p = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            if (p is null) return false;
            // 等它自己装完（用户点几下）；给 10 分钟够宽了
            p.WaitForExit(600_000);

            var ok = IsInstalled();
            Log.Info("PawnIO：官方安装包退出，驱动" + (ok ? "已就绪" : "仍不可用"));
            return ok;
        }
        catch (Exception e)
        {
            Log.Error("PawnIO：下载/运行官方安装包失败：" + e.Message);
            return false;
        }
        finally
        {
            try { if (File.Exists(exe)) File.Delete(exe); } catch { /* 删不掉留着 */ }
        }
    }

    private static void StartService()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status != ServiceControllerStatus.Running) sc.Start();
            Log.Info("PawnIO：服务已启动");
        }
        catch (Exception e)
        {
            // 服务是 DEMAND_START：没启动也不致命，主程序打开设备时系统会自己起
            Log.Info("PawnIO：启动服务失败（" + e.Message + "），交给按需启动");
        }
    }

    private static bool IsElevated()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // ---------------------------------------------------------------- P/Invoke

    private const int SpostPath = 1;
    private const int InstallFlagForce = 0x00000001;

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupCopyOEMInf(
        string sourceInfFileName,
        string? oemSourceMediaLocation,
        int oemSourceMediaType,
        int copyStyle,
        StringBuilder? destinationInfFileName,
        int destinationInfFileNameSize,
        out int requiredSize,
        out IntPtr destinationInfFileNameComponent);

    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateDriverForPlugAndPlayDevices(
        IntPtr hwndParent,
        string hardwareId,
        string fullInfPath,
        int installFlags,
        [MarshalAs(UnmanagedType.Bool)] out bool rebootRequired);
}
