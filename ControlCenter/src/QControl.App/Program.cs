using System.Diagnostics;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http;
using QControl.App.Http.Contract;
using QControl.App.Logging;
using QControl.App.Tray;
using QControl.App.Ui;
using QControl.App.Ui.SelfTest;
using QControl.Core.Startup;
using QControl.Hal.Sys;
using QControl.Shared;

namespace QControl.App;

/// <summary>
/// Q-Control 控制中心 · 进程入口（后端 + 界面 + 托盘 + OSD）。
///
/// 一个进程里三件事：
///   1. `AppState` 每秒采样一帧快照，`Router` 把 41 条 `/api/*` 暴露给脚本与自检工具；
///   2. 界面**只有**进程内 WPF 一种（读 AppState 快照，不走 HTTP）；
///   3. 托盘 / OSD / 热键是裸 Win32 + 自绘（见 Tray/、Osd/）。
///
/// 全部写操作走 `PostHandlers` → `AppState` → HAL，UI 绝不直调 EC。
/// </summary>
internal static class Program
{
    /// <summary>
    /// **8765 = 主端口**（P8 起）。脚本、开机自启、用户书签都指向它 ——
    /// 换端口等于换入口，所以这里必须是 8765。
    /// </summary>
    private const int DefaultPort = 8765;

    /// <summary>`POST /api/app/quit` 的信号源。null = 还没进主循环（自检模式）。</summary>
    private static ManualResetEventSlim? _quitEvent;

    private static int Main(string[] argv)
    {
        // 内部代理没有窗口，沿用父进程的日志和语言设置，不重复加载主配置和界面。
        // 旧版命令行仍由 RunBackend 解析。
        if (argv is ["--fan-recovery-agent", "--fan-agent-pid", var owner,
                     "--fan-lease", var lease, "--fan-ready", var signal,
                     "zh" or "en", "log" or "quiet"] && int.TryParse(owner, out var ownerPid))
            return RunFanMonitor(argv, ownerPid, lease, signal);

        // 主程序是 GUI 子系统（双击不弹黑框）。有控制台可借、或者是 `--selftest` 这类
        // 要文字的诊断，就在这里把它接回来；双击起界面时这里什么都不做。
        // ⚠️ 必须排在 FileLog.Attach 之前 —— 那个 tee 是包在当时的 Console.Out 外面的。
        ConsoleHost.Ensure(argv);

        // 命令行客户端：只通过本地 HTTP 操作正在运行的实例，不建后端 / 托盘 / 窗口。
        if (argv.Length > 0 && string.Equals(argv[0], "--cli", StringComparison.OrdinalIgnoreCase))
            return Cli.Run(argv[1..]);

        // ⚠️ 必须排在任何窗口（含托盘）创建之前：DPI 感知一旦被系统按虚拟化值
        //    定下来，界面算出的窗口尺寸就会在 150% 屏上翻 1.5 倍。
        TrayIcon.InitDpiMode();

        if (argv is ["--ui-bridge-selftest"]) return UiProcess.SelfTest();
        if (argv is ["--ui-child", var pipe, var parent])
            return int.TryParse(parent, out var pid) ? UiBridge.RunChild(pipe, pid) : 2;

        return RunBackend(argv);
    }

    private static int RunFanMonitor(string[] argv, int owner, string lease, string signal)
    {
        Loc.Use(argv[7] == "en" ? UiLanguage.En : UiLanguage.Zh);
        if (argv[8] == "log" && FileLog.Attach() != null)
            FileLog.Note($"[fan-agent] pid={Environment.ProcessId} parent={owner}");
        GlobalExceptionLog.Install();
        return FanRecoveryAgent.Run(owner, lease, signal);
    }

    // 界面子进程不需要编译或解析后台启动路径上的类型。
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static int RunBackend(string[] argv)
    {
        // ------------------------------------------------------------ 文件日志
        // 开机自启走 `QControl.exe --tray`（WinExe，**没有控制台**），
        // `Console.WriteLine` 全进黑洞 —— 开机那几十秒「接管成功没有 / 传感器起来没有」
        // 事后一个字都查不到。这里把 Console 的 stdout/stderr 同时 tee 进
        // `ControlCenter/logs/cc-yyyy-MM-dd.log`，130 处输出一行都不用改。
        // 挂得越早越好：下面的参数校验、FATAL 也要留证据。
        //
        // 三个优先级（2026-10-29 加总开关）：
        //   ① `--no-log`（命令行，只管本次进程）
        //   ② `presets.log.enabled`（界面总开关，落盘、重启后仍然算数）
        //   ③ 其余一律开（默认与早先实现一致）
        // ⚠️ 「关」不是"写了再删"，而是**根本不挂**：句柄都不开，磁盘上一个字节都不多。
        var noLog = argv.Contains("--no-log");
        var modelPathArg = ArgValue(argv, "--model");
        // 界面语言要在启动横幅之前定下来：AppState 还没构造，这里先从 model.json 读一次
        var earlyModelPath = Paths.FindModel(modelPathArg);
        try
        {
            if (earlyModelPath is not null)
            {
                var earlyRoot = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(earlyModelPath));
                var earlyLang = earlyRoot?["presets"]?["ui"]?["language"]?.GetValue<string>();
                Loc.Configure(earlyLang);
            }
        }
        catch { /* 配置读不到就按默认中文，AppState 构造时还会再按同一份配置定一次 */ }
        if (noLog)
            FileLog.Skip("本次启动带了 --no-log（命令行）");
        else if (!FileLog.PrefEnabled(earlyModelPath))
            FileLog.Skip("日志总开关已关闭");
        else if (FileLog.Attach(ArgValue(argv, "--log")) is not null)
        {
            // 启动横幅放在这里而不是 Attach 里：Attach 也会被"重新打开总开关"调，
            // 那时写"进程启动"是假话（见 FileLog.Attach 的注）。
            // ⚠️ 看护模式（--watchdog）不写这一行：它每 2 分钟被任务拉起一次，写横幅就是刷屏；
            //    它只在**真的动手**（结束 / 拉起）时才留日志，正常时一行都不写。
            if (!argv.Contains("--watchdog"))
                FileLog.Note(Loc.T($"===== 进程启动 pid={Environment.ProcessId} 版本={AppState.AppVersion} 参数={string.Join(' ', argv)} ====="));
        }

        // 进程级未处理异常兜底（后台线程 / 未观察任务）：挂得越早越好，漏网的异常也要
        // 带着完整堆栈落进日志（见 GlobalExceptionLog）。
        GlobalExceptionLog.Install();

        // 老快捷方式可能还带着 `--elevate`（升级后的 .lnk 不一定来得及重建）：
        // 主程序默认就要提权、默认就开窗，留它对语义没有影响，但摘掉能保证后面
        // 所有 `argv.Contains` 判断干净。
        argv = argv.Where(a => !a.Equals("--elevate", StringComparison.OrdinalIgnoreCase)).ToArray();

        var port = int.TryParse(ArgValue(argv, "--port"), out var p) ? p : DefaultPort;
        var fixturesDir = Paths.FindFixtures(ArgValue(argv, "--fixtures"));
        var selftest = argv.Contains("--selftest");
        // 显式桩模式：回放 tests/fixtures 的旧快照（契约自检也走这条路）。
        // 不指定时正常启动只挂真数据，fixtures 有无都不影响启动。
        var stubMode = argv.Contains("--stub");

        // ------------------------------------------------------------ 看护模式（--watchdog）
        //
        // 由计划任务 `QControl Watchdog` 每 2 分钟拉起一次：只探测 8765 有没有应答，
        // 没有就把常驻进程重启（见 Watchdog）。这是**进程内自救救不了的那种卡死**的兜底：
        // 界面线程与后端同时被阻塞时，进程里没有任何可信的执行环境。
        //
        // ⚠️ 必须排在这里（AppState 构造、自我提权之前）：它不建数据源、不占端口、不碰 EC，
        //    也不该为了一次探测去弹 UAC（已加进 ElevationPlan.ReadOnlyModes）。
        if (argv.Contains("--watchdog"))
            return Watchdog.Run(port, Path.GetDirectoryName(Paths.FindModel(modelPathArg)));

        // 独立风扇恢复代理（由主进程在取得 EC 风扇占用后拉起；内部模式，不弹窗、不占端口）。
        // 处理必须在自我提权与单实例检查之前：它继承父进程的管理员令牌，只等父进程退出/心跳超时。
        if (argv.Contains("--fan-recovery-agent"))
        {
            var agentPid = int.TryParse(ArgValue(argv, "--fan-agent-pid"), out var ap) ? ap : 0;
            return FanRecoveryAgent.Run(agentPid, ArgValue(argv, "--fan-lease"), ArgValue(argv, "--fan-ready"));
        }

        // 界面相关开关（界面只有 WPF 一种）
        // ⚠️ `uiPage` 只是**本次启动**的落点：更新完成 / 提权重启的纸条、命令行 --page。
        //    它一次性用完就作废旧（见下面 startupPage），托盘左键与 UiSignal 一律不带页 ——
        //    否则那次意图会钉在常驻进程的闭包里，关窗再开一直被拽回关于页。
        var uiPage = ArgValue(argv, "--page");
        var shotPath = ArgValue(argv, "--ui-shot");
        var shotTheme = ArgValue(argv, "--theme");
        // 背光页只拍键盘 tab 看不到独立灯珠的编辑状态 ⇒ 截图时可以直接指定停在某一颗灯珠上。
        // ⚠️ 只在**真的带了**这个参数时才碰（2026-12-05）：`LightView` 是 UserControl，
        //    哪怕只是给它的静态字段赋一个 null，JIT 编译 Main 时也会把该类型连同
        //    PresentationFramework/Core/WindowsBase 一起解析进来 —— 托盘常驻一整晚、
        //    一次窗口都没开过的用户也要白背这几份程序集。
        //    实测（本机 `--tray` 启动、从未开窗）：`/api/debug/mem` 的 `wpf_loaded`
        //    仍为 true，模块里躺着 PresentationFramework/Core/WindowsBase/Native。
        //    跳过赋值对"没带参数"是**恒等**的（字段默认就是 null），行为一个字没变。
        if (ArgValue(argv, "--ui-shot-target") is { } shotTargetArg)
            UiEntry.SetShotTarget(shotTargetArg);
        var (shotWidth, shotHeight) = ParseSize(ArgValue(argv, "--size"));
        var shotWait = int.TryParse(ArgValue(argv, "--wait"), out var waitMs) ? waitMs : 6000;
        // 截图时顺便把一个模态框拍进去（confirm / choose）：对话框也是界面，
        // 圆角、遮罩透明度、按钮顺序、换行全都只能靠看图发现。
        var shotDialog = ArgValue(argv, "--ui-dialog");
        // 截图时顺便弹一条提示条（--ui-toast <文案>）：提示条的位置只能靠看图确认
        // 会不会压到页面底部的按钮（2026-11-28 背光页就压过一次）。
        var shotToast = ArgValue(argv, "--ui-toast");
        // 截图前在活窗口里切一次主题（暗↔亮）：验证"切主题后界面有没有跟着变"。
        var shotFlip = argv.Contains("--flip");
        // 截图时直接进 CPU 调校详情（--ui-cpu-tuning）：那张面板没有独立页键，
        // 平时只能点「详细 ›」进去 —— 版式回归（偏移电压那几行 + 固件说明）得能反复拍。
        var shotCpuTuning = argv.Contains("--ui-cpu-tuning");
        // 托盘菜单元图（暗/亮各一张）：菜单是分层窗口，走不了 --ui-shot，只能直接渲位图。
        var menuShot = ArgValue(argv, "--tray-menu-shot");
        // OSD 卡片元图（暗/亮各一张）：同理，OSD 是分层窗口 + 位图，只能直接渲。
        var osdShot = ArgValue(argv, "--osd-shot");

        // 检查更新的**调试源**：把 GitHub / Gitee 两个地址都指到同一个 URL。
        // 用途只有一个 —— 本地起个假 release 源，把 latest / newer / empty / error
        // 四种状态挨个截出来核对版式，不用等真的发一版。
        // ⚠️ 只在命令行显式给出时生效；打一行醒目提示，免得把演练结果当成"真有新版"。
        if (ArgValue(argv, "--update-source") is { Length: > 0 } updateSource)
        {
            Updates.UpdateChecker.SourceOverride = updateSource;
            Console.WriteLine(Loc.T("[update] ⚠ 检查更新已指向调试源：") + updateSource
                              + Loc.T("（这不是真实的 GitHub / Gitee）"));
        }

        if (argv.Contains("--help") || argv.Contains("-h"))
        {
            Console.WriteLine("""
                用法: QControl [选项]

                  --port <n>           监听端口（默认 8765 = 主端口）
                  --fixtures <dir>     契约样本目录（默认自动向上查找 tests/fixtures）
                  --stub               显式桩模式：回放 fixtures 旧快照，不接真数据（契约演示/排障用）
                  --fancurve           已废弃（曲线由散热页「自定义风扇」开关控制，仅为兼容旧脚本保留）
                  --tray               只进托盘，不自动打开界面（开机自启走这条）
                  --no-open            不自动打开界面（托盘照常有）
                  --no-tray            不创建托盘图标（调试/无人值守时用）
                  --window             显式要求打开界面（默认就是打开 WPF 界面）
                  --show               只把已知实例的界面叫到前台，然后退出（不起后端、不提权）
                  --page <key>         打开时停在指定页：dash/perf/cool/light/sys/hw/about/set
                  --ui-shot <png>      渲染一张界面截图后退出（截图即冒烟，见 Ui/SelfTest/UiShot.cs）
                  --ui-cpu-tuning     截图时直接进 CPU 调校详情（配合 --page perf）
                  --fake-xtu          截图时假装 Intel XTU 在跑（拍「XTU 接管」那一版界面）
                  --fake-amd          截图时假装是已适配的 AMD 机型（拍 AMD 版 CPU 配置界面）
                  --fake-intel        截图时假装是正常就绪的 Intel 机型（拍 Intel 版 CPU 配置界面对比用）
                  --ui-shot-target <n> 截图时让背光页停在某颗灯珠上：logo / tail（联动开关按选中切换）
                  --tray-menu-shot <png> 把托盘右键菜单渲成 <png>-dark / -light 两张后退出
                  --osd-shot <png>     把 OSD 卡片渲成 <png>-dark / -light 两张后退出
                  --theme <mode>       截图用：dark / light / auto（不影响用户偏好）
                  --size <WxH>         截图尺寸（默认跟窗口一致：1320x880 上限）
                  --ui-toast <text>    截图时弹一条提示条（核位置会不会压住页面底部按钮）
                  --ui-dialog <kind>   截图时弹框拍进去：confirm / choose / gfx-confirm /
                                       gfx-confirm-unverified（未适配机型）/ guide /
                                       vendor-notrunning / vendor-notinstalled / vendor-stale /
                                       vendor-nowindow / vendor-readonly / vendor-stuck /
                                       notes（更新说明弹窗）/ update-done / update-failed（更新结果卡）/
                                       automation / automation-edit（自动化规则弹窗：列表 / 编辑表单）
                  --fake-vendor <s>    截图时假装原厂的存在形态：absent / stale / installed
                                       （拍"原厂已卸载"那一版界面用，只影响截图）
                  --flip               截图前在活窗口里切一次主题（验「切主题后是否跟着变」）
                  --ui-actions-selftest 自检"UI → PostHandlers"窄写接口（只读，不动硬件）
                  --ui-reopen-selftest 连开连关 3 次界面（验「关窗口再打开」不崩，只读）
                  --ui-refresh-selftest 八页各点两下（验「重复点侧栏 = 原地刷新、不重建页」，只读）
                  --ui-fit-selftest    逐页复核"常态一屏装得下、不用滚动条"（不含关于页，只读）
                  --fivr-scan          只读扫描 MSR 0x150 的电压域（回答"这台机器有几路能调"）
                  --update-source <url> 调试：把检查更新的两个源都指到 <url>（演练四种状态用）
                  --wait <ms>          截图前等多久（默认 6000：EC 有 0.45s 节流 +
                                       PDH 要几秒才出功耗/电压，等短了那两行是空的）
                  --selftest           跑契约自检后退出（DTO 往返比对 + 路由清单）
                  --import-pack <file> 把用户发来的采集包（logs\adopt-*.json）转成机型档案
                                       可配 --out <dir> / --force / --allow-write / --dry-run
                  --replay <file>      离线回放采集包：重跑导入与引导推断，和包内结论逐项比对
                                       （退出码：0 一致 / 1 有差异 / 2 包读不了；只读、不提权）
                  --cli <命令>         命令行操作正在运行的实例（status / mode / brightness /
                                       automation / get / post；写命令需管理员终端）
                  --autostart-selftest 用临时名字验证计划任务/注册表读写后退出
                  --watchdog            看护模式（由计划任务每 2 分钟调用一次）：探测本机 8765，
                                        不应答就重启常驻实例；正常时静默退出
                  --gpu-oc-selftest    读 NVML 能力/状态，写 +50/+100 再复位（要管理员）
                  --elevate            已废弃（老快捷方式兼容）：默认行为本来就是提权 + 开窗
                  --elevated           内部标记：本进程是提权重启出来的（防止反复提权）
                  --takeover           内部标记：请已有实例退出并接管端口（界面「以管理员身份重启」用）
                  --no-elevate         不请求管理员权限，以只读模式运行（写操作一律 403）
                  --log <dir>          文件日志目录（默认 ControlCenter/logs，按天分文件）
                  --no-log             不写文件日志（只输出到控制台）
                  --help               显示本帮助
                """);
            return 0;
        }

        // 机型采集包 → 正式档案（见 PackImportCli）：纯文件转换，不碰 EC、不占端口、不提权。
        // 放在任何初始化之前 —— 作者在"日常实例正跑着"的机器上处理用户发来的包，
        // 不该为了读一个 json 去抢 8765 / 弹 UAC。
        if (ArgValue(argv, "--import-pack") is { Length: > 0 } packArg)
            return PackImportCli.Run(packArg,
                outDir: ArgValue(argv, "--out"),
                force: argv.Contains("--force"),
                allowWrite: argv.Contains("--allow-write"),
                dryRun: argv.Contains("--dry-run"));

        // 采集包离线回放（见 ReplayCli / Core 的 PackReplay）：同样纯文件读取、不碰 EC、不占端口、
        // 不提权，也放在任何初始化之前 —— CI 与作者都能在"日常实例正跑着"的机器上安全地跑，
        // 拿到 0 / 1 / 2 三个退出码（一致 / 有差异 / 包读不了）。
        if (ArgValue(argv, "--replay") is { Length: > 0 } replayArg)
            return ReplayCli.Run(replayArg);

        // 托盘菜单元图：纯渲染，不起后端、不碰 EC、不提权（见 TrayMenu.Shot）。
        if (menuShot is not null)
            return TrayMenu.Shot(menuShot);

        // OSD 卡片元图：同上（见 OsdCard.Shot）。
        if (osdShot is not null)
            return Osd.OsdCard.Shot(osdShot);

        // 自启自检不碰真实的自启入口（用临时任务名），所以放在任何初始化之前。
        // 它**不**参与自我提权：非管理员下会自动降级成 LeastPrivilege 只验通路并说明
        // "没验到 ≠ 验过了"（见 AutostartCheck），是个可以随时安全跑的诊断。
        if (argv.Contains("--autostart-selftest"))
            return AutostartCheck.Run(port);

        // 「关了再开」自检：连开连关 3 次界面，每次一条新 STA 线程（与生产路径同构）。
        // 放在任何初始化之前 —— 不建 AppState（不碰 EC、不占端口、不提权），
        // 所以日常实例在跑时也能安全跑。见 Ui/SelfTest/UiReopenSelfTest.cs。
        if (argv.Contains("--ui-reopen-selftest"))
            return UiEntry.ReopenSelfTest();

        // 「重复点侧栏 = 刷新这一页」自检：八页各点两下（第二条路径只有重复点击才走得到）。
        // 同样只读、不建 AppState，可与日常实例共存。见 Ui/SelfTest/UiRefreshSelfTest.cs。
        if (argv.Contains("--ui-refresh-selftest"))
            return UiEntry.RefreshSelfTest();

        // ------------------------------------------------------------ 自我提权
        //
        // EC 写命令在非管理员下会被 WMI **接受却不生效**，所以写守卫一律回 403
        // （见 EcHal.AdminWriteDeniedHint）。早先只有外部 `run-as-admin.cmd` 能提权，
        // 直接双击 exe 永远是只读的 —— 用户的感受就是"点了没反应"。
        // 这里先自己换一个管理员进程再来一遍，用户只需要在 UAC 上点一下「是」。
        //
        // 谁不参与：见 Core/Startup/ElevationPlan.ReadOnlyModes（--help / --show /
        // --selftest / --stub / --ui-shot / --ui-actions-selftest / --autostart-selftest /
        // --no-elevate / --elevated）。那几个都是只读诊断：为看一份自检结果弹 UAC
        // 是纯骚扰，截图回归更是没人去点。
        if (ElevationPlan.WantsElevation(argv) && !Elevation.IsElevated())
        {
            // 端口上已经有实例 ⇒ 用户要的是"把界面打开"，不是"再来一个后端"。
            // 与 --show 同口径：只发具名事件，**不提权**（绝不为开个窗口弹 UAC）。
            if (IsOurInstance(port))
            {
                var woke = UiSignal.Trigger(port);
                Console.WriteLine(woke
                    ? Loc.T("已有一个控制中心在运行，已请它把窗口打开（本次不再重复提权）。")
                    : Loc.T("已有一个控制中心在运行（旧版本，不接「打开界面」的请求）。"));
                return 0;
            }

            // ------------------------------------------------------------ 零 UAC 通道
            //
            // 走到这里是「端口上没有我们的实例，且当前不是管理员」——典型就是用户点
            // 桌面快捷方式 / 双击 exe，而托盘实例已经被退出（或还没起来）。
            //
            // 以前这里直接 runas，于是**每次冷启动**都要点一发 UAC。其实系统里已经有
            // 一个 HighestAvailable 的自启任务：任务计划服务代启它时用的是任务里存的
            // 完整令牌，**整个提权协商被跳过**，一发都不弹。只有第一次（任务还不存在）
            // 才需要 runas —— 而那一次会顺手把任务装好，之后开机与双击都走任务。
            //
            // ⚠️ 只在端口是默认值时才走：任务里写死了 `--port 8765`，用户用
            //    `--port 9000` 时任务起的是另一个端口，等下去只会白等 15 秒。
            if (port == DefaultPort)
            {
                // ⚠️ 带上「本程序自己」：任务若指向另一份副本（安装版 × 绿色版并存），
                //    拉起来的会是那一份 —— 用户双击的是这份，跑的却是那份，而且永远
                //    修不好（2026-10-30 真机：辅助工具放在安装目录里一直"检测不到"）。
                //    不匹配时 RunNow 回 InstallNeeded，退回 runas，启动当前副本。
                var run = Autostart.RunNow(Autostart.SelfCommand());
                if (run.Ok || run.AlreadyRunning)
                {
                    if (WaitOurInstance(port, 15000))
                    {
                        // 任务启动的实例带 --tray（只进托盘）。用户这回点的是"要看界面"，
                        // 所以替他把窗口叫出来 —— 除非这次调用本身就带 --tray。
                        var wantsWindow = !argv.Contains("--tray");
                        var opened = !wantsWindow || UiSignal.Trigger(port);
                        Console.WriteLine("[elevate] " + run.Detail
                            + (wantsWindow
                                ? (opened ? Loc.T("；已把界面叫到前台")
                                          : Loc.T("；实例在托盘里，但它不接「打开界面」的信号"))
                                : Loc.T("；按 --tray 只进托盘")));
                        return 0;
                    }

                    Console.Error.WriteLine("[elevate] " + run.Detail + Loc.T("，但 15 秒内端口没就绪。"));
                    Console.Error.WriteLine(Loc.T("          看 ControlCenter\\logs\\ 当天的日志；")
                                            + Loc.T("要强制重启请双击 run-as-admin.cmd 并加 console 开关。"));
                    return 7;
                }

                Console.WriteLine("[elevate] " + run.Detail + Loc.T(" —— 退回 UAC 提权（只需要这一次）。"));
            }

            var elevated = Elevation.RestartSelf(argv);
            switch (elevated.Status)
            {
                case ElevateStatus.Started:
                    Console.WriteLine(Loc.T("[elevate] 已请求管理员权限，本次启动交给新的管理员进程。"));
                    return 0;

                case ElevateStatus.Cancelled:
                    // ⚠️ 不接着以只读身份起后端：8765 一旦被非管理员进程占住，用户再双击
                    //    run-as-admin.cmd 也只会把那个只读界面叫到前台 —— 形成"怎么点都
                    //    写不进去"的死循环。宁可当场退出，把端口留给真正的管理员实例。
                    Console.Error.WriteLine(Loc.T("[elevate] UAC 被取消，本次不启动。"));
                    Console.Error.WriteLine(Loc.T("          EC 写入必须要管理员。只想看温度/曲线的话，")
                                            + Loc.T("加 --no-elevate 以只读模式运行。"));
                    return 6;

                default:
                    Console.Error.WriteLine(Loc.T("[elevate] 提权启动失败：") + elevated.Detail);
                    Console.Error.WriteLine(Loc.T("          要照常启动，请加 --no-elevate（只读模式，写操作会 403）。"));
                    return 6;
            }
        }

        // 走到这里要么已经是管理员，要么这次调用本来就不该提权。只读模式要说清楚 ——
        // 界面上的每个写按钮都会 403，用户得先知道原因在权限，不在功能。
        if (!Elevation.IsElevated() && argv.Contains(ElevationPlan.NoElevateFlag))
            Console.WriteLine(Loc.T("[elevate] --no-elevate：以只读模式运行（EC 写操作会 403）。"));

        // NVML 超频自检：读能力/状态 + 温和写一次 + 复位（要管理员才写得进去）
        if (argv.Contains("--gpu-oc-selftest"))
            return GpuOcCheck.Run();

        // FIVR 电压域只读扫描：回答"这台机器到底有几路电压能调"。
        // 只发读命令（0x150 的 bit32=0），一个设定都不动 —— 不是自检写，纯探测。
        if (argv.Contains("--fivr-scan"))
        {
            var rows = QControl.Hal.Msr.FivrOffset.Scan();
            if (rows.Count == 0)
            {
                Console.Error.WriteLine(Loc.T("[fivr] MSR 通道不可用：PawnIO 没装 / 不是管理员 / IntelMSR 模块没放行。"));
                return 3;
            }

            Console.WriteLine(Loc.T("[fivr] MSR 0x150 电压域扫描（只读，不改任何设定）："));
            foreach (var (domain, raw, mv) in rows)
            {
                Console.WriteLine($"  domain {domain}: raw=0x{raw:X16}  "
                                  + (mv is { } m ? $"{m} mV"
                                                 : Loc.T("无值（0 mV，或这一域不存在 —— 回读分不出）")));
            }
            return 0;
        }

        // ------------------------------------------------------------ --show
        // 给 run-silent.wsf 的"已经在跑"分支用：它的活**只有**一件事 —— 把旧实例的窗口叫到前台。
        // 不走 AppState / 不起服务 / **不提权**（这一步只是发个具名事件，用户不该为此再点一次 UAC）。
        // 退出码约定：
        //   0 = 已叫醒旧实例（调用方到此为止）
        //   5 = 端口上是我们，但对方不接信号（旧版本）
        //   4 = 端口已经没人占（调用方该去走正常提权启动，别让这个非管理员进程把后端占了）
        if (argv.Contains("--show"))
        {
            if (!IsOurInstance(port)) return 4;
            var woke = UiSignal.Trigger(port);
            Console.WriteLine(woke ? Loc.T("[show] 已请旧实例打开界面") : Loc.T("[show] 旧实例不接信号（旧版本）"));
            return woke ? 0 : 5;
        }

        // fixtures 只在**显式桩模式**与**契约自检**里是硬依赖：
        //   · --selftest 要做 DTO 往返，没有真机样本就验不出字段丢失；
        //   · --stub      是"回放旧快照"的演示/排障模式，没有样本就没得回放。
        // 正常启动（含开机自启、绿色版、安装版）不需要它 —— 真数据源在线时
        // 取不到数据按契约表达缺测（见 MissingContract），绝不拿旧快照冒充实时值。
        // 以前这里无条件 FATAL，导致干净检出/分发包缺 fixtures 时主程序直接起不来。
        if (fixturesDir is null && (stubMode || selftest))
        {
            Console.Error.WriteLine(Loc.T("[FATAL] 找不到 tests/fixtures 目录。"));
            Console.Error.WriteLine(Loc.T("        --stub / --selftest 需要契约样本；正常启动不需要。"));
            Console.Error.WriteLine(Loc.T("        用 --fixtures <dir> 显式指定，或先跑 spike/_grab_contract.py。"));
            return 2;
        }

        var fixtures = fixturesDir is null ? null : new StubData(fixturesDir);

        if (selftest)
            return SelfTest.Run(fixtures!);

        // ------------------------------------------------------------ 强制预览某个机型档案（调试用）
        //
        // `--device quanta-gmwmi-generic` 或 `CC_DEVICE=...`：让**任何**机器都能看到
        // "未适配机型长什么样"（温度/转速/风扇曲线整块消失、写入口关着）。
        // 必须在 AppState 之前设好：机型档案是在 AppState 构造里解析的。
        // ⚠️ 强制来的档案一律只读（见 DeviceResolver.Forced），只用来预览界面。
        var forcedDevice = ArgValue(argv, "--device");
        if (string.IsNullOrWhiteSpace(forcedDevice))
            forcedDevice = Environment.GetEnvironmentVariable("CC_DEVICE");
        if (!string.IsNullOrWhiteSpace(forcedDevice))
        {
            QControl.Core.Devices.DeviceResolver.ForceId = forcedDevice.Trim();
            Console.WriteLine(Loc.T($"[device] **调试用**：强制预览档案「{forcedDevice.Trim()}」（写入口强制关闭）"));
        }

        // 有 model.json 就接真数据（P6）：/api/status 与 /api/model 现算；
        // 没有就退纯桩模式 —— 桩数据是旧快照，绝不冒充实时读数。
        AppState? state = null;

        // 「临时实例」= 与常驻实例**同进程类型**的只读渲染 / 自检（截图、菜单图、一屏自检…）。
        // 它们也会走下面构造 AppState 的那条路，所以凡是"改用户配置 / 写会话锚点"的启动逻辑
        // 都必须按这个开关关掉 —— 否则一次截图就会把常驻实例刚写的锚点冲掉（见 CheckLastSessionBugcheck）。
        var ephemeralInstance = selftest
                                || shotPath is not null || menuShot is not null || osdShot is not null
                                || argv.Contains("--ui-fit-selftest")
                                || argv.Contains("--ui-actions-selftest")
                                || argv.Contains("--ui-reopen-selftest")
                                || argv.Contains("--ui-refresh-selftest")
                                || argv.Contains("--autostart-selftest");
        var modelPath = Paths.FindModel(ArgValue(argv, "--model"));

        // ------------------------------------------------------------ 启动门（2026-12-21）
        //
        // 两进程同时冷启动时，两边都在 IsOurInstance 上得到 false（谁都还没绑端口），
        // 于是双双构造 AppState、迁移配置、判崩溃、接管风扇，最后才有一方绑上端口。
        // 现在常驻实例先抢 `Global\QControl-ServiceOwner-<port>`，再绑端口；两步都过了
        // 才允许进入下面任何写盘 / 硬件初始化。第二实例只走唤醒窗口，不创建 AppState。
        //
        // --takeover 交给启动门处理：先请旧实例退，等它让出端口和所有权，再抢锁。
        ServiceStartupSession? startupSession = null;
        MiniHttpServer? server = null;
        ApiAuth? auth = null;
        if (!ephemeralInstance)
        {
            var gate = new ServiceStartupGate(
                p => ServiceOwner.Start(p, waitMs: 0),
                IsOurInstance,
                InstanceIsReadOnly,
                p => HandoverPort(p),
                p =>
                {
                    // 「请把界面打开」的纸条由这一趟消费，留到下次会莫名弹窗。
                    if (OpenRequest.TryTake(out var reqPage) && reqPage is not null) uiPage = reqPage;
                    var quiet = argv.Contains("--tray") || argv.Contains("--no-open");
                    if (!quiet) OpenUi(state: null, p, page: uiPage);
                },
                p =>
                {
                    try
                    {
                        server = new MiniHttpServer(p, req => Dispatch(req, fixtures), () => auth);
                        server.Bind();
                        return true;
                    }
                    catch { server = null; return false; }
                },
                PortListening,
                WaitOurInstance,
                Elevation.IsElevated(),
                argv.Contains(ElevationPlan.TakeoverFlag),
                // 凭据文件也是写盘副作用：只有端口真的绑上后才创建，避免绑定失败时
                // 换掉仍在运行的实例的令牌（它内存里还是旧值，写接口会全部拒绝）。
                p =>
                {
                    try { auth = ApiAuth.Create(p); }
                    catch
                    {
                        // 凭据建不起来就不能把刚绑上的监听留在端口上：启动门会收掉所有权。
                        server?.Stop();
                        server = null;
                        auth = null;
                        throw;
                    }
                });

            var result = gate.Enter(port);
            switch (result.Decision)
            {
                case ServiceStartupDecision.Owner:
                    startupSession = new ServiceStartupSession(result, () => server?.Stop());
                    Console.WriteLine(Loc.T("[instance] 已取得服务所有权并绑定端口：") + port);
                    break;

                case ServiceStartupDecision.ExistingInstance:
                case ServiceStartupDecision.Starting:
                    Console.WriteLine(Loc.T("[instance] ") + result.Detail);
                    return 0;

                default:
                    Console.Error.WriteLine(Loc.T("[FATAL] 无法取得 127.0.0.1:") + port
                                            + Loc.T("：") + result.Detail);
                    return 3;
            }
        }

        // 常驻后端：采样 / 风扇曲线 / 防护循环必须在外界吃满 CPU 时仍按节拍运行
        // （High 优先级 + 退出 EcoQoS，见 ProcessScheduling）。截图 / 自检等临时实例不改。
        if (!ephemeralInstance && !stubMode) ProcessScheduling.ApplyBackend();

        if (stubMode)
        {
            // 显式桩模式：不构造 AppState、不挂真数据源 ⇒ Router 走 fixtures 回放。
            Console.WriteLine(Loc.T("[stub] 显式桩模式：GET 回放 tests/fixtures 旧快照，不接真数据。"));
        }
        else if (modelPath is null)
        {
            // 没找到配置：不挂真数据源时在线逻辑无法工作，GET 按契约表达缺测
            // （不再冒充"旧快照"，也不再因缺 fixtures 起不来）。
            Console.Error.WriteLine(Loc.T("[WARN] 没找到 model.json —— 后端以缺测模式运行（GET 按契约返回空值，不显示旧快照）。"));
        }
        else
        {
            try
            {
                state = new AppState(modelPath, port);

                // 软件内更新装完：包已经进了安装目录，清掉 %LocalAppData%\Q-Control\update 的残留。
                // 放在启动路径（而不是窗口里）：托盘态也会跑，且此刻安装器多半已退出、文件可删；
                // 它若还在收尾占着自己的 exe，删不掉的留到下次启动（见 UpdateDownload 的注释）。
                if (!ephemeralInstance) Updates.UpdateDownload.CleanupLeftoverPackages();

                // 上次运行有没有崩溃（2026-12-02）：蓝屏 ⇒ 关「重启后自动应用」与 CPU 调校总开关；
                // 显卡驱动反复重置（TDR ≥2）⇒ 只关超频；单次 TDR 只提示。两阶段提交只看得到
                // "写入后 60 秒内崩溃"，跑一阵才崩的情况只能靠系统事件日志补（见 AppState.BugcheckGuard）。
                // ⚠️ 必须排在 CPU 调校准备之前：崩溃判定要给未确认写入的处置提供证据。
                if (!ephemeralInstance) state.CheckLastSessionCrash();

                // 启动保护（2027-01-02 R16 Pro 反馈）：开机那一下是碰 EC 最密集的时刻，
                // 而且一旦卡死，自启动会让它变成循环。gfx 切换后的首次开机 ⇒ 静默 90 秒；
                // 连续异常断电 ≥3 次 ⇒ 安全模式（不碰硬件，等界面打开）。
                // 推后的序列由 AppState.BootGuard 的 RunDeferredStartup 按原顺序补跑。
                var deferBoot = false;
                if (!ephemeralInstance)
                {
                    state.BeginBootGuard();
                    deferBoot = state.ShouldDeferStartup(out var quietSec, out var quietWhy);
                    if (deferBoot)
                    {
                        Console.WriteLine(Loc.T(quietSec > 0
                            ? $"[boot] 启动静默：{quietWhy}；{quietSec} 秒后再补跑启动期序列"
                            : $"[boot] 启动保护：{quietWhy}；本次开机不碰硬件，打开界面后恢复"));
                        state.DeferStartupInBackground(quietSec);
                    }
                }

                // 显卡模式：上次写过 GFXT 的话，这次开机读 SAPD 验证到底生效没有
                // （写完立刻回读读到的必然是旧档，重启后的 SAPD 才是证据）。
                if (!deferBoot) state.CheckGfxSwitchResult();

                // 档位档案归位（2026-11-17）：老配置的 `fan.mode_curves*` / `backlight.mode_profiles`
                // 在载入时被搬进 `perf.modes[档].{fan,light}` 并删掉老键。用户会发现自己的
                // model.json 里那几个键不见了 —— 日志里必须有这一行，否则就是"配置被吃了"。
                var moved = state.Model.LastMigration;
                if (moved.Changed)
                    Console.WriteLine(Loc.T($"[conf] 档位档案已归位到 perf.modes：")
                                      + Loc.T($"{moved.Modes} 个档位 / {moved.FanCurves} 条风扇曲线 / {moved.Lights} 套灯效")
                                      + Loc.T("（老的 fan.mode_curves* 与 backlight.mode_profiles 已并入并删除）"));

                // 开机恢复上次选的性能档位（固定行为）挂在采样拍上，
                // 但只给常驻服务路径放行：截图 / 自检实例与常驻实例同进程共存，
                // 让它们也写就是把同一条 0x0300 来回发。
                state.BootModeRestoreAllowed = !ephemeralInstance;

                // 首次自动调校写入之前必须走完的三步（同一把串行锁内完成）：
                //   ① 固件基线：MSR 0x610 / 0x150 此刻还是固件写的值，晚一步读到的就是我们自己的；
                //      AMD 的 PM 表基线同理，采样线程一经启动就会经 EC 套用配置。
                //   ② 崩溃恢复：上一笔未确认的写入要回退 / 提交，晚一步等于先把可疑值重写一遍。
                //   ③ 配置迁移：旧 perf.modes.*.cpu → c1/c2/c3、键位归一、缺套补齐。
                // 三步都只读配置或写状态文件，不写硬件；只在常驻服务路径做。
                // 截图 / 自检实例与常驻实例同进程共存，在那里跑会冲掉它的崩溃判定基线。
                // ⚠️ 启动静默 / 安全模式下，从这里到 StartGpuOcKeeper 的整段启动期硬件序列
                //    由 RunDeferredStartup（AppState.BootGuard）按原顺序补跑，这里直接跳过。
                if (!deferBoot)
                {
                    if (!ephemeralInstance && !state.PrepareCpuTuning())
                        Console.Error.WriteLine(Loc.T("[cpu] 准备阶段未完成：本次不套用 CPU 调校配置（硬件维持当前值）"));

                    // 开机重放与唤醒、切套共用同一条串行入口，按 presets.cpu.active 套用当前所选配置。
                    // Intel 走 MSR（PawnIO 的 IntelMSR 模块），AMD 走 EC；总开关关着时入口一个字节都不写，
                    // 配置里的 0 按「不偏移」跳过对应电压域。旧 cpu-power.json 只在没有存档配置时兜底。
                    // 排在 Start() 之前：采样线程第一拍不会抢先把同一套值再写一遍。
                    if (!ephemeralInstance) state.ApplyCpuConfigOnBoot();

                    // 采样循环必须在开始服务前起来：否则第一帧要等 1 秒，
                    // 而且 /api/history 会从空开始（关掉页面再打开也接不上）。
                    state.Start();

                    // 显卡超频：NVML 的时钟偏移同样是易失的（驱动重载即归零），只能自己写回。
                    // ⚠️ 与 CPU 同一条规矩：**用户显式开了「重启后自动应用」才写**（默认关）。
                    // 延迟到 dGPU 就绪之后再动（服务常比显卡驱动早起来），失败只记日志。
                    state.ScheduleBootGpuOcReplay();

                    // 持续看护（2026-12-03）：驱动重置 / 切显卡模式 / dGPU 从深度省电回来都会把
                    // 偏移清掉，光靠开机那两枪补不回来。只在服务路径起 —— 截图 / 自检实例和
                    // 常驻实例同进程共存，让它也写就是把同一组值来回抢。
                    if (!ephemeralInstance) state.StartGpuOcKeeper();
                }

                var s = state;
                Router.UseRealData(path => path switch
                {
                    // ⚠️ 读**缓存帧**（`CachedFullStatus`），不在请求里现算（2026-12-09）：
                    //    `Status()` 会在 `_sampleLock` 里同步跑一遍全量读数（EC 往返 + SMART +
                    //    磁盘枚举），本机任何进程都能免令牌打这个口 —— 每个请求都现算一遍
                    //    就等于让采样线程排队、EC 往返被放大。类注释也是这么约定的。
                    //    字节再按帧引用缓存（StatusBytes）：同一帧来多个轮询方只编一次。
                    "/api/status" => s.StatusBytes(ApiResponse.JsonOptions),
                    "/api/history" => s.HistoryBytes(ApiResponse.JsonOptions),
                    "/api/model" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.ModelView(), ApiResponse.JsonOptions),
                    "/api/device" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.DeviceReport(), ApiResponse.JsonOptions),
                    "/api/power/plans" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(QControl.Hal.Sensors.PowerPlans.List(),
                                              ApiResponse.JsonOptions),
                    // CPU 功耗（2026-11-26）：真 PL1/PL2（走 PawnIO 的 MSR 通道）+ 本档固件动态 PL1。
                    // PL 走 MSR 0x610；通道不在时 pl_available=false，界面整块收起。
                    // dptf_pl1_w（2026-11-29）= BIOS/DPTF 按系统模式维护的那一份，
                    // 只有机型档案记了才有值；CPU 取它与 MSR 更严的一个。
                    "/api/power/cpu-limit" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.CpuLimitState(), ApiResponse.JsonOptions),
                    "/api/app/settings" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.AppSettings(), ApiResponse.JsonOptions),
                    // 「关于」页：版本/机型/端口/启动时间 + 日志现状与尾巴（含手动写入的校验）
                    "/api/app/about" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.About(), ApiResponse.JsonOptions),
                    // 设置页「日志」卡：目录占用明细（清理按钮旁边那份）
                    "/api/app/log/usage" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.LogUsage(), ApiResponse.JsonOptions),
                    // 检查更新：只读内存状态（一次网络请求都不发，查询由 POST 触发）
                    "/api/app/update" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.UpdateState(), ApiResponse.JsonOptions),
                    "/api/vendor/state" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.VendorState(), ApiResponse.JsonOptions),
                    // 曲线状态 + 卡死自救诊断段（`guard`，见 AppState.FanGuard）
                    "/api/fancurve" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.FanState(), ApiResponse.JsonOptions),
                    "/api/osd" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.OsdState(), ApiResponse.JsonOptions),
                    // 摄像头现状（设备节点状态，不是 EC）。禁用的设备仍在 present 列表里，
                    // 所以这条真的去读设备节点，而不是"枚举里有就当作开着"。
                    "/api/camera" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(QControl.Hal.Sys.CameraSwitch.State(), ApiResponse.JsonOptions),
                    "/api/gpu/oc" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.GpuOcState(), ApiResponse.JsonOptions),
                    // GPU 静态信息（驱动 / PCIe 代数与宽度）。⚠️ 必须先接真数据：
                    //    这条路径原来没有真实实现，真机模式下永远落回 tests/fixtures/gpu_info.json
                    //    那份 2026-10-18 的旧快照 —— 消费者会把它当实时信息。
                    //    NVML 拿不到（Optimus 关了 dGPU）时回 null，照旧落回桩。
                    "/api/gpu/info" => QControl.Hal.Sensors.GpuSensors.StaticInfo() is { } gi
                        ? System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(gi, ApiResponse.JsonOptions)
                        : null,
                    // 诊断口：ring0 读数通道（PawnIO）的现状与各项读数命中情况
                    "/api/debug/pawnio" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.PawnioDiag(), ApiResponse.JsonOptions),
                    // 诊断口：进程内存拆账（工作集 / 提交 / 托管堆各代 / 上次归还工作集）
                    "/api/debug/mem" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.DebugMem(), ApiResponse.JsonOptions),
                    // 诊断口：导出 ACPI 表（DSDT / SSDT）到 logs\acpi-<时间戳>\
                    "/api/debug/acpi" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.DebugAcpi(), ApiResponse.JsonOptions),
                    // 诊断口：EC 的 256 字节 RAM 原样读回（只读，PawnIO LpcACPIEC）
                    "/api/debug/ecram" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.DebugEcRam(), ApiResponse.JsonOptions),
                    // 硬件防护：能力检测 + 活动告警 + 策略 + 统计（只读，不写硬件）
                    "/api/guard" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.GuardState(), ApiResponse.JsonOptions),
                    // 自定义自动化：规则配置 + 运行态（只读配置树与内存状态）
                    "/api/automation" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.AutomationState(), ApiResponse.JsonOptions),
                    "/api/hardware" => System.Text.Json.JsonSerializer
                        .SerializeToUtf8Bytes(s.HardwareInfo(), ApiResponse.JsonOptions),
                    _ => null,
                });

                // ---- 已实现的写操作（其余 POST 仍回 501）----
                // 已实现的写操作都在 PostHandlers 里（那里是一张显式的表，
                // 没实现的一条会返回 null 由 Router 落回 501）。
                Router.UseRealPost(req => PostHandlers.TryHandle(req, s, RequestQuit));

                // `--fancurve`：**已无作用，只为兼容旧脚本保留**。
                // 2026-11-18 用户改定「默认交回 EC 固件，软件曲线是自定义功能」后，
                // 接管改由 `presets.fan.curve_enabled` 控制（见 TakeOverFans）。
                // 还留着这个开关是因为老的 .cmd / 手打命令可能带着它，
                // 直接报"未知参数"会让那些人以为坏了。
                if (argv.Contains("--fancurve"))
                    Console.WriteLine(Loc.T("[fancurve] --fancurve 已不需要：请在散热页打开「自定义风扇」"));
            }
            catch (Exception ex)
            {
                // 失败可能发生在 state.Start() 之后（风扇已接管、线程已起）：先交回再 Dispose，
                // 否则这次失败会留下一个没有 HTTP 服务却仍在写 EC 的半截实例。
                if (state is not null)
                {
                    try { state.Fan.Stop(release: true); } catch { }
                    try { state.Dispose(); } catch { }
                }
                Console.Error.WriteLine(Loc.T($"[WARN] 真数据源初始化失败，退回纯桩模式：{ex.Message}"));
                state = null;
            }
        }

        // ------------------------------------------------------------ WPF 窄接口自检
        // 放在起服务之前（不占端口）：验证"UI → PostHandlers"这条链路的状态码映射，
        // 全程只发只读/授权类请求，不动硬件。见 Ui/SelfTest/UiActionsCheck.cs。
        if (argv.Contains("--ui-actions-selftest"))
        {
            var code = UiEntry.ActionsSelfTest(state);
            state?.Dispose();
            return code;
        }

        // ------------------------------------------------------------ 截图即冒烟
        // 放在起服务之前：截图不需要 8765，也**不该**去占端口（可以和日常实例共存）。
        // 退出前把风扇交回曲线转速（与正常退出同口径）—— 否则这次快照运行会留下一个钉住的 UFA。
        if (shotPath is not null)
        {
            var code = UiEntry.Shot(state, shotPath, uiPage, shotTheme, shotWidth, shotHeight, shotWait, shotDialog, shotFlip, shotToast,
                                    ArgValue(argv, "--fake-vendor"), shotCpuTuning, argv.Contains("--fake-xtu"),
                                    argv.Contains("--fake-amd"), argv.Contains("--fake-intel"));
            try { state?.Fan.Stop(release: true); } catch { /* 退出路径不抛 */ }
            state?.Dispose();
            return code;
        }

        // ------------------------------------------------------------ 一屏装得下自检
        // 「所有页常态都不用滚动条」是个会悄悄回归的约束（内容只超 0.7px 也会挂条），
        // 所以给它一条能反复跑的断言：逐页切过去，断言滚动量 = 0。见 Ui/SelfTest/UiFitCheck.cs。
        // 与 --ui-shot 同口径：不起服务、不占端口，起完把风扇交回曲线。
        if (argv.Contains("--ui-fit-selftest"))
        {
            var code = UiEntry.FitSelfTest(state, shotWidth, shotHeight);
            try { state?.Fan.Stop(release: true); } catch { /* 退出路径不抛 */ }
            state?.Dispose();
            return code;
        }

        // ------------------------------------------------------------ 起服务
        var url = $"http://127.0.0.1:{port}/";

        // 「请把界面打开」的纸条（任务代启时用，见 Core/Startup/OpenRequest）。
        // ⚠️ 必须在这里读：下面每条提前 return 的路径都算"已兑现 / 已作废"，
        //    晚读就会留下"下次启动莫名开窗"。
        var hasOpenRequest = OpenRequest.TryTake(out var requestedPage);
        if (requestedPage is not null) uiPage = requestedPage;

        // 安装包覆盖装完后的第一次启动：安装器把结果写进了交接文件
        // （软件内静默更新由 Program.RunSilent 写、手动安装包由 Installer.Install 写）。
        // 任务里写死的是 `--tray`，不认这张纸条就没人开窗 ——
        // 用户看到的是"更新完了，窗口没出来"，也就永远看不到那句"已更新到 x.y.z"。
        // **只看不取**：读走由主窗口 Loaded 里的 ConsumeResult 负责，一次结果只提示一次。
        if (UpdateHandoff.ReadResult() is not null)
        {
            hasOpenRequest = true;
            uiPage = "about";          // 版本号、"已是最新"和更新说明都在这一页
        }

        // 界面要不要自动打开：命令行（--tray / --no-open）是显式意图，优先于配置。
        // 与早先实现同口径：配置文件里的 start_mode=tray 只在没被命令行覆盖时生效。
        // ⚠️ 纸条优先于 `--tray`：任务里写死的就是 `--tray`，但要开窗的正是那一路。
        var quietStart = (argv.Contains("--tray") || argv.Contains("--no-open")
                          || StartModeIsTray(state)) && !hasOpenRequest;
        var wantTray = !argv.Contains("--no-tray");

        // 启动页只给"进程起来时自动打开的那一次窗口"用。托盘 / UiSignal 叫醒窗口
        // 必须传 null：MainWindow 会按 presets.ui.start_page 重新落页。
        // 曾把 uiPage 直接交给这两个回调：一次更新提示（或提权重启）把它设成 about 之后，
        // 常驻进程里每次关窗再开都回关于页，只有退托盘重启才恢复。
        var startupPage = uiPage;

        var sw = Stopwatch.StartNew();

        // 写凭据在所有权和端口都拿到之后才创建（凭据文件也是写盘副作用）。
        if (auth is not null)
        {
            if (auth.Ready)
            {
                Console.WriteLine(Loc.T($"  写凭据   : {Path.GetFileName(auth.FilePath)}（仅管理员可读；")
                                  + Loc.T("外部脚本写接口需带 X-QC-Token）"));
            }
            else
            {
                Console.Error.WriteLine(Loc.T("[WARN] 写凭据不可用，HTTP 写接口将一律拒绝：") + auth.Error);
                Console.Error.WriteLine(Loc.T("       界面内的所有操作不受影响；/api/status 等只读口照常。")
                                        + Loc.T("脚本里只调 quit 的（stop.cmd / 安装器）也照常。"));
                Logging.FileLog.Note(Loc.T("写凭据不可用（HTTP 写接口已拒绝）：") + auth.Error);
            }
        }

        // ⚠️ 退出信号必须在**开始接客之前**装好（2026-11-23 审查）。
        var quit = new ManualResetEventSlim();
        _quitEvent = quit;

        if (server is null)
        {
            state?.Dispose();
            startupSession?.Dispose();
            Console.Error.WriteLine(Loc.T("[FATAL] 服务没有绑定端口，初始化中止。"));
            return 3;
        }

        try
        {
            // 端口已在启动门里 Bind 过；这里只启动接客循环，不会重复绑端口。
            server.StartAccepting();
        }
        catch (Exception ex)
        {
            // 初始化失败：把已经起来的资源全部收掉，再把所有权还给下一个实例。
            try { state?.Fan.Stop(release: true); } catch { }
            state?.Dispose();
            server.Stop();
            startupSession?.Dispose();
            Console.Error.WriteLine(Loc.T($"[FATAL] 无法开始监听 127.0.0.1:{port} —— ") + ex.Message);
            return 3;
        }

        Banner(port, fixturesDir, fixtures, modelPath, stubMode);

        // 启动成功才记运行标记（state\running-<port>.json）：上次若留下残留，说明它没走到
        // 正常退出（崩溃 / 被强杀 / 断电）—— 托管异常兜底看不到栈溢出、原生崩溃与断电。
        var configDir = modelPath is null ? null : Path.GetDirectoryName(modelPath);
        if (!ephemeralInstance)
            ProcessRunMarker.Arm(configDir, port, AppState.AppVersion);

        // 「把窗口叫出来」的信号口：已经在跑的实例监听它（第二个进程双击 exe 时用它，
        // 见 Ui/UiSignal.cs）。托盘左键与信号走同一个 OpenUi，行为一致。
        UiSignal.Listen(port, () => OpenUi(state, port, null));

        // ------------------------------------------------------------ 托盘
        TrayIcon? tray = null;
        if (wantTray)
        {
            // 菜单配色跟着「白天/黑夜」设置走（2026-10-22 用户要求）。真源仍是
            // presets.ui.theme；这里只交一个**现读**的委托 —— 菜单每次弹出时读一次，
            // 切完主题立刻生效，不需要谁去推送。auto 的"跟随系统"由 ThemeIntent 现算。
            TrayPalette MenuPalette()
            {
                var model = state?.Model;
                var rounded = model?.Get("ui", "rounded") is JsonValue value &&
                              value.TryGetValue<bool>(out var enabled) && enabled;
                return TrayPalette.Resolve(model?.Get("ui", "theme")?.ToString(),
                    model?.Get("ui", "accent")?.ToString(), rounded);
            }
            tray = TrayIcon.Start(
                onOpen: () => OpenUi(state, port, null),
                onQuit: RequestQuit,
                setAutostart: on =>
                {
                    var r = Autostart.Set(on, Autostart.TrayCommand(port));
                    if (!r.Ok) return r;

                    // 与设置页写**同一份用户意图**（`ui.autostart_off`）。
                    // 不写的话：从托盘关掉的自启，下次启动会被 `EnsureDefault` 又开回来
                    // （它只看任务在不在 + 这个键），用户明确关过的功能自己复活
                    // （2026-11-26 审查）。反向同理：托盘打开也要把"关过"这条清掉。
                    if (state is not null)
                    {
                        var saved = state.Model.Set(["ui", "autostart_off"], JsonValue.Create(!on));
                        if (!saved.Ok)
                            return (true, r.Detail + "（但「用户意图」没记上，下次启动可能会被重新打开）");
                    }
                    return r;
                },
                // Win 键锁：菜单上显示的"当前"读**钩子实际状态**（不是配置值），
                // 写完也不缓存 —— 每次弹出重新读，被安全软件摘掉钩子时会自己变回"关"。
                winKeyLocked: () => state?.WinKeyLocked == true,
                setWinKeyLock: on =>
                {
                    if (state is null) return (false, "后端没有初始化（没找到 model.json），改不了这个开关");
                    var r = state.SetWinKeyLock(on);
                    if (r["ok"]?.GetValue<bool>() != true)
                        return (false, r["error"]?.GetValue<string>() ?? "切换失败");
                    return (true, on
                        ? "本次运行内有效：Win 键不再弹开始菜单（控制中心退出后恢复，开机默认关闭）"
                        : "Win 键已恢复弹出开始菜单");
                },
                menuPalette: MenuPalette,
                out var trayError,
                // 关机 / 重启 / 注销：先把 EC 闸门落下、打断采样，再让 Windows 继续。
                // 顺序在这里是硬要求 —— 见 TrayIcon._onShutdown 与 AppState.PrepareShutdown。
                onShutdown: () =>
                {
                    state?.PrepareShutdown();
                    // Windows 关机也算正常结束：循环重启断路器的连击清零
                    state?.MarkBootGuardCleanExit();
                },
                // 会话**没有**真的结束（休眠被取消 / 从睡眠、休眠回到原会话）⇒ 抬闸门、恢复采样。
                // 与上一条是一对：只落不抬，长睡眠（走休眠这条会话结束路径）之后会永久停在
                // "正在关机"那一档（2026-12-14 反馈：醒来托盘回来了但功能全失效）。
                onResume: () => state?.ResumeFromSleep("系统从睡眠 / 休眠恢复"));

            if (tray is null)
                Console.Error.WriteLine(Loc.T("[WARN] 托盘图标没起来：") + trayError
                                        + Loc.T("\n       后端照常工作；界面仍可从开始菜单 / 桌面快捷方式重新打开。"));
        }

        // ------------------------------------------------------------ 自启维护
        // 自启维护口径：用户没明确关过、当前也没开
        // 就打开；已是任务就顺手清掉遗留 Run 项。**不重写已有任务** —— 那等于
        // 每次启动都偷偷把开机程序换成自己。
        if (state is not null && !argv.Contains("--no-autostart"))
        {
            var userTurnedOff = state.Model.Get("ui", "autostart_off") is JsonValue offNode
                                && offNode.TryGetValue<bool>(out var off) && off;
            var (changed, detail) = Autostart.EnsureDefault(userTurnedOff,
                                                            Autostart.TrayCommand(port));
            if (changed) Console.WriteLine("[autostart] " + detail);
        }

        // ------------------------------------------------------------ 原厂自启抑制复核
        //
        // 为什么每次启动都要钉一次（历次踩过的结论）：
        // 原厂的安装/修复程序、甚至某些系统更新会把那个计划任务重新启用。用户开这个
        // 开关的期望是"以后它别再自己起来"，一次设置管终身不现实。
        //
        // 幂等：只有真的从"启用"改成"禁用"时才会有实际写入，日志也只在那时多一行。
        // 只在**已提权**时做 —— 改任务/服务都需要管理员，没权限时连试都不必试。
        if (state is not null && Elevation.IsElevated()
            && state.Model.Get("vendor", "block_autostart") is JsonValue blockNode
            && blockNode.TryGetValue<bool>(out var blockOn) && blockOn)
        {
            Task.Run(() =>
            {
                try
                {
                    // 先看现状：两条入口都还锁着就什么都不做。
                    // 只有"任务又被启用了 / 服务又变回自动"才需要纠正 —— 那才是该留日志的时刻，
                    // 否则每次开机都白写一遍、打一行噪音，真出事时反而看不出来。
                    var taskNow = VendorStartup.TaskState();
                    var svcNow = VendorStartup.ServiceState(running: false);
                    // 每条入口各自的"还锁着"：不存在也算锁着（没什么可修的）。
                    // ⚠️ 服务的抑制态是 **demand**（不是 disabled），判据必须复用
                    //    VendorStartup.ServiceSuppressed —— 以前只认 disabled，
                    //    于是每次开机都判「被改回来了」并白重跑一遍（2026-11-26 审查）。
                    var taskLocked = taskNow["exists"]?.GetValue<bool>() != true
                                     || VendorStartup.TaskSuppressed(taskNow);
                    var svcLocked = svcNow["exists"]?.GetValue<bool>() != true
                                    || VendorStartup.ServiceSuppressed(svcNow);
                    if (taskLocked && svcLocked) return;

                    Console.WriteLine(Loc.T("[vendor] 抑制态被改回来了，重新钉住……"));
                    var r = state.SetVendorBlock(true);
                    var logs = r["log"] is JsonArray l && l.Count > 0
                        ? string.Join("；", l.Select(x => x?.ToString()))
                        : "无改动";
                    var errs = r["errors"] is JsonArray e && e.Count > 0
                        ? "；失败：" + string.Join("；", e.Select(x => x?.ToString()))
                        : "";
                    Console.WriteLine(Loc.T("[vendor] 抑制自启复核：") + logs + errs);
                }
                catch (Exception ex)
                {
                    Console.WriteLine(Loc.T("[vendor] 抑制自启复核异常：") + ex.Message);
                }
            });
        }

        // ------------------------------------------------------------ 打开界面
        if (quietStart)
        {
            Console.WriteLine(Loc.T(" 界面     : 未自动打开（--tray / 启动方式=托盘）；托盘左键可打开"));
        }
        else
        {
            OpenUi(state, port, startupPage);
        }

        Console.WriteLine(Loc.T($" 启动耗时 {sw.ElapsedMilliseconds} ms"));
        Console.WriteLine();
        Console.WriteLine(Loc.T($" API      : {url}api/status   （脚本与诊断用；界面不走 HTTP）"));
        // 没有控制台（双击启动 / 开机自启）时，"Ctrl+C" 这句话是错的 —— 那会儿唯一的
        // 正常退出方式是托盘菜单。GUI 子系统之后这条分支才真正用得上。
        Console.WriteLine(ConsoleHost.IsRealConsole()
            ? Loc.T(" 退出     : Ctrl+C 或 POST /api/app/quit —— 关窗口只关界面，后端与托盘继续跑")
            : Loc.T(" 退出     : 托盘图标右键 → 退出（或 POST /api/app/quit）—— 关窗口只关界面，后端与托盘继续跑"));
        Console.WriteLine();

        // `quit` 已在 server.Start() 之前建好（见上面那段注释）
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; quit.Set(); };

        // 退出收尾只走一份：正常路径与 ProcessExit（关窗口 / 异常退出）共用同一道门禁。
        // 以前 ProcessExit 会在正常清理之后再调一次 Fan.Stop / startupSession.Dispose，
        // 与已释放的原生句柄竞态；且「用户主动退出」标记写得过晚，退出被截断时看护会把
        // 程序拉回来。现在先落退出事实 → 交回风扇 → 限时收尾，任何一步异常都不中断其余步骤。
        var shutdown = new ShutdownOnce();
        void Cleanup(int disposeTimeoutMs = 5000)
        {
            if (!shutdown.Run(() =>
            {
                // 先摘运行标记与看护意图：新实例接管端口后不把这次误判成崩溃，
                // 看护任务也不会在退出中途失败时把程序重新拉起来。
                try { ProcessRunMarker.Clear(configDir, port); } catch { /* 退出路径不抛 */ }
                try { state?.MarkUserQuit(); } catch { /* 退出路径不抛 */ }

                // 通知独立界面进程退出，再释放后台资源。
                try { UiEntry.Close(); } catch { /* 退出路径不抛 */ }

                // ⚠️ 先摘图标再退：进程先死会让托盘留下幽灵图标（早先实现 2026-10-14 修过）
                try { tray?.Shutdown(); } catch { /* 退出路径不抛 */ }

                // Stop(release:true) 走 `EcHal.ReleaseToEc`：0x0206=0 + 三路 UFA=0xFF，
                // 风扇几秒内回到 EC 自己的温度曲线；自身带锁与超时，不会挂住退出。
                try { state?.Fan.Stop(release: true); } catch { /* Ctrl+C 路径也交回 */ }
                try { server?.Stop(); } catch { /* 退出路径不抛 */ }

                // 原生资源释放做限时隔离：WMI / PawnIO / 注入 DLL 若在收尾时不返回，
                // 不能让 CLR 在原生调用中途卸载而快速失败；风扇此时已交回，到点即收。
                if (state is not null)
                {
                    ShutdownCleanup.RunBounded(
                        state.Dispose,
                        disposeTimeoutMs,
                        err => Console.Error.WriteLine(Loc.T("[quit] 资源释放异常：") + err),
                        () => Console.Error.WriteLine(Loc.T($"[quit] 资源释放超过 {disposeTimeoutMs / 1000} 秒未返回，进程直接退出")));
                }
                // 端口和所有权一起放：接管方等的是这两样都真空，缺一个都会白等或双主人。
                try { startupSession?.Dispose(); } catch { /* 退出路径不抛 */ }
                Console.WriteLine(Loc.T("[quit] 已退出（曲线若在跑，已交回 EC 固件：0x0206=0 + UFA=0xFF）"));
            })) return;
        }

        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try { Cleanup(disposeTimeoutMs: 2000); }
            catch (Exception e)
            {
                try { Console.Error.WriteLine(Loc.T("[quit] 退出收尾异常：") + e.Message); } catch { }
            }
        };
        quit.Wait();
        Cleanup();
        return 0;
    }

    // ---------------------------------------------------------------- 启动辅助

    /// <summary>
    /// 打开界面。通过子进程承载 WPF。
    /// 本进程没有 AppState（= 另一个实例正在管硬件）时，请它把窗口叫出来；
    /// 结果都打到控制台 —— 用户靠这一行判断界面到底开在哪，别静默。
    /// </summary>
    private static void OpenUi(AppState? state, int port, string? page)
    {
        // 我们这个进程里没有 AppState（硬件归另一个实例管）⇒ 自己开窗也没数据，
        // 只能是"请它把窗口叫出来"。
        if (state is null && UiSignal.Trigger(port))
        {
            Console.WriteLine(Loc.T(" 界面     : 已有实例在跑，已让它把窗口叫到前台"));
            return;
        }

        UiEntry.Show(state, page);
        Console.WriteLine(Loc.T(" 界面     : 已打开 WPF 界面（关窗口即释放界面内存）"));
    }

    /// <summary>解析 <c>--size 1320x880</c>。写错就当没写（用窗口默认尺寸），不抛。</summary>
    private static (int Width, int Height) ParseSize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return (0, 0);
        var parts = text.Split('x', 'X');
        return parts.Length == 2
               && int.TryParse(parts[0], out var w)
               && int.TryParse(parts[1], out var h)
               && w > 0 && h > 0
            ? (w, h)
            : (0, 0);
    }

    /// <summary>
    /// 配置里的「启动方式」是不是"静默进托盘"。
    /// 读不到 / 值非法一律按 window。
    /// </summary>
    private static bool StartModeIsTray(AppState? state)
    {
        try
        {
            return state?.Model.Get("ui", "start_mode") is JsonValue v
                   && v.TryGetValue<string>(out var mode)
                   && mode == "tray";
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 端口上跑的是不是**我们自己**（另一个实例）：看 `/api/status` 里有没有 `env` 块。
    /// 有 = 本程序的响应；超时/解析失败/没有 env = 别人占着，交给调用方报错。
    ///
    /// ⚠️ 不能用"端口通不通"当判据：任何程序占着 80 端口都会"通"，
    ///    那会把"别的程序占了端口"说成"控制中心已在运行"。
    /// </summary>
    private static bool IsOurInstance(int port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1.5) };
            var text = http.GetStringAsync($"http://127.0.0.1:{port}/api/status")
                           .GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("env", out _);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 端口上那个实例是不是**只读**（`/api/status` → `env.write_ok == false`）。
    ///
    /// 用途只有一个：判断"提权实例该不该顶掉它"。只读实例是降级形态（写操作全 403、
    /// 只读实例是降级形态（写操作全 403），提权实例出现说明用户要完整功能。
    /// ⚠️ 读不到 / 没有该字段（旧版本）一律按**不是**只读处理 —— 宁可什么都不动，
    ///    也不能把"版本太老看不懂"当成"它是残废的"然后去抢人家的端口。
    /// </summary>
    private static bool InstanceIsReadOnly(int port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(1.5) };
            var text = http.GetStringAsync($"http://127.0.0.1:{port}/api/status")
                           .GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(text);
            if (!doc.RootElement.TryGetProperty("env", out var env)) return false;
            if (!env.TryGetProperty("write_ok", out var w)) return false;
            return w.ValueKind == JsonValueKind.False;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 等端口上出现**我们的**实例（任务代启要 1~3 秒：任务计划服务 → QControl.exe →
    /// 后端绑端口）。超时返回 false，由调用方如实报错。
    ///
    /// ⚠️ 只用于"任务代启后的确认"，别拿它替代 <see cref="IsOurInstance"/> 做语义判断：
    ///    它内部就是反复问同一个问题，等到就是等到，等不到不代表端口是别人的。
    /// </summary>
    private static bool WaitOurInstance(int port, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (IsOurInstance(port)) return true;
            Thread.Sleep(300);
        }
        return IsOurInstance(port);
    }

    // ---------------------------------------------------------------- 端口交棒

    /// <summary>
    /// `--takeover` 的握手：让旧实例自己退出，等端口真空了才返回。
    ///
    /// 为什么"请它退"而不是杀它：退出路径要交回风扇转速、摘托盘图标、收掉自己拉起的
    /// 辅助进程（见 ProcessExit）；`taskkill /F` 全跳过，风扇会卡在最后写入的转速。
    ///
    /// 三种结局分得开（文案要能指导下一步动作）：
    ///   · 端口本来就空 → 成功；
    ///   · 是我们的实例但 `/api/app/quit` 不成功 → 失败（可能被 arm/权限挡住，或版本太老）；
    ///   · 端口有东西但不是我们 → 失败（绝不抢别人的端口）。
    /// </summary>
    private static (bool Ok, string Detail) HandoverPort(int port, int waitMs = 8000)
    {
        if (!PortListening(port)) return (true, "端口原本就空着（旧实例已经退出了）");
        if (!IsOurInstance(port))
            return (false, "端口上的程序不是本程序（/api/status 里没有 env 块）");

        if (!PostQuit(port))
            return (false, "旧实例不响应 POST /api/app/quit");

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < waitMs)
        {
            Thread.Sleep(200);
            if (!PortListening(port))
                return (true, $"旧实例已退出，用时 {sw.ElapsedMilliseconds} ms");
        }

        // 退出了但端口还挂着：通常是旧进程卡在风扇交回/托盘清理上
        return (false, $"旧实例 {waitMs} ms 内没让出端口（它可能卡在退出流程里）");
    }

    /// <summary>
    /// 端口上有没有人在监听。
    ///
    /// ⚠️ 与 <see cref="IsOurInstance"/> 是两件事，别合并：那个问"是不是我们"（要 HTTP + JSON），
    ///    这个只问"端口通不通"（TCP 连一下）。交棒时两者都要用 —— 先看"有没有人"，
    ///    再看"是不是我们"，最后看"走了没有"。
    /// </summary>
    private static bool PortListening(int port)
    {
        try
        {
            using var client = new TcpClient();
            // 本机连一个没人监听的端口会立刻 RST；400 ms 只是防万一
            return client.ConnectAsync("127.0.0.1", port).Wait(400) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>POST /api/app/quit（不带 body）。成功 = 对方收下并开始退出。</summary>
    private static bool PostQuit(int port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var res = http.PostAsync($"http://127.0.0.1:{port}/api/app/quit", null)
                                .GetAwaiter().GetResult();
            return res.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- 分发

    /// <summary>
    /// 请求退出。**延迟 200 ms 再真正退**：立刻关监听会让这次 HTTP 响应断在半路，
    /// 调用方（stop.cmd / 界面）就拿不到结果，只能靠超时猜。
    ///
    /// ⚠️ 也供进程级自救使用（见 AppState.SelfHeal.cs）：自救要先起一个 4 秒后拉起的
    ///    子进程、再走这条退出路径，200 ms 的延迟正好留出日志刷盘与托盘摘除的时间。
    /// </summary>
    internal static void RequestQuit()
        => _ = Task.Delay(200).ContinueWith(
            _ => _quitEvent?.Set(), System.Threading.Tasks.TaskScheduler.Default);

    private static ApiResponse Dispatch(ApiRequest req, StubData? fixtures)
        => Router.Route(req, fixtures);

    // ---------------------------------------------------------------- 横幅

    private static void Banner(int port, string? fixturesDir, StubData? fixtures, string? modelPath, bool stubMode)
    {
        var all = Router.AllEndpoints.ToList();
        var gets = all.Count(e => e.Method == "GET");
        var posts = all.Count(e => e.Method == "POST");

        Line();
        Console.WriteLine(Loc.T(" Q-Control 控制中心 · C# 后端   [P8 · 主端口 8765 · 风扇默认交回 EC]"));
        Console.WriteLine(Loc.T($" 版本     : {AppState.AppVersion}"));
        Line();
        Console.WriteLine(Loc.T($" 端口     : {port}   （{(port == DefaultPort ? "主端口" : "非默认端口")}）"));
        Console.WriteLine(Loc.T($" 路由     : {Router.Count} 条（GET {gets} / POST {posts}）"));
        Console.WriteLine(Loc.T($" 契约样本 : {fixturesDir ?? "（未加载，正常启动不需要）"}"));

        if (fixtures is not null)
        {
            var report = fixtures.Report(["status", "hardware", "history", "power_plans",
                "fancurve", "gpu_info", "gpu_oc", "app_settings", "vendor_state",
                "osd", "device", "model", "app_about", "app_log_usage", "app_update"]).ToList();
            var okCount = report.Count(r => r.Ok);
            Console.WriteLine(Loc.T($" 桩数据   : {okCount}/{report.Count} 就位")
                + (okCount < report.Count
                    ? "   ⚠️ " + string.Join(", ", report.Where(r => !r.Ok).Select(r => r.Name))
                    : ""));
        }

        // 权限一行要显式：非管理员时所有写操作都会 403，界面上体现为"点了没反应"。
        // 启动横幅里先说清，用户才知道该去点 UAC 而不是查功能。
        Console.WriteLine(Elevation.IsElevated()
            ? Loc.T(" 权限     : 管理员（EC 可写）")
            : Loc.T(" 权限     : 非管理员 — 只读（EC 写会 403；--no-elevate 下就是这样）"));
        Console.WriteLine(stubMode
            ? Loc.T(" 数据源   : 桩模式 — GET 回放 fixtures 旧快照（X-CC-Stub: 1）")
            : modelPath is null
                ? Loc.T(" 数据源   : 缺测模式 — GET 按契约返回空值，不显示旧快照")
                : Loc.T(" 数据源   : 真数据 — /api/status 与 /api/model 现算"));
        // 条数**现算**，别再写死数字（加一条 POST 就会变成假话）
        Console.WriteLine(Loc.T($" 写操作   : {posts}/{posts} 条 POST 已接真")
                          + Loc.T("（GPU 超频/重启 需要管理员，没权限会如实报原因）"));
        Console.WriteLine(Loc.T(" 诊断     : /api/debug/pawnio 已接真（ring0 通道 / PCH 路线 / 各项读数命中）"));
        Console.WriteLine(Loc.T(" 内存     : 关窗与空闲时归还工作集（/api/debug/mem 看拆账，/mem/trim 手动收一次）"));
        Console.WriteLine(Loc.T(" 风扇曲线 : 默认交回 EC 固件；在散热页打开「自定义风扇」后才由软件曲线接管")
                          + Loc.T("（失败每 30 秒自动重试）"));
        Console.WriteLine(FileLog.Active
            ? Loc.T($" 日志     : {FileLog.CurrentPath}   （每行落盘，保留 {FileLog.KeepDays} 天）")
            : Loc.T($" 日志     : 未启用（{FileLog.OffReason ?? "目录不可写"} → 只输出到控制台）"));
        Console.WriteLine();
        Console.WriteLine(Loc.T(" ⚠️ 开机自启入口全机唯一（任务名 QControl），当前指向本程序：")
                          + Loc.T("\n    被别的程序抢走时，下次开机跑起来的就是它。"));
        Line();
    }

    private static void Line() => Console.WriteLine(new string('=', 66));

    private static string? ArgValue(string[] argv, string key)
    {
        var i = Array.IndexOf(argv, key);
        return i >= 0 && i + 1 < argv.Length ? argv[i + 1] : null;
    }
}

/// <summary>
/// 契约硬验收：DTO 必须能**无损**装下真机响应。
///
/// 做法是「JSON → DTO → JSON」往返，然后把两边展平成 路径=值 的集合逐项比。
/// 漏一个字段、改一个名、可空判错，都会在这里现形 —— 这是唯一能离线跑
/// 又不骗人的验证手段。
/// </summary>
internal static class SelfTest
{
    private static readonly (string Fixture, Type Dto)[] Cases =
    [
        ("status", typeof(StatusDto)),
        ("hardware", typeof(HardwareDto)),
        ("history", typeof(HistoryDto)),
        ("power_plans", typeof(PowerPlansDto)),
        ("fancurve", typeof(FanCurveStateDto)),
        ("gpu_info", typeof(GpuInfoDto)),
        ("gpu_oc", typeof(GpuOcStateDto)),
        ("app_settings", typeof(AppSettingsDto)),
        ("vendor_state", typeof(VendorStateDto)),
        ("osd", typeof(OsdStateDto)),
        ("device", typeof(DeviceReportDto)),
        ("model", typeof(ModelViewDto)),
        // 「关于」页三个端点（2026-10-22 WPF 迁移时补进出 round-trip）
        ("app_about", typeof(AboutDto)),
        ("app_log_usage", typeof(LogUsageDto)),
        // 检查更新（2026-10-27）：state / latest / assets 三层都要能无损装下
        ("app_update", typeof(UpdateDto)),
        ("automation", typeof(AutomationDto)),
    ];

    public static int Run(StubData fixtures)
    {
        Console.WriteLine(new string('=', 66));
        Console.WriteLine(Loc.T(" P1 契约自检"));
        Console.WriteLine(new string('=', 66));

        // ---- [1] 路由清单 ----
        Console.WriteLine();
        Console.WriteLine(Loc.T("[1] 冻结的路由"));
        var all = Router.AllEndpoints.OrderBy(e => e.Method).ThenBy(e => e.Path).ToList();
        foreach (var e in all)
            Console.WriteLine($"  {e.Method,-5} {e.Path,-32} {e.Notes}");
        Console.WriteLine(Loc.T($"  合计 {all.Count} 条（GET {all.Count(x => x.Method == "GET")}")
                          + $" / POST {all.Count(x => x.Method == "POST")}）");

        // ---- [2] DTO 往返 ----
        Console.WriteLine();
        Console.WriteLine(Loc.T("[2] DTO 往返一致性（JSON → DTO → JSON，逐字段比对）"));
        var failed = 0;
        var totalFields = 0;
        foreach (var (fixture, dto) in Cases)
        {
            if (!fixtures.TryGet(fixture, out var raw))
            {
                Console.WriteLine(Loc.T($"  [FAIL] {fixture,-14} 样本缺失"));
                failed++;
                continue;
            }

            try
            {
                var original = Flatten(Encoding.UTF8.GetString(raw));
                var obj = JsonSerializer.Deserialize(raw, dto, ApiResponse.JsonOptions);
                var round = JsonSerializer.Serialize(obj, dto, ApiResponse.JsonOptions);
                var back = Flatten(round);

                var missing = original.Keys.Except(back.Keys).ToList();
                var extra = back.Keys.Except(original.Keys).ToList();
                var differ = original.Keys.Intersect(back.Keys)
                                     .Where(k => original[k] != back[k]).ToList();

                totalFields += original.Count;
                if (missing.Count == 0 && extra.Count == 0 && differ.Count == 0)
                {
                    Console.WriteLine(Loc.T($"  [ OK ] {fixture,-14} {original.Count,4} 个字段全部往返一致"));
                }
                else
                {
                    failed++;
                    Console.WriteLine(Loc.T($"  [FAIL] {fixture,-14} 缺失 {missing.Count} / 多出 {extra.Count}")
                                      + Loc.T($" / 值不同 {differ.Count}"));
                    foreach (var k in missing.Take(6)) Console.WriteLine(Loc.T($"         缺失 {k}"));
                    foreach (var k in extra.Take(6)) Console.WriteLine(Loc.T($"         多出 {k}"));
                    foreach (var k in differ.Take(6))
                        Console.WriteLine(Loc.T($"         不同 {k}: 原 {original[k]} → 回 {back[k]}"));
                }
            }
            catch (Exception ex)
            {
                failed++;
                Console.WriteLine($"  [FAIL] {fixture,-14} {ex.GetType().Name}: {ex.Message}");
            }
        }

        // ---- [3] 在线缺测契约：缺测表达的字段必须能被 DTO 无损往返 ----
        // 真数据源取不到时按契约回缺测（见 MissingContract），绝不落回旧快照。
        // DTO 加了字段而缺测树没跟上 ⇒ 界面读到缺字段，这里当场抓住。
        Console.WriteLine();
        Console.WriteLine(Loc.T("[3] 在线缺测表达与 DTO 契约一致"));
        var missingProblems = Http.MissingContract.SelfCheck().ToList();
        if (missingProblems.Count == 0)
        {
            Console.WriteLine(Loc.T($"  [ OK ] {Http.MissingContract.ContractCount} 个端点的缺测表达字段齐全"));
        }
        else
        {
            failed += missingProblems.Count;
            foreach (var (path, problem) in missingProblems)
                Console.WriteLine(Loc.T($"  [FAIL] {path,-24} {problem}"));
        }

        // ---- 结论 ----
        Console.WriteLine();
        Console.WriteLine(new string('=', 66));
        Console.WriteLine(failed == 0
            ? Loc.T($" => 通过：{all.Count} 条路由冻结，{totalFields} 个字段零丢失")
            : Loc.T($" => 不通过：{failed} 项失败"));
        Console.WriteLine(new string('=', 66));
        return failed == 0 ? 0 : 1;
    }

    /// <summary>把 JSON 展平成 `路径=规范化值`，对象按键名、数组按索引。</summary>
    private static Dictionary<string, string> Flatten(string json)
    {
        var sink = new Dictionary<string, string>(StringComparer.Ordinal);
        using var doc = JsonDocument.Parse(json);
        Walk(doc.RootElement, "", sink);
        return sink;
    }

    private static void Walk(JsonElement e, string path, Dictionary<string, string> sink)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var prop in e.EnumerateObject())
                    Walk(prop.Value, path + "/" + prop.Name, sink);
                break;

            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in e.EnumerateArray())
                    Walk(item, path + "/" + i++, sink);
                if (i == 0) sink[path] = "[]";
                break;

            // ⚠️ 数值按 double 规范化再比：JSON 里 `51.0` 序列化回来是 `51`，
            //    按文本比会假报"值不同"。
            case JsonValueKind.Number:
                sink[path] = e.TryGetDouble(out var d)
                    ? "n:" + d.ToString("R", System.Globalization.CultureInfo.InvariantCulture)
                    : "n:" + e.GetRawText();
                break;

            case JsonValueKind.String: sink[path] = "s:" + e.GetString(); break;
            case JsonValueKind.True: sink[path] = "b:true"; break;
            case JsonValueKind.False: sink[path] = "b:false"; break;
            case JsonValueKind.Null: sink[path] = "null"; break;
            default: sink[path] = e.ValueKind.ToString(); break;
        }
    }
}
