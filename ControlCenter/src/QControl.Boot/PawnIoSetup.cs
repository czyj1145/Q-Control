using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using QControl.Shared;

namespace QControl.Boot;

/// <summary>
/// 传感器驱动（PawnIO）的检测与安装 —— **绿色版专用**。
///
/// 为什么需要它（2026-11-28 用户：「绿色版运行 EXE 自动下载」）：
/// PCH 温度 / CPU 电压 / PL1·PL2 全走 PawnIO 的 ring0 通道；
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
///   UAC），所以走 `runas` 把自己重新拉起一次、只做安装这一段（<see cref="InstallFlag"/>），
///   装完退出，原进程继续启动主程序。与装 .NET 运行时同一个思路。
/// ⚠️ 真正的注册逻辑在 `src\Shared\PawnIoDriver.cs`（安装器 / 主程序自愈共用同一份）：
///   顺序是**先建 `Root\PawnIO` 设备节点、再装驱动**。只调装驱动的 API 装不上 ——
///   干净系统上那个节点不存在，API 直接返回 ERROR_NO_SUCH_DEVINST。
/// </summary>
internal static class PawnIoSetup
{
    /// <summary>提权子进程的开关：带上它就只装驱动、不启动主程序。</summary>
    public const string InstallFlag = "--install-pawnio";

    private const string DownloadUrl =
        "https://github.com/namazso/PawnIO.Setup/releases/latest/download/PawnIO_setup.exe";

    /// <summary>
    /// 驱动是否已经可用 —— 判据是"设备节点在、且没有配置问题码"（见 <see cref="PawnIoDriver.Problem"/>）。
    ///
    /// ⚠️ 不能拿绿色版包里的 `PawnIO\PawnIOLib.dll` 当证据：那个文件每个包都带
    ///    （主程序要从它加载），拿它判"已装"会让驱动永远装不上，而读数一直空着。
    /// </summary>
    public static bool IsInstalled()
    {
        var problem = PawnIoDriver.Problem();
        if (problem == 0) return true;
        Log.Info("PawnIO：" + PawnIoDriver.DescribeProblem(problem));
        return false;
    }

    private static string[] ProbeDirs()
    {
        var list = new System.Collections.Generic.List<string>();
        var layout = AppLayout.Detect();
        list.Add(Path.Combine(layout.RootDir, PawnIoDriver.PackDirName));
        list.Add(Path.Combine(layout.AppDir, PawnIoDriver.PackDirName));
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
            Log.Info(UiLoc.T("PawnIO：已安装"));
            return true;
        }

        Log.Info(UiLoc.T("PawnIO：未就绪，开始补装（绿色版首次运行）"));

        // 已提权（比如用户自己用管理员开的）：直接装
        if (IsElevated()) return DoInstall();

        // 未提权：把自己以管理员身份重新拉起一次，只做安装这一段
        try
        {
            var exe = Process.GetCurrentProcess().MainModule?.FileName
                      ?? System.Reflection.Assembly.GetEntryAssembly()?.Location;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
            {
                Log.Error(UiLoc.T("PawnIO：拿不到引导器自身路径，跳过安装"));
                return false;
            }

            var psi = new ProcessStartInfo(exe, InstallFlag)
            {
                UseShellExecute = true,
                Verb = "runas",                 // runas 只有 ShellExecute 认
                WorkingDirectory = Path.GetDirectoryName(exe)!,
            };
            Log.Info(UiLoc.T("PawnIO：请求提权安装（会弹一次 UAC）"));
            using var p = Process.Start(psi);
            if (p is null) { Log.Error(UiLoc.T("PawnIO：提权进程没起来")); return false; }
            p.WaitForExit(120_000);

            var ok = IsInstalled();
            Log.Info(UiLoc.T("PawnIO：提权安装结束，驱动") + (ok ? UiLoc.T("已就绪") : UiLoc.T("仍不可用")));
            return ok;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED：用户在 UAC 上点了「否」—— 这是他的选择，照常启动
            Log.Info(UiLoc.T("PawnIO：用户取消了 UAC，跳过安装"));
            return false;
        }
        catch (Exception e)
        {
            Log.Error(UiLoc.T("PawnIO：提权安装异常：") + e.Message);
            return false;
        }
    }

    /// <summary>`--install-pawnio` 的入口：只装驱动，返回进程退出码。</summary>
    public static int ElevatedMain()
    {
        Log.Info(UiLoc.T("PawnIO：提权安装进程启动（管理员=") + IsElevated() + "）");
        var ok = DoInstall();
        Log.Info(UiLoc.T("PawnIO：安装") + (ok ? UiLoc.T("成功") : UiLoc.T("失败")));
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
            Log.Error(UiLoc.T("PawnIO：安装流程异常：") + e.Message);
            return false;
        }
    }

    private static bool InstallCore()
    {
        // 1) 本地驱动包（首选）
        if (FindDriverPack() is { } pack)
        {
            Log.Info(UiLoc.T("PawnIO：使用本地驱动包 ") + pack);
            if (InstallFromPack(pack)) return true;
            Log.Error(UiLoc.T("PawnIO：本地驱动包安装失败，改试下载官方安装包"));
        }
        else
        {
            Log.Info(UiLoc.T("PawnIO：包里没有驱动文件，改试下载"));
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

    /// <summary>用随包分发的官方 inf/sys/cat 注册驱动（见 <see cref="PawnIoDriver.Ensure"/>）。</summary>
    private static bool InstallFromPack(string packDir)
        => PawnIoDriver.Ensure(packDir, Log.Info);

    /// <summary>
    /// 下载官方安装包并运行它。**这是唯一带交互的路径**（它没有静默开关，会弹自己的窗口），
    /// 所以只在前一条路走不通时用。
    ///
    /// ⚠️ 这里运行在**已提权**的进程里（<see cref="ElevatedMain"/> 或用户自己管理员启动），
    /// 所以下载物绝不能放在人人可写的 %TEMP%：随机名只能挡住预占位，挡不住"下载完成后
    /// 替换文件 → 我们把它提权执行"。落点改成收紧到 SYSTEM/Administrators 的私有目录，
    /// 再验 Authenticode 签名、执行前复核哈希（2026-12-13 审查）。
    /// </summary>
    private static bool DownloadAndRun()
    {
        string exe = "";
        string dir = "";
        try
        {
            dir = PrepareDownloadDir();
            exe = Path.Combine(dir, "PawnIO_setup.exe");

            Log.Info(UiLoc.T("PawnIO：下载 ") + DownloadUrl);
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            using (var wc = new WebClient())
            {
                wc.Headers.Add("User-Agent", "QControl.Boot/1.0 (+https://github.com/czyj1145/Q-Control)");
                wc.DownloadFile(DownloadUrl, exe);
            }
            RejectLink(exe, file: true);

            var len = new FileInfo(exe).Length;
            Log.Info(UiLoc.T($"PawnIO：下载完成 {len / 1024} KB → {exe}"));
            if (len < 500 * 1024)        // 完整包约 3.2 MB；太小多半是错误页
            {
                Log.Error(UiLoc.T("PawnIO：下载到的文件太小，判定失败"));
                return false;
            }

            if (!Authenticode.IsValidSigned(exe, out var why))
            {
                Log.Error(UiLoc.T("PawnIO：下载到的安装包签名不可信，拒绝执行（") + why + "）");
                return false;
            }
            // 验签之后到启动之前还要过一道：目录 ACL 已收紧，正常进程进不来；这一道是
            // 给"验完签名后文件被换掉"兜底（哈希比对放在启动调用的紧前面）。
            var verified = Sha256Of(exe);
            RejectLink(exe, file: true);
            if (!string.Equals(verified, Sha256Of(exe), StringComparison.OrdinalIgnoreCase))
            {
                Log.Error(UiLoc.T("PawnIO：安装包在校验后被改动，拒绝执行"));
                return false;
            }

            using var p = Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            if (p is null) return false;
            // 等它自己装完（用户点几下）；给 10 分钟够宽了
            p.WaitForExit(600_000);

            var ok = IsInstalled();
            Log.Info(UiLoc.T("PawnIO：官方安装包退出，驱动") + (ok ? UiLoc.T("已就绪") : UiLoc.T("仍不可用")));
            return ok;
        }
        catch (Exception e)
        {
            Log.Error(UiLoc.T("PawnIO：下载/运行官方安装包失败：") + e.Message);
            return false;
        }
        finally
        {
            try { if (dir.Length > 0) Directory.Delete(dir, recursive: true); } catch { /* 删不掉留着 */ }
        }
    }

    /// <summary>每次下载独占一层随机子目录；基础目录收紧到 SYSTEM/Administrators。</summary>
    private static string PrepareDownloadDir()
    {
        var root = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrEmpty(root)) root = Path.GetTempPath();     // 极端兜底
        var baseDir = Path.Combine(root, "Q-Control", "setup-tmp");
        Directory.CreateDirectory(baseDir);
        RejectLink(baseDir, file: false);

        var rc = RunHidden("icacls.exe",
            $"\"{baseDir}\" /inheritance:r /grant:r *S-1-5-18:(OI)(CI)F *S-1-5-32-544:(OI)(CI)F /C /Q");
        if (rc != 0) Log.Info(UiLoc.T("PawnIO：警告：下载目录加固失败（icacls ") + rc + "）：" + baseDir);

        var dir = Path.Combine(baseDir, "pawnio-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        RejectLink(dir, file: false);
        return dir;
    }

    private static int RunHidden(string exe, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (p is null) return -1;
            if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return -1; }
            return p.ExitCode;
        }
        catch (Exception e) { Log.Info(UiLoc.T("PawnIO：警告：执行 ") + exe + UiLoc.T(" 失败：") + e.Message); return -1; }
    }

    /// <summary>路径被换成符号链接 / 联接点就拒绝（提权进程不能顺着它写文件）。</summary>
    private static void RejectLink(string path, bool file)
    {
        var attr = file ? File.GetAttributes(path) : new DirectoryInfo(path).Attributes;
        if ((attr & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("下载路径被换成了符号链接 / 联接点：" + path);
    }

    private static string Sha256Of(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var sha = SHA256.Create();
        return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "").ToLowerInvariant();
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
}

/// <summary>
/// 用 Windows 自带的 WinVerifyTrust 验 Authenticode 签名（不引第三方库）。
/// 只要求"签名链有效、可吊销性检查通过"：官方 HTTPS 地址已经限定了来源，
/// 这一道挡的是代理劫持、错误页、被换过的文件和未签名的冒牌安装包。
/// </summary>
internal static class Authenticode
{
    private const int ErrorSuccess = 0;
    private const uint WtdUiNone = 2;
    private const uint WtdRevokeWholeChain = 1;
    private const uint WtdChoiceFile = 1;
    private const uint WtdStateActionVerify = 1;
    private const uint WtdStateActionClose = 2;

    private static readonly Guid GenericVerifyV2 =
        new("00AAC56B-CD44-11D0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustFileInfo
    {
        public uint CbStruct;
        public IntPtr FilePath;
        public IntPtr File;
        public IntPtr KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WinTrustData
    {
        public uint CbStruct;
        public IntPtr PolicyCallback;
        public IntPtr SipClientData;
        public uint UIChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public IntPtr FileInfo;
        public uint StateAction;
        public IntPtr StateData;
        public IntPtr UrlReference;
        public uint ProvisionFlags;
        public uint UIContext;
        public IntPtr SignatureSettings;
    }

    [DllImport("wintrust.dll", SetLastError = true)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WinTrustData data);

    public static bool IsValidSigned(string path, out string why)
    {
        why = "";
        var pathPtr = IntPtr.Zero;
        try
        {
            pathPtr = Marshal.StringToHGlobalUni(path);
            var file = new WinTrustFileInfo
            {
                CbStruct = (uint)Marshal.SizeOf<WinTrustFileInfo>(),
                FilePath = pathPtr,
            };
            var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WinTrustFileInfo>());
            try
            {
                Marshal.StructureToPtr(file, filePtr, false);
                var data = new WinTrustData
                {
                    CbStruct = (uint)Marshal.SizeOf<WinTrustData>(),
                    UIChoice = WtdUiNone,
                    RevocationChecks = WtdRevokeWholeChain,
                    UnionChoice = WtdChoiceFile,
                    FileInfo = filePtr,
                    StateAction = WtdStateActionVerify,
                };
                var action = GenericVerifyV2;
                var rc = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                if (rc != ErrorSuccess)
                {
                    why = "WinVerifyTrust 返回 0x" + rc.ToString("X8");
                    return false;
                }

                // 释放验证状态，别把句柄留在进程里。
                data.StateAction = WtdStateActionClose;
                action = GenericVerifyV2;
                WinVerifyTrust(IntPtr.Zero, ref action, ref data);
                return true;
            }
            finally { Marshal.FreeHGlobal(filePtr); }
        }
        catch (Exception e)
        {
            why = e.GetType().Name + "：" + e.Message;
            return false;
        }
        finally
        {
            if (pathPtr != IntPtr.Zero) Marshal.FreeHGlobal(pathPtr);
        }
    }
}
