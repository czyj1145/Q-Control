using System.Diagnostics;
using System.Threading;
using System.Windows;
using QControl.Shared;

namespace QControl.Setup;

/// <summary>
/// 入口。五个模式：
///
///   （无参）        向导安装
///   /uninstall      向导卸载
///   /silent         静默（配合 /uninstall 做静默卸载、配合 /dir= 做批量部署）
///   /extract=&lt;dir&gt; 只解包（便携版/排障）
///   /selftest       自检：在临时沙箱里把整套流程跑一遍，不碰真实系统
///
/// ⚠️ 安装/卸载必须管理员（清单里已写 requireAdministrator）。没提权时这里只报错
///    退出，绝不"尽量试试" —— 装一半比装失败更糟。
/// </summary>
internal static class Program
{
    private const int ExitOk = 0;
    private const int ExitFailed = 1;
    private const int ExitNotAdmin = 5;

    [STAThread]
    private static int Main(string[] argv)
    {
        UiLoc.ConfigureFromSystem();
        var options = SetupOptions.Parse(argv);
        var mirrorLog = options.Mode is SetupMode.Install or SetupMode.Uninstall && options.RootOverride is null;
        Log.Init(options.Mode == SetupMode.Install && !options.Silent ? "" : options.Mode.ToString().ToLowerInvariant(), mirrorLog);
        Log.Info(UiLoc.T($"{SetupOptions.ProductName} {SetupOptions.Version} · 模式={options.Mode} · 管理员={Admin.IsElevated()}"));

        // 这两行是"卸载删错目录 / 升级装出两套"的第一手证据：
        // 用户报障时先看它，就知道程序认为该动的是哪个目录、凭什么这么认为。
        if (options.Mode is SetupMode.Install or SetupMode.Uninstall)
            Log.Info(UiLoc.T($"安装目录：{options.InstallDir}（{options.InstallDirSource}）"));

        try
        {
            switch (options.Mode)
            {
                case SetupMode.SelfTest: return SelfTest.Run(options);
                case SetupMode.Extract: return Extract(options);
                case SetupMode.Shot: return Shot(options);
            }

            if (!Admin.IsElevated())
            {
                Log.Error(UiLoc.T("没有管理员权限，拒绝继续"));
                if (options.Silent && options.Mode == SetupMode.Install)
                    InstallStatus.Finish(false, UiLoc.T("安装失败"), UiLoc.T("没有管理员权限，无法安装"));
                if (!options.Silent) Complain(UiLoc.T("安装和卸载都需要管理员权限。\n请右键安装包，选择「以管理员身份运行」。"));
                return ExitNotAdmin;
            }

            if (options.Silent) return RunSilent(options);

            var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
            return app.Run(new Ui.SetupWindow(options));
        }
        catch (SetupException ex)
        {
            Log.Error(ex.Message);
            if (options.Silent && options.Mode == SetupMode.Install)
                InstallStatus.Finish(false, UiLoc.T("安装失败"), ex.Message);
            if (!options.Silent) Complain(ex.Message);
            return ExitFailed;
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            if (options.Silent && options.Mode == SetupMode.Install)
                InstallStatus.Finish(false, UiLoc.T("安装失败"), ex.Message);
            if (!options.Silent) Complain("安装程序出错：" + ex.Message + "\n\n详细信息见：" + Log.Path);
            return ExitFailed;
        }
    }

    // ---------------------------------------------------------------- 静默

    /// <summary>`/silent` 安装期间把进度写进交接状态文件，主程序界面据此显示真实步骤。</summary>
    private sealed class StatusProgress : IProgress<SetupProgress>
    {
        public void Report(SetupProgress value) => InstallStatus.Step(value.Percent, value.Text);
    }

    private static int RunSilent(SetupOptions options)
    {
        // 只有主程序点「安装」发起的那一次才有标记：批量部署走 /silent 时"装完拉起程序"
        // 是部署脚本的事，安装器不能自作主张多起一个进程（那样会变成两份实例）。
        var handoff = UpdateHandoff.ReadMarker();
        var previousVersion = Installer.ReadInstalledVersion(options);
        var installing = options.Mode == SetupMode.Install;
        if (installing)
            InstallStatus.Start(Process.GetCurrentProcess().Id, SetupOptions.Version, UiLoc.T("正在启动安装程序…"));
        var ok = false;
        string? error = null;
        string? warning = null;
        try
        {
            if (options.Mode == SetupMode.Uninstall)
            {
                // 静默卸载**默认保留**配置与日志：删用户数据必须是显式选择（向导里那个勾选框）。
                Installer.Uninstall(options, purgeData: false, progress: null, CancellationToken.None);
            }
            else
            {
                warning = Installer.Install(options, desktopShortcut: true, progress: new StatusProgress(), CancellationToken.None);
            }
            ok = true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            throw;                              // 外层照旧记日志 / 返回失败码
        }
        finally
        {
            // 先落结果再拉起：界面轮询要先看到“失败 + 原因”才能恢复按钮，不能等重启流程走完。
            if (installing)
                InstallStatus.Finish(ok,
                    ok ? (warning is null ? UiLoc.T("安装完成") : UiLoc.T("安装完成，但启动验证未通过"))
                       : UiLoc.T("安装失败"),
                    ok ? warning : error);
            // 失败也要把旧版拉回来：用户点完安装后程序已经退了，没人接手就是"软件没了"。
            if (handoff is not null && options.Mode == SetupMode.Install)
            {
                UpdateHandoff.WriteResult(ok, handoff.Version, error, previousVersion);
                UpdateHandoff.DeleteMarker();
                RestartAfterInstall(options, ok);
            }
        }
        return ok ? ExitOk : ExitFailed;
    }

    /// <summary>
    /// 静默装完（或失败后）把控制中心拉回来。优先走自启任务 —— 全机唯一入口，
    /// 由它决定提权级别和启动参数；任务不在就退回直接起安装目录里的 exe。
    ///
    /// ⚠️ 只有"现场一致"才允许拉起（2026-12-21）：覆盖安装中途失败时旧文件、版本登记、
    ///    快捷方式必须已经一起恢复；恢复没完成就拉起，等于把新旧混装的那份程序推到用户面前。
    ///    这里先再做一次挂起事务恢复，再确认有效入口确实存在，然后才启动。
    /// </summary>
    private static void RestartAfterInstall(SetupOptions options, bool installOk)
    {
        try
        {
            Installer.RecoverPending(options);
        }
        catch (Exception ex)
        {
            Log.Error(UiLoc.T("恢复未完成，暂不重启控制中心：") + ex.Message);
            return;
        }

        if (!Installer.EntryIsUsable(options))
        {
            Log.Error(UiLoc.T("恢复后启动入口仍不可用，暂不重启：") + options.InstallDir);
            return;
        }

        Log.Info(installOk ? UiLoc.T("安装成功，准备重新拉起控制中心")
                           : UiLoc.T("安装失败但旧版本已恢复，准备重新拉起控制中心"));
        var rc = Installer.RunHidden("schtasks.exe",
            $"/run /tn \"\\{SetupOptions.TaskName}\"", 10000);

        // 任务已经把程序拉起来时再直接起一次 = 两份实例抢端口、抢风扇。
        for (var i = 0; i < 12 && !AppAlreadyUp(); i++) Thread.Sleep(500);
        if (AppAlreadyUp())
        {
            Log.Info(rc == 0 ? UiLoc.T("已通过自启任务重新拉起控制中心") : UiLoc.T("控制中心已重新运行（任务调用未返回成功）"));
            return;
        }

        var exe = Path.Combine(options.InstallDir, SetupOptions.MainExe);
        if (!File.Exists(exe))
        {
            Log.Error(UiLoc.T("自动重启失败：安装目录里没有 ") + exe);
            return;
        }
        if (!StartApp(exe, options)) return;

        // 2027-01：拉起不等于起来。用户报障「安装成功后打不开（管理员也一样）」——
        // 运行时残缺时 apphost 一出来就死，这里原来直接返回，用户只看到双击没反应。
        // 等最多 10 秒看接口；没起来且主进程也没了 → 八成是运行时类故障，
        // 安装器本来就是管理员，给一键修复（卸残留登记 + 重装运行时）再拉一次。
        for (var i = 0; i < 20 && !AppAlreadyUp(); i++) Thread.Sleep(500);
        if (AppAlreadyUp()) return;
        if (Installer.MainInstanceAlive())
        {
            // 进程还在（可能被杀软拖得很慢）：别误伤，交回给用户自己判断
            Log.Warn(UiLoc.T("重启后 10 秒接口仍无响应，但主进程还在（可能被杀软拖慢），不再干预"));
            return;
        }
        OfferRuntimeRepair(exe, options);
    }

    /// <summary>直接拉起主程序（继承安装器的管理员令牌）。失败记日志返回 false。</summary>
    private static bool StartApp(string exe, SetupOptions options)
    {
        try
        {
            Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,        // 安装器已是管理员：继承令牌，不再弹 UAC
                CreateNoWindow = false,
                Arguments = "--tray --port " + SetupOptions.Port,
                WorkingDirectory = options.InstallDir,
            });
            Log.Info(UiLoc.T("已直接重新拉起控制中心：") + exe);
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(UiLoc.T("自动重启失败：") + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 重启失败 + 主进程已消失 → 弹窗问用户要不要一键修复运行时。
    ///
    /// 只在「进程没了」时才问：进程活着说明只是慢；接口没起来 + 进程也没了，
    /// 基本就是 apphost 阶段就死了（运行时残缺 / 被带偏），正是修运行时有用的场景。
    /// 安装器已是管理员，<see cref="DotnetRuntime.Repair"/> 的静默安装不再弹 UAC。
    /// </summary>
    private static void OfferRuntimeRepair(string exe, SetupOptions options)
    {
        var text = UiLoc.T("控制中心没有启动成功（进程已退出）。\n\n")
                 + UiLoc.T("可能是 .NET 桌面运行时损坏。要自动修复吗？\n")
                 + UiLoc.T("修复会重新安装运行时（可能下载约 57 MB，需要 1~3 分钟，期间窗口可能没有反应）。");
        Log.Warn(UiLoc.T("重启后控制中心没有起来，询问用户是否修复运行时"));
        if (MessageBox.Show(text, SetupOptions.ProductName, MessageBoxButton.YesNo, MessageBoxImage.Warning)
            != MessageBoxResult.Yes)
        {
            Log.Info(UiLoc.T("用户选择不修复。可手动安装运行时：") + DotnetRuntime.DownloadPageUrl);
            return;
        }

        try
        {
            DotnetRuntime.Repair(progress: null, 0, 100, CancellationToken.None);
        }
        catch (Exception ex)
        {
            Log.Error(UiLoc.T("运行时修复失败：") + ex.Message);
            MessageBox.Show(
                UiLoc.T("修复失败：") + ex.Message + "\n\n"
                + UiLoc.T("可以手动下载安装后再试：\n") + DotnetRuntime.DownloadPageUrl,
                SetupOptions.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (!StartApp(exe, options)) return;
        for (var i = 0; i < 20 && !AppAlreadyUp(); i++) Thread.Sleep(500);
        if (AppAlreadyUp())
        {
            Log.Info(UiLoc.T("运行时修复后控制中心启动成功"));
            return;
        }

        Log.Error(UiLoc.T("运行时修复后控制中心仍未启动"));
        MessageBox.Show(
            UiLoc.T("修复后控制中心仍未启动。请重启系统后再试一次；仍不行请把这份日志发给我们：\n") + Log.Path,
            SetupOptions.ProductName, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private static bool AppAlreadyUp()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
            using var res = http.GetAsync($"http://127.0.0.1:{SetupOptions.Port}/api/status")
                                .GetAwaiter().GetResult();
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- 只解包

    private static int Extract(SetupOptions options)
    {
        var dir = options.ExtractDir;
        if (string.IsNullOrWhiteSpace(dir))
            throw new SetupException(UiLoc.T($"用法：{ExeName()} /extract=<目标目录>"));

        var full = Path.GetFullPath(dir);
        Log.Info(UiLoc.T("解包到 ") + full);
        Payload.ExtractTo(full, null, 0, 100, CancellationToken.None);

        // 便携版要 exe 旁边就有一份 model.json，否则主程序会退回"纯桩模式"。
        // ⚠️ **已存在就不覆盖**（2026-12-10 审查，和 Installer.SeedModel 同一条规矩）：
        //    `/extract=` 也用于往既有目录里补程序文件（排障、便携版升级），而这份 model.json
        //    里装着用户采集/校准出来的机型档案 —— 无脑写种子等于把人家唯一那份配置抹掉。
        var modelPath = Path.Combine(full, "model.json");
        if (File.Exists(modelPath))
        {
            Log.Info(UiLoc.T("配置已存在，保留：") + modelPath);
        }
        else if (Payload.ReadModelBytes() is { } model)
        {
            File.WriteAllText(modelPath, model);
        }

        Log.Info(UiLoc.T("解包完成：") + full);
        return ExitOk;
    }

    private static void Complain(string message)
        => System.Windows.Forms.MessageBox.Show(message, SetupOptions.ProductName,
                                                System.Windows.Forms.MessageBoxButtons.OK,
                                                System.Windows.Forms.MessageBoxIcon.Warning);

    /// <summary>当前 exe 的文件名 —— 提示里写实际名字，而不是写死"QControl.Setup.exe"（副本叫 Uninstall.exe）。</summary>
    private static string ExeName()
    {
        try { return Path.GetFileName(Environment.GetCommandLineArgs()[0]); }
        catch { return "QControl.Setup.exe"; }
    }

    // ---------------------------------------------------------------- 截图（开发用）

    /// <summary>
    /// `/ui-shot=&lt;路径前缀&gt;`：把安装向导和卸载向导各渲一张 PNG 后退出。
    ///
    /// 为什么要有：安装器的版式（圆角、间距、中文换行、暗色对比度）只能靠看图发现问题 ——
    /// 与主程序的 `--ui-shot` 是同一个思路。**不需要管理员**：只渲染窗口，不点任何按钮。
    /// </summary>
    private static int Shot(SetupOptions options)
    {
        var prefix = options.ShotPrefix ?? Path.Combine(Path.GetTempPath(), "qcontrol-setup");
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

        void Render(string suffix, SetupOptions o, Action<Ui.SetupWindow> prepare)
        {
            var win = new Ui.SetupWindow(o) { WindowStartupLocation = WindowStartupLocation.CenterScreen };
            win.Show();
            prepare(win);
            win.UpdateLayout();

            // 等一次渲染完成，否则抓到的是空白
            win.Dispatcher.Invoke(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

            var dpi = 96d;
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(
                (int)Math.Ceiling(win.ActualWidth * dpi / 96d),
                (int)Math.Ceiling(win.ActualHeight * dpi / 96d),
                dpi, dpi, System.Windows.Media.PixelFormats.Pbgra32);
            bitmap.Render(win);

            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(bitmap));
            var path = prefix + suffix + ".png";
            using (var fs = File.Create(path)) encoder.Save(fs);

            Log.Info(UiLoc.T("截图：") + path);
            win.Close();
        }

        var install = options;
        var uninstall = SetupOptions.Parse(["/uninstall"]);

        Render("-install", install, _ => { });
        Render("-progress", install, w => { w.ShowProgress(); });
        Render("-done", install, w => { w.ShowProgress(); w.ShowDone(); });
        Render("-uninstall", uninstall, _ => { });

        app.Shutdown();
        return ExitOk;
    }
}
