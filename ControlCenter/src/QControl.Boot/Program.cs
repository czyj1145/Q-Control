using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using QControl.Shared;

namespace QControl.Boot;

/// <summary>
/// 绿色版入口。三种走法：
///
///   ① **运行时已就绪**（绝大多数情况）：什么都不显示，直接把控制权交给主程序。
///      引导器在这一步必须是"看不见的"—— 多一个窗口就是多一次劝退。
///   ② **缺运行时**：弹一个小窗口，讲清楚缺什么、需要多大、装到哪，
///      给「自动下载并安装」和「打开官网下载页」两条路（见 Ui\BootWindow）。
///   ③ **主程序不在旁边**：弹一句人话（半拷贝状态，无处可修）。
///
/// 命令行开关（都以 `--boot-` 打头，避免和主程序的开关撞车；其余参数原样透传）：
///   --boot-selftest            自检：把目录/运行时探测结果写一份日志，不启动主程序
///   --boot-simulate-missing    假装没装运行时（验证提示窗口用，不真装）
///   --boot-ui-shot=&lt;前缀&gt;     把提示窗口的三种状态各渲一张 PNG（开发用）
/// </summary>
internal static class Program
{
    public static string ProductName => UiLoc.T("Q-Control 控制中心");

    private const int ExitOk = 0;
    private const int ExitFailed = 1;

    [STAThread]
    private static int Main(string[] argv)
    {
        UiLoc.ConfigureFromSystem();
        var logPath = Log.Init();
        Log.Reset();
        Log.Info(UiLoc.T("QControl.Boot 启动 · 参数：") + string.Join(" ", argv));
        Log.Info(UiLoc.T("日志：") + logPath);

        // 提权子进程：只装传感器驱动（见 PawnIoSetup），装完就退，不启动主程序。
        // 必须放在最前面 —— 它带着同一个 exe 的参数跑起来，任何别的分支都不该碰它。
        if (argv.Contains(PawnIoSetup.InstallFlag)) return PawnIoSetup.ElevatedMain();

        var args = new List<string>(argv);
        var selftest = TakeFlag(args, "--boot-selftest");
        var simulateMissing = TakeFlag(args, "--boot-simulate-missing");
        var shotPrefix = TakeValue(args, "--boot-ui-shot");

        var layout = AppLayout.Detect();
        var installed = RuntimeInstaller.InstalledVersion();

        Log.Info(UiLoc.T($"绿色版根：{layout.RootDir}"));
        Log.Info(UiLoc.T($"主程序目录：{layout.AppDir}（主程序：{layout.MainExe ?? "未找到"}）"));
        Log.Info(UiLoc.T("运行时：") + (installed ?? UiLoc.T("未安装")));

        if (selftest) return SelfTest(layout, installed);

        // 截图模式只渲染窗口，不检测、不启动（和安装器的 /ui-shot 一个思路：
        // 版式问题只能靠看图发现）
        if (shotPrefix is not null) return Shot(layout, args, shotPrefix);

        if (installed is not null && !simulateMissing)
        {
            // 传感器驱动（PawnIO）：绿色版没有安装器，缺了就趁这次启动补上
            // （一次性；之后每次只花一次服务查询）。装不上**不影响启动** ——
            // 只是 PCH 温度 / CPU 电压 / PL1·PL2 的整行会隐藏，其余照常。
            TryEnsurePawnIo();

            // 普通双击（无参数）走观察式拉起：确认主程序真的起来（写出运行日志），
            // 运行时残缺导致 apphost 秒退时给"一键修复"。带参数的调用（--cli / 自检脚本）
            // 有自己的退出语义，维持原来的点着火就走。
            var passthrough = args.Count > 0;
            if (passthrough)
            {
                if (Launcher.TryLaunch(layout, args, out var error)) return ExitOk;
                // 运行时没问题、主程序却在别的路上失败了（半拷贝、被杀软删掉……）：
                // 这时候弹一句比"双击没反应"强得多，但也仅此而已 —— 没有可自动修复的东西。
                Log.Error(error);
                MessageBox.Show(error, ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
                return ExitFailed;
            }

            if (Launcher.TryLaunchWatched(layout, out var watchError)) return ExitOk;
            Log.Error(watchError);
            return OfferRuntimeRepairOrBail(layout, watchError);
        }

        var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
        var window = new Ui.BootWindow(layout, args, installed);
        app.Run(window);
        return window.ExitCode;
    }

    /// <summary>
    /// 观察式拉起失败后的"一键修复"（2027-01）：问用户要不要重装运行时。
    /// apphost 秒退且零日志基本就是运行时类故障（残缺 / 被带偏），修运行时有用；
    /// 其他情况（文件被杀软删了）修了也没用，但问一次的成本只是两次 UAC。
    /// </summary>
    /// <returns>引导器的退出码。</returns>
    private static int OfferRuntimeRepairOrBail(AppLayout layout, string watchError)
    {
        var text = UiLoc.T("控制中心没有启动成功。\n\n") + watchError + "\n\n"
                 + UiLoc.T("可能是 .NET 桌面运行时损坏。要自动修复吗？\n")
                 + UiLoc.T("修复会重新安装运行时（可能下载约 57 MB，需要两次管理员授权与 1~3 分钟，期间窗口可能没有反应）。");
        if (MessageBox.Show(text, ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning)
            != MessageBoxResult.Yes)
        {
            Log.Info(UiLoc.T("用户选择不修复。可手动安装运行时：") + RuntimeInstaller.DownloadPageUrl);
            MessageBox.Show(
                UiLoc.T("可以手动下载安装运行时后再双击一次：\n") + RuntimeInstaller.DownloadPageUrl,
                ProductName, MessageBoxButton.OK, MessageBoxImage.Information);
            return ExitFailed;
        }

        Log.Info(UiLoc.T("已同意修复：开始重装 .NET 桌面运行时…"));
        try
        {
            RuntimeInstaller.ForceRepair(null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Error(UiLoc.T("运行时修复失败：") + ex.Message);
            MessageBox.Show(
                UiLoc.T("修复失败：") + ex.Message,
                ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return ExitFailed;
        }

        Log.Info(UiLoc.T("运行时修复完成，正在重新启动控制中心…"));
        if (Launcher.TryLaunchWatched(layout, out var again)) return ExitOk;

        Log.Error(UiLoc.T("运行时修复后仍未启动：") + again);
        MessageBox.Show(
            UiLoc.T("修复后仍未启动：") + again + "\n\n"
            + UiLoc.T("请重启系统后再试一次；仍不行请把日志发给我们：") + Log.LogPath,
            ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
        return ExitFailed;
    }

    // ---------------------------------------------------------------- 自检

    /// <summary>
    /// `--boot-selftest`：只验证"能不能认出这台机器的布局和运行时"，不启动主程序。
    /// 打包脚本用它证明 zip 里那套目录结构是对的（引导器找得到 app\ 里的主程序）。
    /// 返回 0 = 结构正常；1 = 找不到主程序。
    /// </summary>
    private static int SelfTest(AppLayout layout, string? installed)
    {
        string temp;
        try { temp = Path.GetTempPath(); }
        catch (Exception ex) { temp = UiLoc.T("<异常：") + ex.Message + ">"; }

        var lines = new List<string>
        {
            UiLoc.T($"{ProductName} · 绿色版引导器自检"),
            UiLoc.T($"时间        : {DateTime.Now:yyyy-MM-dd HH:mm:ss}"),
            UiLoc.T($"绿色版根    : {layout.RootDir}"),
            UiLoc.T($"主程序目录  : {layout.AppDir}"),
            UiLoc.T($"主程序      : {layout.MainExe ?? "(未找到)"}"),
            UiLoc.T($"运行时      : {installed ?? "未安装（自检不要求安装）"}"),
            // 这两个是"自动安装失败"的两大外因，自检里直接给结论，省得再翻注册表：
            // 半残留 = MSI 已登记但 %ProgramFiles%\dotnet 下的文件不见了（/install 会空转）
            UiLoc.T($"半残留      : {(DotnetDesktopRuntime.IsHalfInstalled(null) ? "是（安装时会先走 /repair）" : "否")}"),
            UiLoc.T($"挂起重启    : {(DotnetDesktopRuntime.RebootPending ? "是（建议先重启一次）" : "否")}"),
            UiLoc.T($"程序目录    : {AppDomain.CurrentDomain.BaseDirectory}"),
            UiLoc.T($"工作目录    : {SafeCurrentDirectory()}"),
            $"TEMP        : {temp}",
            $"日志        : {Log.LogPath}",
            UiLoc.T($"结果        : {(layout.Found ? "OK" : "FAILED：找不到主程序")}"),
        };

        // 报告写在日志旁边（exe 目录优先），不依赖 TEMP —— 这台机器上 TEMP 可不可写
        // 本身就是我们要排查的东西之一
        var written = Log.WriteSibling("boot-selftest.log", lines);
        if (written is null) Log.Error(UiLoc.T("自检报告写入失败（日志位置：") + Log.LogPath + "）");
        else Log.Info(UiLoc.T("自检结果写入 ") + written);

        return layout.Found ? ExitOk : ExitFailed;
    }

    /// <summary>
    /// 启动主程序前补装传感器驱动（PawnIO）。**任何异常都不许冒出来** ——
    /// 驱动只是几项读数的前提，装不上顶多是那几行隐藏，绝不能把用户挡在门外。
    /// 日志里留一行，事后能对上时间线。
    /// </summary>
    internal static void TryEnsurePawnIo()
    {
        try
        {
            if (PawnIoSetup.EnsureInstalled()) Log.Info(UiLoc.T("PawnIO：驱动就绪"));
            else Log.Info(UiLoc.T("PawnIO：未就绪（PCH 温度 / CPU 电压 / PL1·PL2 会整行隐藏）"));
        }
        catch (Exception e)
        {
            Log.Error(UiLoc.T("PawnIO：补装流程异常（忽略，继续启动）：") + e.Message);
        }
    }

    private static string SafeCurrentDirectory()
    {
        try { return Directory.GetCurrentDirectory(); }
        catch (Exception ex) { return UiLoc.T("<异常：") + ex.Message + ">"; }
    }

    // ---------------------------------------------------------------- 截图（开发用）

    private static int Shot(AppLayout layout, IReadOnlyList<string> args, string prefix)
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        Ui.BootWindow.RenderShots(layout, args, prefix);
        app.Shutdown();
        return ExitOk;
    }

    // ---------------------------------------------------------------- 参数

    private static bool TakeFlag(List<string> args, string name)
    {
        var hit = args.RemoveAll(a => a.Equals(name, StringComparison.OrdinalIgnoreCase)) > 0;
        if (hit) Log.Info(UiLoc.T("摘掉引导器开关：") + name);
        return hit;
    }

    private static string? TakeValue(List<string> args, string name)
    {
        var index = args.FindIndex(a => a.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
        if (index < 0) return null;

        var value = args[index].Substring(name.Length + 1);
        args.RemoveAt(index);
        Log.Info(UiLoc.T($"摘掉引导器开关：{name}={value}"));
        return string.IsNullOrWhiteSpace(value) ? Path.Combine(Path.GetTempPath(), "qcontrol-boot") : value;
    }
}
