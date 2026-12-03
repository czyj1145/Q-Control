using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using System.Text;

namespace QControl.Setup;

/// <summary>
/// 安装 PawnIO 驱动（PCH 温度 / CPU 电压 / PL1·PL2 的唯一来源）。
///
/// **为什么由我们来装**（2026-11-28 用户定）：控制中心已经不再依赖 HWiNFO，
/// 读数全靠这台机器上的 PawnIO 驱动；让用户"自己去找 pawnio.eu 下载安装"
/// 等于把核心功能挂在一次额外操作上。安装器本来就是管理员、本来就在装东西 ——
/// 顺手把它装上，用户全程无感。
///
/// **为什么不用官方 setup.exe 静默跑**：那个安装器是作者自写的小程序，
/// 没有任何静默开关（2.2.0 实测），只能走 GUI。所以这里用 Windows 自己的驱动安装
/// 接口：`SetupCopyOEMInf` 把官方 `.inf/.sys/.cat` 收进 DriverStore，
/// `UpdateDriverForPlugAndPlayDevices` 为 `Root\PawnIO` 创建设备节点并装驱动。
/// 三个文件是官方 2.2.0 的原件（未改一个字节，签名有效）。
///
/// ⚠️ **许可**：PawnIO 本体 GPL-2.0（模块 LGPL-2.1-or-later），
///    见仓库 `third_party/pawnio/COPYING`，两份许可随安装包一起放在
///    `&lt;安装目录&gt;\PawnIO\` 下。我们只分发未修改的原件。
/// ⚠️ 装不上**不算安装失败**：没有它只是少几项读数（界面整行隐藏），
///    其余功能（EC 写入、风扇、显卡、SMART）一概不受影响。
/// </summary>
internal static class PawnIoInstall
{
    /// <summary>官方安装器的默认位置：它在了就说明这台机器已经装过，别重复装。</summary>
    private static readonly string[] ProbeDirs =
    [
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO"),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "PawnIO"),
    ];

    private const string LibName = "PawnIOLib.dll";
    private const string ServiceName = "PawnIO";
    private const string HardwareId = @"Root\PawnIO";

    /// <summary>
    /// 确保驱动可用，并把 `PawnIOLib.dll` 放到安装目录的 `PawnIO\` 下
    /// （主程序优先从那里加载，不再依赖官方安装器的目录）。
    /// 返回 (是否就绪, 人话说明)；不抛异常。
    /// </summary>
    public static (bool Ok, string Detail) Ensure(string installDir)
    {
        // 1) 先把库拷到程序目录：这一步不影响驱动，先做完
        string libDst = Path.Combine(installDir, "PawnIO", LibName);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(libDst)!);
            ExtractResource("PawnIOLib.dll", libDst);
        }
        catch (Exception e)
        {
            Log.Warn("PawnIO：释放 " + LibName + " 失败（" + e.Message + "）");
        }

        // 2) 驱动已经在（用户自己装过 / 上一版我们装过）⇒ 只把服务拉起来
        if (FindInstalledLib() is { } installed)
        {
            Log.Info("PawnIO 已安装：" + installed);
            TryStartService();
            return (true, "已安装");
        }

        // 3) 真装一次
        string temp = Path.Combine(Path.GetTempPath(), "qcontrol-pawnio-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temp);
            string inf = Path.Combine(temp, "pawnio.inf");
            ExtractResource("pawnio.inf", inf);
            ExtractResource("PawnIO.sys", Path.Combine(temp, "PawnIO.sys"));
            ExtractResource("PawnIO.cat", Path.Combine(temp, "PawnIO.cat"));

            if (!SetupCopyOEMInf(inf, null, SpostPath, 0,
                                 null, 0, out _, out _))
            {
                int err = Marshal.GetLastWin32Error();
                // ERROR_FILE_EXISTS(183) / SPAPI_E_* ：驱动包已在库里也算可用
                Log.Warn($"PawnIO：收编驱动包失败 err={err}（{new Win32Exception(err).Message}）");
            }

            bool reboot;
            if (!UpdateDriverForPlugAndPlayDevices(IntPtr.Zero, HardwareId, inf,
                                                   InstallFlagForce, out reboot))
            {
                int err = Marshal.GetLastWin32Error();
                string msg = new Win32Exception(err).Message;
                Log.Warn($"PawnIO：为 {HardwareId} 安装驱动失败 err={err}（{msg}）");
                return (false, "驱动安装失败：" + msg);
            }

            TryStartService();
            Log.Info("PawnIO 驱动已安装" + (reboot ? "（需要重启才生效）" : ""));
            return (true, reboot ? "已安装（重启后生效）" : "已安装");
        }
        catch (Exception e)
        {
            Log.Warn("PawnIO：安装异常（" + e.Message + "）");
            return (false, "安装异常：" + e.Message);
        }
        finally
        {
            try { Directory.Delete(temp, recursive: true); } catch { /* 临时目录删不掉无所谓 */ }
        }
    }

    // ---------------------------------------------------------------- 内部

    /// <summary>已安装的 `PawnIOLib.dll` 路径；没有返回 null。</summary>
    private static string? FindInstalledLib()
    {
        // ⚠️ 先看设备节点：服务在、INF 在库、但 Root\PawnIO 被卸掉时，每次 open 都是
        // 0x80070002，StartService 救不了（没有设备对象可起）。这种机器只有重装能修，
        // 所以必须在 dll / 服务两个判据**之前**把它判成"没装好"。
        if (DeviceNodeExists() == false)
        {
            Log.Info("PawnIO：没有 Root\\PawnIO 设备节点，按未装处理（本次会重建）");
            return null;
        }

        foreach (var dir in ProbeDirs)
        {
            var p = Path.Combine(dir, LibName);
            if (File.Exists(p)) return p;
        }

        // 官方目录没了但驱动还在（用户清过 Program Files）：认服务
        try
        {
            using var sc = new ServiceController(ServiceName);
            _ = sc.Status;      // 读一次状态，不存在会抛
            return "(服务 PawnIO 已存在)";
        }
        catch
        {
            return null;
        }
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

    private static void TryStartService()
    {
        try
        {
            using var sc = new ServiceController(ServiceName);
            if (sc.Status == ServiceControllerStatus.Running) return;
            sc.Start();
            sc.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(10));
            Log.Info("PawnIO 服务已启动");
        }
        catch (Exception e)
        {
            // 服务是 DEMAND_START：没启动也不致命，主程序打开设备时系统会自己起
            Log.Warn("PawnIO：启动服务失败（" + e.Message + "）");
        }
    }

    /// <summary>把嵌入的二进制释放到指定路径（存在也覆盖：升级时要换新版）。</summary>
    private static void ExtractResource(string name, string dst)
    {
        var asm = Assembly.GetExecutingAssembly();
        string res = "QControl.Setup.pawnio." + name;
        using var s = asm.GetManifestResourceStream(res)
                      ?? throw new InvalidOperationException("安装包缺少 " + res);
        using var f = File.Create(dst);
        s.CopyTo(f);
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
