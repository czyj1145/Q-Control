using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using QControl.Core.Devices;

namespace QControl.App.Ui.SelfTest;

/// <summary>
/// 给自动化验收用的"截图即冒烟"：起窗口 → 等几拍数据 → 把窗口内容渲成 PNG → 退出。
///
/// 为什么要有它：WPF 没有 DOM 可查，
/// 光靠"编译过了"证明不了没画错（空白窗、字体丢失、资源键写错全都是编译期看不出来的）。
/// 这里用 <see cref="RenderTargetBitmap"/> 直接渲染**正在显示的窗口内容**，
/// 不需要截屏权限、不怕被别的窗口挡、也不依赖桌面分辨率。
///
/// ⚠️ 窗口要真的 <c>Show()</c> 一次：没显示过的 Window 不跑布局管线，ActualWidth 是 0，
///    渲染出来是一张全透明的图（0 字节）。为了不闪一下，把它摆到屏幕外 (-20000,-20000)。
/// ⚠️ 等待时间是**必需的**：状态每秒一拍，立刻渲染只会拍到"读取中…"。
/// </summary>
internal static class UiShot
{
    public static int Run(AppState? state, string outPath, string? page, string? theme,
                          int width, int height, int waitMs, string? dialog = null, bool flip = false,
                          string? toast = null, string? fakeVendor = null, bool cpuTuning = false,
                          bool fakeXtu = false, bool fakeAmd = false, bool fakeIntel = false)
    {
        var exit = 1;

        // 截图专用：假装 Intel XTU 在跑（"XTU 接管"那一版界面）。只改 DTO 的显示字段，
        // 不碰后端守卫 —— 这台机器没装 XTU，否则那一版永远拍不到。
        LocalApi.FakeXtuRunning = fakeXtu ? true : null;
        // 截图专用：假装是已适配的 AMD 机型 / 正常就绪的 Intel 机型（CPU 配置界面对比用）。
        LocalApi.FakeAmd = fakeAmd;
        LocalApi.FakeIntel = fakeIntel;

        // 截图专用：假装原厂不在（见 LocalApi.FakeVendorPresence）。本机装着原厂，
        // "卸载后"那一版界面（OSD 两项置灰、门槛少两段文案）否则永远拍不到。
        LocalApi.FakeVendorPresence = fakeVendor?.Trim().ToLowerInvariant() switch
        {
            "absent" => VendorPresence.Absent,
            "stale" => VendorPresence.Stale,
            "installed" => VendorPresence.Installed,
            _ => null,
        };
        // 自动化规则弹窗：截图模式通常没有后端配置，给一份演示规则拍版式
        // （列表空态与有规则两版都靠它；--ui-dialog automation-edit 直接进编辑表单）。
        var automationDemo = dialog is "automation" or "automation-edit";
        LocalApi.FakeAutomation = automationDemo ? AutomationDemo() : null;
        LocalApi.FakePlans = automationDemo ? AutomationDemoPlans() : null;

        // 转场动效已全部删除（2026-10-28），截图不再需要"先关动画"——
        // 翻页是瞬时到位的，拍到的一定是稳定帧。

        // 版式演练：`--update-source` 指了调试源时，先**同步**查一次再建窗口。
        // 否则关于页永远是 idle（正常路径是后台查 + 轮询，不阻塞 UI），
        // latest / newer / empty / error 四种排版就永远截不到。
        if (Updates.UpdateChecker.SourceOverride is { Length: > 0 })
            Updates.UpdateChecker.Instance.CheckAndWait();

        var thread = new Thread(() =>
        {
            try
            {
                // 截图也是一次独立的 UI 会话（自己的 STA 线程）：调色板字典必须是新的，
                // 理由同 UiTheme.ResetPalette（--ui-shot 与常驻实例同进程共存时尤其重要）。
                UiTheme.ResetPalette();

                var window = new MainWindow(state, page, theme)
                {
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,
                    Top = -20000,
                };
                if (width > 0) window.Width = width;
                if (height > 0) window.Height = height;

                window.Show();

                // 提示条版式回归（--ui-toast）：提示条位置靠固定底边距摆，肉眼看不出它会不会
                // 压到页面底部那排按钮上（2026-11-28 就压过一次）。给一条永不超时的提示，
                // 让截图把它和页面一起拍下来。停留时间给足（60s），截图那一刻绝不会已经消失。
                if (!string.IsNullOrWhiteSpace(toast)) window.Toast(toast, ok: true, ms: 60_000);

                // CPU 调校详情（--ui-cpu-tuning）：那张面板没有独立页键，平时只能点「详细 ›」。
                // 版式回归要能反复拍（偏移电压六行 + 固件说明那一段挤不挤只能看图）。
                if (cpuTuning && Descendants(window).OfType<Views.PerfView>().FirstOrDefault() is { } perf)
                    perf.OpenCpuTuningForShot();

                // 对话框的视觉回归：把模态框当成一页拍下来（见 --ui-dialog）。
                // "guide" 特殊：引导弹窗是独立 Window，拍它自己而不是主窗口。
                // "guide-warmup"：采集前段那一屏（按钮全灰、只报阶段）—— 新加的状态也得有人拍。
                Window shotTarget = window;
                if (dialog is "guide" or "guide-warmup")
                {
                    var guide = new GuideWindow(GuideDemoView(warmup: dialog == "guide-warmup"))
                    {
                        ShowInTaskbar = false,
                        WindowStartupLocation = WindowStartupLocation.Manual,
                        Left = -20000,
                        Top = -20000,
                    };
                    guide.Show();
                    shotTarget = guide;
                }
                else _ = OpenDialog(window, dialog);

                var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(300, waitMs)) };
                var pendingFlip = flip;
                // 假装原厂不在时顺便把「FN 提示条」展开：展开层是独立 Popup，
                // 主图拍不到它，只能单独渲染一次（见 Save 的 popup 分支）。
                var pendingExpand = fakeVendor is not null;
                timer.Tick += (_, _) =>
                {
                    // --flip：**在窗口活着的时候**切一次主题再拍。
                    // 为什么单列一条路：`--theme light` 是"新窗口按浅色起"，那是另一回事；
                    // 「切主题后不跟着变」的 bug（静态画笔实例、DynamicResource 被本地值盖掉）
                    // 只有走 SetMode 才会露出来，直接拍浅色永远是好的。
                    if (pendingFlip)
                    {
                        pendingFlip = false;
                        UiTheme.SetMode(UiTheme.Palette == UiPalette.Light
                            ? ThemeMode.Dark
                            : ThemeMode.Light);
                        return;      // 下一个 tick 再拍，给重排/重画留一拍
                    }
                    if (pendingExpand)
                    {
                        pendingExpand = false;
                        if (FindOsdCombo(shotTarget) is { } combo) combo.IsDropDownOpen = true;
                        return;      // 下一个 tick 再拍，等 Popup 生成并布局
                    }
                    timer.Stop();
                    // ⚠️ 必须在**等满 waitMs 之后**才打印：页面第一拍数据要过一会儿才到，
                    //    Show() 之后立刻读，四项还是初始的 IsEnabled=true（这里踩过一次）。
                    if (fakeVendor is not null) DumpOsdOptions(shotTarget);
                    try
                    {
                        Save(shotTarget, outPath, popup: fakeVendor is not null);
                        Console.WriteLine(Loc.T($"[shot] 已写入 {outPath}"));
                        exit = 0;
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine(Loc.T($"[shot] 渲染失败：{ex.GetType().Name}: {ex.Message}"));
                        exit = 2;
                    }
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                };
                timer.Start();
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(Loc.T("[shot] 启动失败：") + ex);
                exit = 2;
            }
        })
        {
            IsBackground = true,
            Name = "cc-ui-shot",
        };
        thread.SetApartmentState(ApartmentState.STA);

        thread.Start();
        thread.Join();
        return exit;
    }

    /// <summary>
    /// 引导弹窗的示例快照：取**最长的一句提示**（键盘分区那句），
    /// 并让最后一步之前的都已完成 —— 步骤条最长、按钮全可用，排版问题才藏不住。
    /// </summary>
    private static JsonObject GuideDemoView(bool warmup = false)
    {
        // 采集前段那一屏：只报阶段、按钮全灰。文案取实际最长的阶段行（采样帧数那条）。
        if (warmup)
            return new JsonObject
            {
                ["active"] = true,
                ["phase"] = "warmup",
                ["stage"] = "采样 12/16（跑点负载更好认温度）…",
                ["remaining"] = -1,
                ["index"] = 0,
                ["total"] = AdoptGuide.Steps.Count,
                ["finished"] = false,
                ["frames"] = 0,
                ["steps"] = new JsonArray(),
            };

        var steps = new JsonArray();
        for (var i = 0; i < AdoptGuide.Steps.Count; i++)
        {
            steps.Add(new JsonObject
            {
                ["id"] = AdoptGuide.Steps[i].Id,
                ["title"] = AdoptGuide.Steps[i].Title,
                ["frames"] = i < AdoptGuide.Steps.Count - 1 ? 2 : 0,
                ["done"] = i < AdoptGuide.Steps.Count - 1,
                ["skipped"] = false,
                ["current"] = i == AdoptGuide.Steps.Count - 1,
            });
        }
        var last = AdoptGuide.Steps[^1];
        return new JsonObject
        {
            ["active"] = true,
            ["phase"] = "observe",
            ["remaining"] = 42,
            ["index"] = AdoptGuide.Steps.Count - 1,
            ["total"] = AdoptGuide.Steps.Count,
            ["finished"] = false,
            ["title"] = last.Title,
            ["hint"] = last.Hint,
            ["frames"] = 2,
            ["steps"] = steps,
        };
    }

    /// <summary>
    /// 弹一个示例对话框给截图用。文案刻意用**真实场景**里最长的那几条
    /// （显卡模式的三选一最长），排版问题才藏不住。
    /// ⚠️ 这里只发不管结果：截图完成后进程直接退出，不需要有人点它。
    /// </summary>
    private static Task? OpenDialog(MainWindow window, string? kind) => kind switch
    {
        "confirm" => UiDialog.ConfirmAsync(window, "切换系统模式",
            "即将切换到「狂暴模式」\n\n"
            + "这会向 EC 的 APMD 寄存器下发 0x00，并同步切换 Windows 电源计划「高性能」。",
            "切换", "取消"),
        // 已验证机型的确认框：只有正文（不带免责声明、不勾选），换行挤不挤只能看图判断。
        // 文案直接取 GfxPrompt 那份（同一个方法），别在这里抄第二遍。
        "gfx-confirm" => GfxPrompt.ConfirmAsync(window, "集显输出", "独显直连",
            verified: true, deviceName: "隐星 G16 Pro", acknowledged: false),
        // 未适配机型、这台还没勾选承认过：警告块 + 免责声明 + 勾选门，卡片最高的一版
        // （撑出窗口 / 勾选框把主按钮挤歪 / 免责声明挤成一行，都只能看图发现）。
        "gfx-confirm-unverified" => GfxPrompt.ConfirmAsync(window, "独显直连", "混合输出",
            verified: false, deviceName: "神舟S8", acknowledged: false),
        // 同一台机器、已经勾选承认过（备忘里 ack=true）：没有勾选门
        "gfx-confirm-unverified-proven" => GfxPrompt.ConfirmAsync(window, "独显直连", "混合输出",
            verified: false, deviceName: "神舟S8", acknowledged: true),
        "choose" => UiDialog.ChooseAsync(window, "显卡模式已写入 EC",
            "已写入 EC：模式 2 · 独显直连\n"
            + "显示输出将在下次开机时由固件切换（与原厂一致），\n"
            + "重启前不会发生变化。\n\n"
            + "· 立即重启：立即重启电脑\n"
            + "· 稍后重启：本次不执行任何操作，稍后自行重启\n\n"
            + "已写入的值不会丢失，重启后生效。",
            [
                ("now", "立即重启", true, false),
                ("later", "稍后重启", false, false),
            ]),
        // 关于页「清理」的三选一：正文里有采集包 + 档案两份文件清单，是三选一里**最高**的一版
        // （多一段目录清单就顶出窗口的排法只能靠看图发现）。
        "clear-profiles" => UiDialog.ChooseAsync(window, "清理日志，还是连采集包/档案一起清？",
            "日志：21 个文件，合计 1.2 MB（其中区间导出 14 个）。\n"
            + "会删掉 logs 目录里的三类文件：当天与历史日志（cc-*.log）、轮转旧档（cc-*.old.log）、"
            + "区间记录导出（capture-*.log）。正在写的那份当天日志也会被清掉，随后立刻新建一份空的继续写。\n\n"
            + "采集包：6 个，合计 336 KB（logs\\adopt-*.json 与同名 .txt —— 「一键采集」生成、要发给作者的那份）\n"
            + "  · adopt-G16-Pro-20261108-140101.json\n  · adopt-G16-Pro-20261108-140101.txt\n"
            + "  · adopt-G16-Pro-20261108-150117.json\n  · adopt-G16-Pro-20261108-150117.txt\n"
            + "  · 另有 2 个\n\n"
            + "机型档案：2 个，合计 12.4 KB（一键采集给本机存的温度/转速偏移）\n"
            + "  · quanta-nl5.json\n  · my-machine.json\n"
            + "删掉后要重启控制中心才会回落到内置档案；重启之前仍在用内存里那份。\n\n"
            + "删除后都不可恢复。",
            [
                ("logs", "只清日志", true, false),
                ("all", "全部清掉", false, true),
                ("cancel", "取消", false, false),
            ]),
        // 「一键采集」开始前的原厂门槛：三态各一版（正文是三~四段 + 三颗按钮，
        // 第一段就是长句 —— 换行挤不挤只能看图）。文案直接取 VendorPrompt 那份，
        // 别在这里抄第二遍。
        "vendor-notrunning" => VendorPrompt.ShowAsync(window, VendorUiState.NotRunning, writes: true),
        // 卸载了原厂的机器：正文换成"少哪三项"，也不再摆「跳过引导」（没有可跳的东西）。
        "vendor-notinstalled" => VendorPrompt.ShowAsync(window, VendorUiState.NotRunning, writes: true,
                                                        presence: QControl.Core.Devices.VendorPresence.Absent),
        // 卸载没删干净（入口残留在、exe 没了）：说法要和"没装"分开 —— 用户会去设置页找那个"还在"的原厂。
        "vendor-stale" => VendorPrompt.ShowAsync(window, VendorUiState.NotRunning, writes: true,
                                                 presence: QControl.Core.Devices.VendorPresence.Stale),
        "vendor-nowindow" => VendorPrompt.ShowAsync(window, VendorUiState.NoWindow, writes: true),
        "vendor-ready" => VendorPrompt.ShowAsync(window, VendorUiState.WindowReady, writes: true),
        "vendor-readonly" => VendorPrompt.ShowAsync(window, VendorUiState.WindowReady, writes: false),
        // 退两次都被拉回来那一屏：只有"掐自启"和"算了"两颗按钮 —— 正文要一次说清
        // "抑制只管下次开机、当前进程可能还在跑"，否则用户会以为点了就万事大吉。
        "vendor-stuck" => VendorPrompt.ShowStuckAsync(window),
        // 「更新说明」弹窗：正文取我们发版时真实会写的版式（分节 + 每条一行 + 附件列表 +
        // 折叠说明 + 末尾 compare 链接）。链接认不认、长句折得好不好看，只能靠这张图。
        // 这一版演的是**隔了两个版本**的样子：两节各带一段 `## 下载`，用来核对附件列表
        // 确实没进弹窗（只画 `## 更新内容` 那一节）。
        "notes" => ReleaseNotesDialog.ShowAsync(window, "更新内容 · 0.3.0",
            "从 0.1.0 到 0.3.0，共 2 个版本的更新",
            [
                new ReleaseNotesDialog.NotesSection("0.3.0 · 2026-11-29 发布",
            """
            ## 更新内容

            ### 新增

            **侧栏新版本提示.** 检测到新版本时，侧栏「关于」图标右上角挂一颗点，跨页看得见。

            **更新说明弹窗.** 发布公告不再压成一行省略号：分节、列表、链接都按正文排出来。

            ### 改进

            **关于页.** 版本号与「检查更新」同一行；长说明只占一行，悬停看全文。

            ## 下载

            - **Windows 安装版** — [QControl-0.3.0-setup-win-x64.exe](https://example.com/setup.exe)（推荐）
            - **Windows 绿色版** — [QControl-0.3.0-portable-win-x64.zip](https://example.com/portable.zip)（免安装）

            <details><summary><strong>首次启动与其他说明</strong></summary>

            ### 首次启动

            第一次打开会请求一次管理员权限（写 EC、读 MSR 都需要）。安装版会顺带装好 PawnIO 驱动。

            </details>

            **完整变更**：https://github.com/czyj1145/Q-Control/compare/v0.2.0...v0.3.0
            """,
                    "https://github.com/czyj1145/Q-Control/releases/tag/v0.3.0"),

                new ReleaseNotesDialog.NotesSection("0.2.0 · 2026-11-14 发布",
            """
            ## 更新内容

            ### 修复

            **日志清理.** 清理前先摆出「删几个文件、多大」，采集包与机型档案默认不动。

            **曲线接管.** 切回自动时不再沿用上一次的手动占空比。
            """,
                    "https://github.com/czyj1145/Q-Control/releases/tag/v0.2.0"),
            ]),
        // 自动更新装完/没装成那张结果卡：真机上只有升级时才出现，截图模式单独留个入口
        // （否则每次改卡片样式都得真升一次版本才能看图）。
        "update-done" => UiDialog.UpdateResultAsync(window, true, "0.2.14", null, askStar: true),
        "update-failed" => UiDialog.UpdateResultAsync(window, false, "0.2.13", "安装包校验失败：SHA256 不匹配"),
        // 自动化规则弹窗：列表（含生效态）与编辑表单各拍一张，版式问题只能看图发现
        "automation" => AutomationDialog.ShowAsync(window, new LocalApi(null)),
        "automation-edit" => AutomationDialog.ShowAsync(window, new LocalApi(null), openEditor: true),
        _ => null,
    };

    /// <summary>自动化规则弹窗的演示电源计划（只给截图用，不读系统、不写配置）。</summary>
    private static QControl.App.Http.Contract.PowerPlansDto AutomationDemoPlans() => new()
    {
        Active = "381b4222-f694-41f0-9685-ff5bb260df2e",
        Plans =
        [
            new QControl.App.Http.Contract.PowerPlansPlansItemDto
            {
                Guid = "381b4222-f694-41f0-9685-ff5bb260df2e", Name = "平衡",
            },
            new QControl.App.Http.Contract.PowerPlansPlansItemDto
            {
                Guid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", Name = "高性能",
            },
            new QControl.App.Http.Contract.PowerPlansPlansItemDto
            {
                Guid = "a1841308-3541-4fab-bc81-f71556f20b4a", Name = "节能",
            },
        ],
    };

    /// <summary>自动化规则弹窗的演示配置（只给截图用，不写配置、不碰硬件）。</summary>
    private static QControl.App.Http.Contract.AutomationDto AutomationDemo() => new()
    {
        Ok = true,
        Enabled = true,
        ActiveRuleId = "game",
        LastEvent = "18:02:41 apply game",
        Rules =
        [
            new QControl.App.Http.Contract.AutomationRuleDto
            {
                Id = "game",
                Name = "打游戏",
                Enabled = true,
                When = new QControl.App.Http.Contract.AutomationRuleWhenDto
                {
                    Ac = "plugged",
                    Processes = ["Game.exe"],
                    Foreground = ["Game.exe"],
                    BatteryMin = 20,
                    BatteryMax = 90,
                    CpuTempOver = 80,
                    GpuTempOver = 75,
                    TempHoldS = 10,
                },
                Then = new QControl.App.Http.Contract.AutomationRuleThenDto
                {
                    Mode = "game",
                    Brightness = 80,
                    CpuConfig = "c2",
                    PowerPlan = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
                    FanProfile = "game",
                },
                Restore = true,
            },
            new QControl.App.Http.Contract.AutomationRuleDto
            {
                Id = "movie",
                Name = "电池看片",
                Enabled = true,
                When = new QControl.App.Http.Contract.AutomationRuleWhenDto
                {
                    Ac = "unplugged",
                    Processes = ["PotPlayerMini64.exe", "vlc.exe"],
                },
                Then = new QControl.App.Http.Contract.AutomationRuleThenDto
                {
                    Mode = "office",
                    Brightness = 40,
                    CpuConfig = "c1",
                    PowerPlan = "381b4222-f694-41f0-9685-ff5bb260df2e",
                    FanProfile = "ec",
                },
                Restore = true,
            },
            new QControl.App.Http.Contract.AutomationRuleDto
            {
                Id = "render",
                Name = "渲染跑满",
                Enabled = false,
                When = new QControl.App.Http.Contract.AutomationRuleWhenDto { Ac = "any", Processes = ["Blender.exe"] },
                Then = new QControl.App.Http.Contract.AutomationRuleThenDto
                {
                    Mode = "beast",
                    CpuConfig = "c3",
                },
                Restore = false,
            },
        ],
    };

    /// <summary>渲染窗口的**内容根**（无边框窗口里 = 整个界面）。</summary>
    private static void Save(Window window, string path, bool popup = false)
    {
        if (window.Content is not FrameworkElement content)
            throw new InvalidOperationException("窗口没有内容根");

        var w = (int)Math.Ceiling(content.ActualWidth);
        var h = (int)Math.Ceiling(content.ActualHeight);
        if (w <= 0 || h <= 0) throw new InvalidOperationException($"内容尺寸异常 {w}x{h}");

        var bitmap = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(content);

        var folder = Path.GetDirectoryName(Path.GetFullPath(path));
        if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(path);
        encoder.Save(stream);

        // 展开的下拉框是**独立 Popup 窗口**，不在主窗口的视觉树里 —— 上面那张图拍不到它。
        // 单独渲它的 Child 存成 .popup.png，灰掉的那两项才看得见。
        if (!popup || FindOsdCombo(window) is not { } combo) return;

        var layer = Descendants(combo).OfType<Popup>().FirstOrDefault(p => p.IsOpen)?.Child as FrameworkElement;
        if (layer is null)
        {
            Console.WriteLine(Loc.T("[shot] 下拉层没打开（没找到 Popup）"));
            return;
        }

        var pw = (int)Math.Ceiling(layer.ActualWidth);
        var ph = (int)Math.Ceiling(layer.ActualHeight);
        if (pw <= 0 || ph <= 0)
        {
            Console.WriteLine(Loc.T($"[shot] 下拉层尺寸异常 {pw}x{ph}"));
            return;
        }

        var popupBitmap = new RenderTargetBitmap(pw, ph, 96, 96, PixelFormats.Pbgra32);
        popupBitmap.Render(layer);
        var popupPath = Path.ChangeExtension(path, ".popup.png");
        var popupEncoder = new PngBitmapEncoder();
        popupEncoder.Frames.Add(BitmapFrame.Create(popupBitmap));
        using var popupStream = File.Create(popupPath);
        popupEncoder.Save(popupStream);
        Console.WriteLine(Loc.T($"[shot] 下拉层 {popupPath} ({pw}x{ph})"));
    }

    /// <summary>
    /// 把「FN 提示条」下拉框里四项的可用状态打到控制台（只给 `--fake-vendor` 截图用）。
    ///
    /// 为什么需要它：下拉展开是**独立 Popup 窗口**，`RenderTargetBitmap` 只渲窗口内容，
    /// 拍不到那四行；而"原厂不在时前两项还能不能点"正是这次截图要验的东西。
    /// 图片能证明文案与选中项，能不能点只能靠这行文字。
    /// </summary>
    private static void DumpOsdOptions(DependencyObject root)
    {
        if (FindOsdCombo(root) is not { } cb)
        {
            Console.WriteLine(Loc.T("[shot] 没找到「FN 提示条」下拉框（这一页没加载？）"));
            return;
        }

        var items = cb.Items.OfType<ComboBoxItem>().ToList();
        Console.WriteLine(Loc.T("[shot] FN 提示条选项："));
        foreach (var item in items)
            Console.WriteLine($"[shot]   {item.Content,-8} tag={(string?)item.Tag,-18} enabled={item.IsEnabled}");
    }

    private static ComboBox? FindOsdCombo(DependencyObject root)
    {
        foreach (var cb in Descendants(root).OfType<ComboBox>())
        {
            if (cb.Items.OfType<ComboBoxItem>().Any(i => (string?)i.Tag == OsdModes.Vendor))
                return cb;
        }
        return null;
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject root)
    {
        var n = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            yield return child;
            foreach (var d in Descendants(child)) yield return d;
        }
    }
}
