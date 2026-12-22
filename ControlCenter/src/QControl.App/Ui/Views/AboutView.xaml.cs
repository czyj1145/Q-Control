using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QControl.App.Http;
using QControl.App.Http.Contract;
using QControl.Core.Text;
using QControl.Core.Updates;

namespace QControl.App.Ui.Views;

/// <summary>
/// 关于页：关于作者 / 应用信息 / 日志。
///
/// 数据是**切页时拉一次**（800ms 防抖：连点两次导航
/// 不会发两次请求）+ 每次写操作后对齐一次。区间记录的计时按后端给的 since 自己数
/// （每秒一跳，写成"37 秒"那种会跳变的样子就没法看）。
///
/// 唯一例外是日志卡的两格记录状态：**页面可见时每 2 秒对一次**（<see cref="_pollTimer"/>）——
/// 自动档会自己开一段、自己收一段，只靠切页拉一次就会挂着早就不成立的状态。
///
/// 写口五个，全不碰 EC：
///   · 日志总开关 → <c>/api/app/settings {log_enabled}</c>（关了就**根本不再写**，重启后仍关）；
///   · 区间记录开始/结束（同一颗按钮两态）→ <c>/api/app/log/capture/start|stop</c>；
///   · 自动记录开关与触发温度 → <c>/api/app/settings</c>；
///   · 清理日志 → <c>/api/app/log/clear</c>（**先弹确认框摆出删几个、多大**，删除不可逆）；
///     有采集包或本机机型档案时确认框是三选一：只清日志 / 都清 / 取消 ——
///     采集包（`packs:false`）与档案（`profiles:false`）默认**都不动**：
///     前者要发给作者，后者删了要重启才回落内置档案；
///   · 打开目录 → <c>/api/app/log/open</c>。
/// </summary>
public partial class AboutView : UserControl
{
    /// <summary>作者主页地址。**要改链接只改这里**（与 README 顶部两颗星标 badge 一致）：
    /// GitHub 与 Gitee 双仓同步，同一个 repo 名 Q-Control、同一个账号 czyj1145；
    /// 地址填错或留空 ⇒ 界面画成不可点的「待补充」，绝不"点了没反应"。</summary>
    private static readonly Dictionary<string, string> AuthorLinks = new(StringComparer.Ordinal)
    {
        ["github"] = "https://github.com/czyj1145/Q-Control",
        ["gitee"] = "https://gitee.com/czyj1145/Q-Control",
        ["bilibili"] = "https://space.bilibili.com/439446505",
    };

    private readonly LocalApi _api;
    private readonly DispatcherTimer _capTimer;

    /// <summary>两格记录状态的对时器（2 秒一次）。自动档**什么时候开一段 / 什么时候收**
    /// 都不是用户点的，只在切页时拉一次 `about` 就永远停在那一帧 —— 会写出"记录中 12:31"
    /// 这种早就不存在的状态。进程内读快照，不起请求。</summary>
    private readonly DispatcherTimer _pollTimer;

    /// <summary>「已运行」每秒往后走一格（数据只在切页时拉一次，见 RenderUptime）。</summary>
    private readonly DispatcherTimer _uptimeTimer;
    private long _upBaseSec = -1;         // 后端快照里的 uptime_s
    private long _upBaseTick;             // 拿到那份快照时的 Environment.TickCount64

    // 应用信息四行（全站通用的 KvRow / KvValue，别再单独做小号）。
    // 「版本」不在这里 —— 它跟着「检查更新」搬到左边作者卡底部了（见 UpdateRow）。
    private readonly TextBlock _devValue;
    private readonly TextBlock _portValue;
    private readonly TextBlock _startedValue;
    private readonly TextBlock _uptimeValue;

    // 硬件防护三行（能力 / 活动告警 / 最近一条）
    private readonly TextBlock _guardCapValue;
    private readonly TextBlock _guardActiveValue;
    private readonly TextBlock _guardLastValue;
    private readonly TextBlock _guardWriteValue;

    private bool _capActive;
    private bool _capAuto;
    private DateTime _capSince;
    private bool _busy;

    /// <summary>最新一份崩溃现场文件名（关于页「崩溃现场」行用；null = 没有）。</summary>
    private string? _crashFile;

    /// <summary>日志此刻能不能记（总开关开着 **且** 文件写得进去）；由 <see cref="ApplyLogGate"/> 维护。
    /// 只影响「开始记录」这类会写日志的控件是否可点。</summary>
    private bool _logReady = true;

    /// <summary>回写触发温度滑块真值时闸住 ValueChanged（否则拉一次数据就写一次盘）。</summary>
    private bool _autoTempSyncing;

    /// <summary>拖滑块时的防抖：停手 350ms 才写一次（每格都发会把 presets.log 写爆）。</summary>
    private DispatcherTimer? _autoTempTimer;

    internal AboutView(LocalApi api)
    {
        _api = api;
        InitializeComponent();
        UiKit.ApplyCardGap(CardGrid);
        _adoptSegs = [AdoptSeg1, AdoptSeg2, AdoptSeg3, AdoptSeg4];

        // 最近日志那块是个内层 ScrollViewer，滚轮会被它吃掉 —— 鼠标停在日志上就滚不动整页。
        // 用户要的是滚轮一律滚整页：把 PreviewMouseWheel 转给外层页面 Scroll，并拦下原事件。
        // 日志框内容仍可用右侧滚动条单独看（TailScroll 的滚动条没动）。
        TailScroll.PreviewMouseWheel += (_, e) =>
        {
            if (Keyboard.Modifiers != ModifierKeys.None) return;   // Ctrl+滚轮等交给原控件
            var redirected = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
            {
                RoutedEvent = UIElement.MouseWheelEvent,
            };
            Scroll.RaiseEvent(redirected);
            e.Handled = true;
        };

        _devValue = MakeInfoRow(Loc.T("机型"));
        _portValue = MakeInfoRow(Loc.T("监听端口"));
        _startedValue = MakeInfoRow(Loc.T("启动时间"));
        _uptimeValue = MakeInfoRow(Loc.T("已运行"));

        // 五行在卡里铺开（与总览的两张读数卡、系统页的电池/运行状态卡同一套分布规则）。
        // 不加就是"五行挤在上半截、下面空一大块"，留白节奏不统一。
        UiKit.EnableSpaceEvenly(InfoKv, minGap: 8, maxGap: 26);

        // 硬件防护三行：能力检测 / 活动告警 / 最近一条（数据来自 GET /api/guard）
        _guardCapValue = MakeInfoRow(Loc.T("防护能力"), GuardKv);
        _guardActiveValue = MakeInfoRow(Loc.T("活动告警"), GuardKv);
        _guardLastValue = MakeInfoRow(Loc.T("最近告警"), GuardKv);
        // 「程序在等什么、还剩多久」必须写出来：MSR 写入后要稳定 60 秒才确认，
        // 这段时间里崩溃会自动回退 —— 用户得看得见这个窗口。
        _guardWriteValue = MakeInfoRow(Loc.T("写入确认"), GuardKv);
        UiKit.EnableSpaceEvenly(GuardKv, minGap: 8, maxGap: 26);

        // 区间计时：记录中每秒刷一次「正在记录 mm:ss」
        _capTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _capTimer.Tick += (_, _) => RenderCapStateText();

        // 记录状态对时（手动 / 自动两格）：2 秒一次，后台优先级，只改几行字
        _pollTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _pollTimer.Tick += (_, _) => SyncCapture();

        // 「已运行」的秒表（与上面那个分开：区间计时只在记录中跑，这个要一直跑）
        _uptimeTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _uptimeTimer.Tick += (_, _) => RenderUptime();

        // 触发温度滑块：点轨道直接跳
        AutoTempSlider.IsMoveToPointEnabled = true;
        AutoTempSlider.ValueChanged += AutoTemp_Changed;

        RenderAuthorLinks();

        Loaded += (_, _) =>
        {
            LoadAbout();                 // 记录中时会把 _capTimer 接回来
            LoadUsage();
            LoadGuard();
            // 更新状态是纯内存快照（不发请求），直接读；正在查就把轮询接上
            RenderUpdate(_api.Update());
            _uptimeTimer.Start();
            _pollTimer.Start();
            if (_adoptBusy)                 // 采集中切回来：真实阶段进度接着走
            {
                AdoptProgressBox.Visibility = Visibility.Visible;
                RenderAdoptProgress(Math.Max(1, _api.AdoptStep), _api.AdoptStage);
                StartAdoptPoll();
            }
        };

        // 页被移出可视树就**把六块表全停了**（页面是缓存复用的，只停两块的话
        // 更新轮询 / 区间计时 / 采集进度会继续 Tick 并改已卸载的控件）。
        // 不置 null：切回来时 Loaded 会按当前状态把它们接上。
        Unloaded += (_, _) =>
        {
            _uptimeTimer.Stop();
            _pollTimer.Stop();
            _capTimer.Stop();
            _autoTempTimer?.Stop();
            _adoptPoll?.Stop();
            _updatePoll?.Stop();
        };
    }

    // ================================================================ 构建

    /// <summary>
    /// 应用信息一行 —— 就是全站那套读数行（<see cref="UiKit.MakeKv"/> 的 KvRow / KvLabel / KvValue）。
    ///
    /// ⚠️ 别再造一套「关于页专用」的小号读数行：11.5/12 号字 + 值加粗 + hover 提亮，
    ///    跟系统页、总览页的 12.5/14 摆在一起就是"这张卡小一号"。
    ///    这里不用 MakeKv 只因为机型名会很长，要 Auto + * 两列把值右对齐并允许截断。
    /// </summary>
    private TextBlock MakeInfoRow(string label, Panel? host = null)
    {
        var line = new Border { Style = (Style)FindResource("KvRow") };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("KvLabel") });
        var value = new TextBlock
        {
            Text = Loc.T("读取中…"),
            Style = (Style)FindResource("KvValue"),
            HorizontalAlignment = HorizontalAlignment.Right,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(value, 1);
        grid.Children.Add(value);
        line.Child = grid;
        (host ?? InfoKv).Children.Add(line);
        return value;
    }

    /// <summary>三颗外链按钮：地址空/不合法 ⇒ 降透明度 + 「待补充」徽章（.lnkbtn.off 的语义）。</summary>
    private void RenderAuthorLinks()
    {
        SetupLink(GithubButton, Loc.T("GitHub 仓库"), AuthorLinks["github"]);
        SetupLink(GiteeButton, Loc.T("Gitee 仓库"), AuthorLinks["gitee"]);
        SetupLink(BiliButton, Loc.T("B 站主页"), AuthorLinks["bilibili"]);
    }

    private void SetupLink(Button button, string label, string url)
    {
        var ok = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == "https";
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        line.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        if (!ok)
        {
            var tag = new TextBlock
            {
                Text = Loc.T("待补充"),
                FontSize = 10,
                VerticalAlignment = VerticalAlignment.Center,
            };
            tag.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
            line.Children.Add(new Border
            {
                Style = (Style)FindResource("CardTag"),
                Padding = new Thickness(7, 1, 7, 1),
                Margin = new Thickness(7, 0, 0, 0),
                Child = tag,
            });
            button.IsEnabled = false;
            button.ToolTip = label + Loc.T("：地址还没填（填好 AboutView 的 AuthorLinks 就生效）");
        }
        else
        {
            // ↗ 只是"会在浏览器打开"的提示，不是图标（Icons.cs 里没有品牌图标，别硬画）；
            // 只在可点时出现 —— 待补充的按钮挂个外链箭头会自相矛盾。
            line.Children.Add(new TextBlock
            {
                Text = "↗",
                Margin = new Thickness(5, 0, 0, 0),
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
                Opacity = 0.75,
            });
            button.Tag = uri!.ToString();
            button.ToolTip = label + "：" + uri;
        }
        button.Content = line;
    }

    private void Link_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url } || url.Length == 0) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            // 浏览器可能被静默拦截（企业策略 / 默认浏览器没设），给一句反馈，别让人以为按钮坏了
            Toast(Loc.T("已在浏览器打开 ") + Humanize.ShortUrl(url), true);
        }
        catch (Exception ex)
        {
            Toast(Loc.T("打不开浏览器：") + ex.Message, false);
        }
    }

    // ================================================================ 机型适配
    //
    // 给**别的广达机型**用户留的出口。**一次采集做完两件事**（2026-11-08）：
    //   · 读：多帧采样（偏移按 G16 Pro 标定）→ 本机档案；
    //   · 写：性能档 APMD 逐值写入读回 + 键盘背光换档读回（写前读原值、写完恢复）。
    // 以前这两半分在两次采集里，中间还要求用户自己去设置页开总闸试写 —— 三跳，
    // 绝大多数人走到第二跳就散了，于是采集包里永远只有"读"的证据，那台机器就永远适配不了。
    //
    // 三个入口：
    //   · 一键采集 → POST {adopt:true, save:true, probe:true}，**先过原厂门槛**（没开就提醒打开、
    //     开着但界面关着就提醒打开界面，见 Ui/VendorPrompt），**再弹一次确认**（会写 EC）；
    //   · 只读采集 → 同一条接口 probe:false：一个字节都不写，所以不弹确认（但一样过原厂门槛 ——
    //     引导那一段是性能档 / 分区 / 槽位 / 转速的唯一来源，原厂没开就白采）；
    //   · 复制全文 → 只复制**刚才那一份**采集的人读全文（不再偷偷再采一次：
    //     以前它调 save:false 重新采一份，用户拿到的是"和发给我们的不一样"的另一份）。

    private bool _adoptBusy;

    /// <summary>
    /// 这一轮采集里用户按过「结束」。只用来决定**收尾怎么说**：
    /// 前 3 段结束 ⇒ 本轮作废（后端不写档案）；第 4 段结束 ⇒ 已抓到的写帧照常出档案。
    /// 两种都要说清，不能让状态行停在"采集中"。
    /// </summary>
    private bool _adoptStopping;
    private string? _adoptPackPath;
    private string? _adoptText;
    private string? _adoptIssueTitle;
    private string? _adoptIssueBody;
    private DispatcherTimer? _adoptPoll;

    /// <summary>四段进度的格子（构造时按 XAML 里的顺序填，别在这里 new 一堆 Border）。</summary>
    private Border[] _adoptSegs = [];

    /// <summary>这一轮是否包含「引导原厂」那一段（跳过引导 / 没装原厂时进度条只画 3 段）。</summary>
    private bool _adoptGuideExpected = true;

    /// <summary>跳过引导时的三段进度名（对应后端步号 1 采样 / 2 验证写入 / 4 生成档案）。</summary>
    private static readonly string[] NoGuideStepNames = ["采样", "验证写入", "生成档案"];

    /// <summary>已经启动脉动动画的那一段（-1 = 没有）。见 <see cref="PaintAdoptProgress"/>。</summary>
    private int _pulseStep = -1;

    private static int IntOf(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)d;
        }
        return 0;
    }

    private async void AdoptSave_Click(object sender, RoutedEventArgs e)
        // 引导观察给 150 秒：每一步都要在原厂界面里翻一下，60 秒常常不够。
        // 步骤走完会自己收尾（见 GuideWindow.Mark），所以放宽不会让用户干等。
        => await AdoptAsync(probe: true, observeSeconds: MachineObserve.GuidedSeconds);

    private async void AdoptReadonly_Click(object sender, RoutedEventArgs e)
        // 只读也带引导：引导那一段**一个字节都不写**（只 peek 缓冲区 + 读 status），
        // 但它是风扇分区/槽位/三档 APMD/转速的唯一来源。以前这里 observe:0，
        // 于是"不愿意让程序写 EC"的用户交上来的包永远只有温度偏移 —— 那台机器
        // 就永远差一半。不愿意写的人，恰恰最需要靠引导把语义补上。
        => await AdoptAsync(probe: false, observeSeconds: MachineObserve.GuidedSeconds);

    private async void AdoptEnable_Click(object sender, RoutedEventArgs e)
    {
        if (_adoptBusy) return;      // 采集还在跑：此刻的档案与配置都不完整

        var ok = await UiDialog.ConfirmAsync(
            this,
            Loc.T("按这次引导启用本机？"),
            Loc.T("按这次引导认出的能力打开 EC 写入，并重启加载新档案。\n\n")
            + Loc.T("这是照原厂写命令推出来的，没经作者复核：写错重启即可恢复，")
            + Loc.T("风扇写入仍只观察过、没自己试过。\n\n")
            + Loc.T("随时可在设置页「EC 控制」关掉。"),
            okText: Loc.T("启用并重启"),
            danger: true);
        if (!ok) return;

        // ⚠️ 别在 UI 线程上同步 POST（2026-12-10 审查）：这一条既落盘 model.json、
        //    又要过 EC 写入开关，慢起来就是整窗没反应 —— 与重启那一步同样放后台。
        var r = await Task.Run(() => _api.Post("/api/app/settings", new JsonObject { ["ec_enabled"] = true }));
        if (!r.Ok)
        {
            Toast(r.Why(Text(r.Raw?["error"]) ?? Loc.T("打开 EC 写入失败")), false);
            return;
        }

        // 与「重启生效」同一条路（零 UAC 任务代启），只是不再问第二次
        var restart = UiElevate.RestartElevated("about");
        switch (restart.Status)
        {
            case QControl.Hal.Sys.ElevateStatus.Started:
                Toast(Loc.T("已启用，正在重启加载新档案…"), true);
                break;
            case QControl.Hal.Sys.ElevateStatus.Cancelled:
                Toast(Loc.T("已启用 EC 写入，但重启被取消 —— 手动重开一次控制中心才会用上新档案"), false);
                break;
            default:
                Toast(Loc.T("已启用 EC 写入；重启失败：") + (restart.Detail ?? Loc.T("原因未知")), false);
                break;
        }
    }

    private void AdoptCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_adoptText is not { Length: > 0 })
        {
            Toast(Loc.T("先采集一次，再复制全文"), false);
            return;
        }
        try
        {
            Clipboard.SetText(_adoptText);
            Toast(Loc.T("已复制到剪贴板"), true);
        }
        catch (Exception ex)
        {
            Toast(Loc.T("复制失败：") + ex.Message, false);
        }
    }

    /// <summary>
    /// 「提交采集包」：打开新建 Issue 页，标题与摘要已经按这次采集填好 ——
    /// 采集包本身在资源管理器里已经选中，用户把它拖进正文就交完了。
    ///
    /// 为什么不做成"一键上传"：控制中心没有服务端，也**不该**为收一个文件开一条上行通道
    /// （那会把"只读本地、不外联"这条底线破掉，还得处理鉴权 / 配额 / 隐私）。所以这里
    /// 只做两步能做的事：把该说的话填好、把文件选好。**唯一要用户亲手做的是拖一次文件**
    /// —— 浏览器不允许网页替用户选本地文件，这一步谁也没法省。
    ///
    /// 没有 GitHub 账号 / 打不开浏览器时不要变成死路：正文会落到剪贴板，旁边还有
    /// 「复制全文」和系统日志目录，用户贴到任何渠道都能交（README 里也是这么写的）。
    /// </summary>
    private void AdoptSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (_adoptPackPath is not { Length: > 0 })
        {
            Toast(Loc.T("这次没写出采集包文件，没法提交（看提示行里的原因）"), false);
            return;
        }

        var url = QControl.App.Updates.UpdateChecker.GitHubRepo + "/issues/new"
                  + "?title=" + Uri.EscapeDataString(_adoptIssueTitle ?? Loc.T("[机型适配] 采集包"))
                  + "&body=" + Uri.EscapeDataString(_adoptIssueBody ?? "");

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

            // 顺手把正文留在剪贴板：GitHub 未登录时会跳登录页、预填的正文就丢了 ——
            // 那一步用户没法预防，我们至少让他能粘回来（提示里会说明，不做暗地里的搬运）。
            try { Clipboard.SetText(_adoptIssueBody ?? ""); } catch { /* 剪贴板被占着就算了 */ }

            Toast(Loc.T("已打开提交页：把刚选中的 .json 拖进去 —— 没有附件无法适配（摘要在剪贴板）"), true);
        }
        catch (Exception ex)
        {
            // 打不开浏览器就把该说的话留在剪贴板里（用户去哪都能交，别卡死在一步）
            try { Clipboard.SetText((_adoptIssueTitle ?? "") + "\n\n" + (_adoptIssueBody ?? "")); }
            catch { /* 剪贴板也被占着：至少下面的 toast 说了文件在哪 */ }
            Toast(Loc.T("打不开浏览器：") + ex.Message + Loc.T("（摘要已复制到剪贴板）"), false);
        }
    }

    /// <summary>
    /// 提交页正文。**只写适配需要的、且不含隐私的**：机型名、程序版本、采集结论、
    /// 文件名（不带完整路径 —— 路径里有用户名）。
    ///
    /// 未适配机型额外列三行**硬件实物**（2026-12-13）：风扇几把、键盘之外有没有独立灯珠、
    /// 键盘是不是分区背光。这三项 EC 永远自报不出来 —— 风扇只有"转起来才看得见的计数"，
    /// Logo / 尾灯是否物理存在、分区边界都在机身上。以前正文只问"原厂能不能调风扇"，
    /// 作者接到包仍得回帖追问一轮，或者把一个不存在的灯写进档案（机械师曙光16 那次靠用户
    /// 口头确认）。已适配机型不谈这些：那台机器的档案已经定稿，这一份包只用于回归对照。
    /// </summary>
    private static string IssueBody(JsonObject? raw, bool probe, bool layoutVerified,
                                    QControl.Core.Devices.VendorPresence presence, bool trusted)
    {
        var name = Text(raw?["name"]);
        var samples = raw?["samples"]?.ToJsonString() ?? "?";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("**机型**：" + (name is { Length: > 0 } n ? n : "（见采集包）"));
        sb.AppendLine("**程序**：Q-Control " + AppState.AppVersion);
        sb.Append(Loc.T("**采集**：")).Append(samples).Append(Loc.T(" 帧采样 · "))
          .Append(layoutVerified ? Loc.T("偏移按隐星 G16 Pro 标定") : Loc.T("偏移没标定（见采集包）"));
        sb.AppendLine();

        if (!probe) sb.AppendLine("**写入**：这次是只读采集，没有验证写入。");
        else
        {
            var perf = raw?["writes_verified"]?["perf"] is JsonNode p && p.GetValue<bool>();
            var light = raw?["writes_verified"]?["backlight"] is JsonNode b && b.GetValue<bool>();
            var skip = Text(raw?["probe_skip"]);
            sb.Append("**写入**：").AppendLine(skip is { Length: > 0 }
                ? Loc.T("没验（") + skip + "）"
                : Loc.T($"性能档 {(perf ? "读回一致" : "没对上")} / 键盘背光 {(light ? "读回一致" : "没对上")} / 风扇按设计未验证"));
        }

        if (!trusted)
        {
            // 先把程序这边认到的路数摆出来（没有就不编），再列机身实物。
            // 2026-12-20：硬件问卷在引导小窗里当场问、答案进采集包。正文只**转述**答案，
            // 没答的才退回旧问句 —— 不再让作者拿到包还得回帖追问一轮（issue #15 就是卡在这）。
            var seen = IntOf(raw?["fan_rpm"]?["count"]);
            var declared = IntOf(raw?["fan_rpm"]?["declared"]);
            var fanLine = seen > 0 ? Loc.T($"EC 采样看到 {seen} 路") : Loc.T("没认出风扇路数");
            if (declared > 0 && declared != seen) fanLine += Loc.T($"、档案声明 {declared} 路");

            var answers = raw?["hardware_answers"] as JsonObject;
            string Answer(string id) => answers?[id] is JsonNode v && v.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? Text(answers[id]) ?? "" : "";

            sb.AppendLine();
            sb.AppendLine("**硬件实物**（EC 不会自报，决定档案怎么写）：");
            var hf = Answer("fans");
            sb.AppendLine("- 风扇：" + (hf.Length > 0
                ? hf + (seen > 0 ? Loc.T($"（EC 采样看到 {seen} 路）") : "")
                : fanLine + Loc.T(" —— 机身实际有几把？含不归 EC 管的那把（电源 / 侧出风）。")));
            var hl = Answer("lights");
            sb.AppendLine("- 灯：" + (hl.Length > 0 ? hl
                : Loc.T("键盘之外有没有 Logo 灯 / 尾灯？（可多选）")));
            var hk = Answer("keyboard");
            sb.AppendLine("- 键盘分区：" + (hk.Length > 0 ? hk
                : Loc.T("背光有没有分区（A/B/C 三区各一色），还是整块同色？")));
            var hkc = Answer("keyboard_color");
            // 只有"没有分区（整块同色）"才需要答单区调色；有分区 / 没背光不适用，别再追问。
            var kbNoZones = hk == QControl.Core.Devices.AdoptGuide.HardwareNoZones;
            sb.AppendLine("- 单区调色：" + (hkc.Length > 0
                ? hkc
                : hk.Length == 0 || kbNoZones
                    ? Loc.T("没分区（单区）的键盘能不能调色？")
                    : Loc.T("不适用（不是单区键盘）")));
            var hv = Answer("vendor_fan");
            sb.AppendLine("- 原厂自定义风扇：" + (hv.Length > 0 ? hv
                : presence == QControl.Core.Devices.VendorPresence.Installed
                    ? Loc.T("ControlCenter 里有没有自定义风扇（手动拉转速 / 自定义曲线）？")
                    : Loc.T("这台机器没装原厂控制中心（或只卸载了一半），自定义风扇 / 分区 / 槽位没法对着原厂确认 —— 以前装过吗？")));
            var hg = Answer("gfx");
            sb.AppendLine("- 显卡模式：" + (hg.Length > 0 ? hg
                : Loc.T("原厂里能切几档显卡模式（混合 / 独显直连 / 集显）？")));
        }

        sb.AppendLine();
        // 这一句是硬要求：没有附件就没有逐帧证据，作者判不了 SKU 与偏移。
        // 别写成"可选"或给兜底渠道 —— 那会让人以为只贴摘要也能适配。
        sb.AppendLine("**采集包（必须上传，否则无法适配）**：`logs\\adopt-*.json` 已在本机资源管理器中选中，"
                      + Loc.T("把它拖到下面 —— 采集结论、逐帧采样、写命令的读回值都在这一个文件里，")
                      + Loc.T("正文里的摘要不足以核对 SKU 与偏移。"));
        return sb.ToString();
    }

    /// <summary>
    /// 采集前的确认现在由 <see cref="VendorPrompt"/> 一处负责（原厂门槛 + 会不会写 EC 合成一屏）。
    /// 分家的老写法留在这里只会变成两份文案，迟早走散。
    /// </summary>
    private async Task AdoptAsync(bool probe, int observeSeconds)
    {
        if (_adoptBusy) return;

        // 对话框期间就锁上：连点两次会叠两个遮罩，而后端只跑得了一个采集任务
        // （用户看到的是"我点了两次，只有一次出了结果"）。
        _adoptBusy = true;
        var restore = AdoptHint.Text;

        try
        {
            // ---- 采集前的那一道确认（2026-11-22 合并成一屏）----
            // 2026-12-06 起语义反过来：**先退出原厂**（EC 通道只能有一个主人），
            // 标定完再请用户打开它做引导。所以这里把"退出原厂"这个动作也交给它做。
            var gate = await VendorPrompt.AskAsync(this, probe, () => _api.VendorUi,
                () => Task.Run(() => _api.Post("/api/vendor/stop", new JsonObject())),
                () => Task.Run(() => _api.VendorInstallState),
                // 退两次还被拉回来时才有用：抑制它的开机自启，再退一次。
                // 只改"下次开机不回来"，不代用户卸载 —— 卸载是不可逆的外部动作。
                () => Task.Run(() => _api.Post("/api/app/settings",
                    new JsonObject { ["vendor_block_autostart"] = true })));
            if (gate == VendorGate.Cancel) return;
            if (gate == VendorGate.Blocked)
            {
                // 环境不允许，不是用户点错了：说清下一步，别让他以为采集失败了。
                Toast(Loc.T("原厂控制中心退不掉，采集没开始 —— 先抑制它的开机自启或结束它的进程，再试一次"), false);
                AdoptHint.Text = restore;
                return;
            }

            SetAdoptBusy(true);
            _adoptStopping = false;
            AdoptStopButton.IsEnabled = true;
            AdoptStopButton.Visibility = Visibility.Visible;
            // 上一轮的产物按钮必须先收掉：它们指向的是**上一次**的采集包/档案，
            // 这一轮还在跑的时候点「提交」「重启」等于拿旧结果当新结果用
            // （2026-11-13 用户实测：采集进行中这两颗按钮还能点）。
            AdoptEnableButton.Visibility = Visibility.Collapsed;
            AdoptSubmitButton.Visibility = Visibility.Collapsed;
            AdoptRestartButton.Visibility = Visibility.Collapsed;

            // 采集期间这行只说"要多久、现在可以做什么"；真正的阶段交给下面的分段进度
            // （一行字既当说明又当进度，用户得盯着它变才看得懂自己等到哪了）。
            AdoptState.Text = probe ? Loc.T("采集中（会写两次 EC）") : Loc.T("采集中（只读，不写 EC）");
            // 没装（或只卸载一半）时"中途会提示你打开原厂"是句空头承诺：那一步会被直接跳过。
            var installed = await Task.Run(() => _api.VendorInstallState)
                            == QControl.Core.Devices.VendorPresence.Installed;
            AdoptHint.Text = gate == VendorGate.SkipGuide || !installed
                ? Loc.T("全程约 2 分钟（不引导原厂，只采本机这一段）")
                : Loc.T("全程约 2 分半；中途会提示你打开原厂控制中心，照小窗点几步");
            // 跳过引导（自己点的或这台没装原厂）⇒ 进度条不出现「引导原厂」那一段。
            _adoptGuideExpected = gate != VendorGate.SkipGuide && installed && observeSeconds > 0;
            AdoptProgressBox.Visibility = Visibility.Visible;
            RenderAdoptProgress(1, Loc.T("读机型信息…"));
            StartAdoptPoll();

            var result = await Task.Run(() => _api.Post("/api/app/machine-report", new JsonObject
            {
                ["save"] = true,
                ["adopt"] = true,
                ["probe"] = probe,
                ["observe"] = gate == VendorGate.SkipGuide ? 0 : observeSeconds,
            }));

            if (!result.Ok)
            {
                var why = Text(result.Raw?["error"]);
                Toast(result.Why(why ?? Loc.T("采集失败")), false);
                // 用户在「结束」上主动停了：状态行要如实说"结束了"，不能停在"采集中"
                // （字还亮着他就以为还要等）；作废不写档案这件事后端已经在 error 里说了。
                AdoptState.Text = _adoptStopping ? Loc.T("已结束 · 本轮没写档案") : Loc.T("采集失败");
                AdoptHint.Text = restore;
                AdoptHint.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
                return;
            }

            var text = Text(result.Raw?["text"]) ?? "";
            if (text.Length == 0)
            {
                Toast(Loc.T("采集结果为空，请重启控制中心后再试"), false);
                AdoptHint.Text = restore;
                return;
            }
            _adoptText = text;

            // ---- 本机档案不一定写了：源码目录 / 已有已验证档案时会拒绝覆盖 ----
            var id = Text(result.Raw?["id"]) ?? Loc.T("档案");
            var verified = result.Raw?["layout_verified"]?.GetValue<bool>() == true;
            // 缺省按「写了」：旧后端没有这个键，别把一次成功的采集说成没写
            var written = true;
            if (result.Raw?["profile_written"] is JsonValue pv && pv.TryGetValue<bool>(out var pw))
                written = pw;
            // 采完要定位到**交付包**（logs\adopt-*.json），不是 devices\ 里那份档案：
            // 用户接下来要做的是"把文件发给我们"，发档案过来没有证据、复核不了。
            _adoptPackPath = Text(result.Raw?["pack"]);
            _adoptIssueTitle = Loc.T("[机型适配] ") + (Text(result.Raw?["name"]) ?? id) + Loc.T(" 采集包");
            _adoptIssueBody = IssueBody(result.Raw, probe, verified,
                                        await Task.Run(() => _api.VendorInstallState),
                                        _api.MachineTrusted);

            // 观察被跳过时一定要明说：用户等了引导弹窗却一次没出现，
            // 只说「已生成档案」会让人以为程序没让他操作就自己适配完了。
            // 四种跳过要分开说：原厂没跑（not_running）/ **这台没装原厂**（not_installed，
            // 去哪儿打开都没有）/ **只卸载了一半**（stale_entry，入口还在但 exe 没了）/
            // 用户自己在门槛上选了「跳过引导」。
            var skipped = Text(result.Raw?["observation"]?["skipped"]);
            var skippedKind = Text(result.Raw?["observation"]?["skipped_kind"]);
            var skipNote = skipped is { Length: > 0 }
                ? skippedKind switch
                {
                    "not_installed" => Loc.T("这台机器没装原厂控制中心，引导已跳过"),
                    "stale_entry" => Loc.T("原厂只卸载了一半（入口还在、程序没了），引导已跳过"),
                    _ => Loc.T("原厂控制中心没在运行，引导已跳过"),
                }
                : gate == VendorGate.SkipGuide ? Loc.T("已跳过引导")
                : null;
            Toast(skipNote is not null
                    // 完整采集的写验证照做了，缺的只是"看原厂怎么发命令"那半张纸：
                    // 一律说"只做了读取适配"会把写过的两次 EC 说成没做。
                    ? skipNote + (probe ? Loc.T("（写入验证已做，缺的是档位 / 分区 / 槽位）")
                                        : Loc.T("（这次只做了读取适配）"))
                    : written ? Loc.T($"已生成机型档案 {id}（重启后生效）")
                              : Loc.T("已生成采集包（本机档案没写，原因见报告）"),
                  skipNote is null);
            AdoptState.Text = skipNote is not null ? Loc.T("已采集 · 引导已跳过")
                : written ? Loc.T("已生成 ") + id : Loc.T("已生成采集包");
            var summary = AdoptSummary(result.Raw, probe, verified, written, _api.EcWritesAllowed);
            // 三种跳过（没跑 / 没装 / 只卸载一半）都在 skipNote 里，摘要都该带一句 ——
            // 以前只认"用户自己点的跳过引导"，后端跳过时摘要里一个字都没有。
            if (skipNote is not null) summary += Loc.T(" · 引导跳过");
            AdoptHint.Text = summary;
            AdoptHint.ToolTip = (result.Raw?["missing"] is JsonArray miss && miss.Count > 0)
                ? string.Join("\n", miss.Select(m => Text(m)))
                : null;
            // 没写档案 ⇒ 重启不会改变任何东西，别摆一颗点了没反应的「重启」按钮
            AdoptRestartButton.Visibility = written ? Visibility.Visible : Visibility.Collapsed;
            AdoptSubmitButton.Visibility = _adoptPackPath is { Length: > 0 }
                ? Visibility.Visible
                : Visibility.Collapsed;

            // 「启用本机」只在"档案真写进去了、而且引导确认过东西"时才摆：
            // 没确认任何能力就摆一颗"启用"，点下去只会打开一个什么都不多的总闸。
            var confirmed = IntOf(result.Raw?["guide"]?["confirmed"]);
            AdoptEnableButton.Visibility = written && confirmed > 0 && !_api.EcWritesAllowed
                ? Visibility.Visible
                : Visibility.Collapsed;

            // 让用户一眼看到刚生成的**报告**（而不是自己去 logs / ProgramData 里翻）
            RevealInExplorer(_adoptPackPath ?? (result.Raw?["files"] is JsonArray l && l.Count > 0
                ? Text(l[0]) : null));
        }
        catch (Exception ex)
        {
            // 异常路径以前什么都不写：提示行停在"正在采集…"，而 finally 已经把按钮放开了。
            // 结果就是"看着在采、其实早挂了"，还能反复再点（现场连点了三次）。
            Toast(Loc.T("采集中断：") + ex.Message, false);
            AdoptHint.Text = restore;
            AdoptHint.ToolTip = null;
            AdoptState.Text = Loc.T("采集失败");
        }
        finally
        {
            StopAdoptPoll();
            HideAdoptProgress();
            _adoptBusy = false;
            _adoptStopping = false;
            AdoptStopButton.IsEnabled = true;
            SetAdoptBusy(false);
        }
    }

    /// <summary>
    /// 采完那一行。只留四件事：**偏移（G16 Pro 标定）** → **写入验没验成** → **引导拿到几项** → **下一步**。
    /// 抓了几条写命令、风扇归属按 G16 Pro 标定，都在报告里 —— 提示行堆满六段，用户就不看了。
    /// </summary>
    private static string AdoptSummary(JsonObject? raw, bool probe, bool layoutVerified, bool profileWritten,
                                       bool writesOn)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(layoutVerified ? Loc.T("偏移按隐星 G16 Pro 标定") : Loc.T("偏移标定缺失（见报告）"));

        // 风扇转速单独报一句：它只在那一步真把风扇拉起来时才认得出（靠变速的形状），
        // 不说这句，用户会以为顺手做的那个动作没派上用场。
        var fans = IntOf(raw?["fan_rpm"]?["count"]);
        if (fans > 0) sb.Append(Loc.T($" · 风扇 {fans} 路"));

        if (!probe) sb.Append(Loc.T(" · 只读（没验写入）"));
        else
        {
            var perf = raw?["writes_verified"]?["perf"] is JsonNode p && p.GetValue<bool>();
            var light = raw?["writes_verified"]?["backlight"] is JsonNode b && b.GetValue<bool>();
            var skip = Text(raw?["probe_skip"]);
            sb.Append(skip is { Length: > 0 } ? Loc.T(" · 写入没验：") + skip
                : perf && light ? Loc.T(" · 写入读回一致")
                : perf || light ? Loc.T(" · 只有") + (perf ? Loc.T("性能档") : Loc.T("背光")) + Loc.T("读回一致")
                : Loc.T(" · 写入没对上（见报告）"));
        }

        // 观察跑了、但一步都没标 ⇒ 那 150 秒等于白采（性能档 / 背光 / 风扇全没结论）。
        // 这句必须说，否则用户只会看到"已生成档案"，不知道能力表为什么还是空的。
        if (raw?["observation"]?["skipped"] is JsonValue sv && sv.TryGetValue<string>(out var obsSkip)
            && obsSkip.Length > 0)
            sb.Append(Loc.T(" · 引导跳过"));
        else if (raw?["guide"] is JsonObject gv)
        {
            var confirmed = IntOf(gv["confirmed"]);
            sb.Append(confirmed > 0 ? Loc.T($" · 引导 {confirmed}/{IntOf(gv["total"])}")
                                    : Loc.T(" · 引导没拿到能力"));
        }
        else if (raw?["observation"] is not null)
            sb.Append(Loc.T(" · 引导 0/") + QControl.Core.Devices.AdoptGuide.Steps.Count + Loc.T(" 步"));

        sb.Append(profileWritten
            ? writesOn ? Loc.T(" · 重启后生效") : Loc.T(" · 重启后生效（点「启用本机」）")
            : Loc.T(" · 档案没写（见报告）"));
        return sb.ToString();
    }

    private void SetAdoptBusy(bool busy)
    {
        AdoptSaveButton.IsEnabled = !busy;
        AdoptReadonlyButton.IsEnabled = !busy;
        AdoptCopyButton.IsEnabled = !busy && _adoptText is { Length: > 0 };
        // 结果按钮同理：采集进行中一律不可点（它们指向上一轮的产物）
        AdoptSubmitButton.IsEnabled = !busy;
        AdoptRestartButton.IsEnabled = !busy;
        AdoptEnableButton.IsEnabled = !busy;
    }

    /// <summary>
    /// 采集期间每 300 ms 把**真实阶段**画成四段进度（后端在同一进程里报"走到第几段"，
    /// 见 <c>LocalApi.AdoptStep / AdoptStage</c>）。
    /// 为什么不是一根百分比条：总时长取决于机器（引导要用户手点），百分比编不出来，
    /// 编出来就是骗人 —— 项目规矩是宁可不显示，只把**段边界**摆出来。
    /// </summary>
    private void StartAdoptPoll()
    {
        if (!IsLoaded) return;      // 页面卸载后不许回读把计时器重新点着
        StopAdoptPoll();
        _adoptPoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _adoptPoll.Tick += (_, _) =>
        {
            // 后端还没报第一段（刚点下按钮的头几百毫秒）就先亮第 1 格，别让进度条空着
            var step = Math.Max(1, _api.AdoptStep);
            var stage = Loc.T(_api.AdoptStage);   // 后端阶段文本可能是中文，按当前界面语言翻
            var warn = false;

            var gv = _api.GuideView;
            // 引导走完时给一句明确的话，别让文字停在"照小窗做"
            if (gv?["finished"] is JsonValue fv && fv.TryGetValue<bool>(out var done) && done)
            {
                stage = Loc.T("步骤做完了，接着验证写入…");
                RenderAdoptProgress(step, stage);
                return;
            }

            // 观察是**固定窗口**：到点没标的步骤按"没做到"收尾。最后 15 秒必须在主界面上
            // 也说一遍（小窗可能被原厂窗口压住），并告诉他唯一的挽回办法是那颗「再等 60 秒」。
            var remaining = IntOf(gv?["remaining"]);
            if (gv?["phase"] is JsonValue pv && pv.TryGetValue<string>(out var phase)
                && phase == "observe" && remaining is > 0 and <= 15)
            {
                stage = Loc.T($"还剩 {remaining} 秒 —— 没点的按「没做到」算，要延长就点小窗「再等 60 秒」");
                warn = true;
            }

            RenderAdoptProgress(step, stage, warn);
        };
        _adoptPoll.Start();
    }

    /// <summary>
    /// 画四段进度。<paramref name="step"/> 是**后端报的第几段**（1..5），不是算出来的。
    /// 已走过的段压暗铺实色、当前段脉动、还没到的段保持轨道色 —— 一眼就能看出"走到哪、还剩几段"。
    /// </summary>
    private void RenderAdoptProgress(int step, string? stage, bool warn = false)
    {
        if (_adoptSegs.Length == 0) return;

        // 所有调用方传来的阶段文本都可能是后端中文原值（EcTimingProbe 等），统一在这里翻
        stage = Loc.T(stage);
        var names = (_adoptGuideExpected ? QControl.App.MachineAdopt.StepNames : NoGuideStepNames)
            .Select(Loc.T).ToArray();
        // 跳过引导时后端的第 3 步不存在（步号 1/2/4 映射到展示 1/2/3）
        var shownStep = _adoptGuideExpected ? step : Math.Min(step, names.Length);
        var segs = _adoptGuideExpected
            ? _adoptSegs
            : new[] { _adoptSegs[0], _adoptSegs[1], _adoptSegs[3] };

        // 段数跟着这一轮真的会走的步骤变（跳过引导时没有「引导原厂」那一段）
        if (AdoptSegGrid.ColumnDefinitions.Count != segs.Length)
        {
            AdoptSegGrid.ColumnDefinitions.Clear();
            for (var c = 0; c < segs.Length; c++)
                AdoptSegGrid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star),
                });
        }
        foreach (var s in _adoptSegs) s.Visibility = Visibility.Collapsed;
        for (var i = 0; i < segs.Length; i++)
        {
            segs[i].Visibility = Visibility.Visible;
            Grid.SetColumn(segs[i], i);
            segs[i].Margin = new Thickness(0, 0, i == segs.Length - 1 ? 0 : 3, 0);
        }

        for (var i = 0; i < segs.Length; i++)
        {
            var seg = segs[i];
            var n = i + 1;

            // ⚠️ 只在"当前段变了"时才清动画。这段进度每 300ms 轮询重画一次，
            //    旧写法每拍 `BeginAnimation(null)` + 新建 720ms `Forever` 动画 ⇒
            //    呼吸被每 300ms 掐断，看到的是 1↔0.85 闪跳（"当前段一直在闪"），
            //    还每秒白建三条动画时钟。
            var keepPulse = n == shownStep && _pulseStep == shownStep;
            if (!keepPulse)
            {
                seg.BeginAnimation(OpacityProperty, null);   // 清掉上一帧的脉动
                seg.Opacity = 1;
            }

            if (n < shownStep)
            {
                seg.SetResourceReference(Border.BackgroundProperty, "AccBrush");
                seg.Opacity = 0.5;                      // 走完的段：压暗，别和"正在做"抢眼
            }
            else if (n == shownStep)
            {
                seg.SetResourceReference(Border.BackgroundProperty, "AccBrush");
                // 脉动只在 0.85~1：当前格必须始终比"已完成"(0.5) 亮一档，
                // 否则慢一拍的时刻看起来就是两段一样的深蓝，分不清走到哪
                if (!keepPulse)
                    seg.BeginAnimation(OpacityProperty,
                        new DoubleAnimation(0.85, 1, TimeSpan.FromMilliseconds(720))
                        {
                            AutoReverse = true,
                            RepeatBehavior = RepeatBehavior.Forever,
                        });
            }
            else
            {
                seg.SetResourceReference(Border.BackgroundProperty, "LineBrush");
            }
        }

        _pulseStep = shownStep;
        var head = shownStep >= 1 && shownStep <= names.Length ? $"{shownStep}/{names.Length} {names[shownStep - 1]}" : "";
        // 引导那一段（第 3 段）把阶段文本挪到下面那行显眼的提示里（它带「还剩 N 秒」倒计时），
        // 进度行只留"3/4 引导原厂"—— 否则同一句倒计时会在两行里各显示一遍。
        var guideStage = _adoptGuideExpected && shownStep == 3;
        var stageGoesToHint = guideStage && stage is { Length: > 0 };
        AdoptProgressText.Text = stageGoesToHint
            ? head
            : stage is { Length: > 0 }
                ? head.Length > 0 ? head + " · " + stage : stage
                : head;
        AdoptProgressText.SetResourceReference(TextBlock.ForegroundProperty, warn ? "WarnBrush" : "DimBrush");

        // 第 3 段在等用户打开原厂：那一步的提示必须显眼（2026-12-06）。
        // 之前只写在进度行里，用户盯着进度条以为程序卡了 —— 而它正等着他去开原厂。
        // 提示行直接念后端交来的阶段文本：它自带「还剩 N 秒」倒计时（每半秒刷新），
        // 不用在这里解析字符串，也不会出现两行数字对不上。
        // ⚠️ 用户已经按了「结束」就不再改这行：否则"正在结束"会被改回"请打开原厂"。
        if (guideStage && !_adoptStopping)
        {
            AdoptHint.Text = stageGoesToHint
                ? stage!.TrimEnd('…')
                : Loc.T("现在请打开原厂控制中心，打开后自动继续");
            AdoptHint.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
        }

        // 标定阶段（1~2 段）原厂本该是关的：被计划任务/服务拉回来就当场给一颗按钮退掉。
        // 第 3 段反过来要它在跑，所以那时不显示。
        AdoptVendorButton.Visibility = shownStep is >= 1 and <= 2 && _api.VendorEcRunning
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>采集途中把原厂退掉（标定阶段它本不该在跑）。</summary>
    private async void AdoptVendorButton_Click(object sender, RoutedEventArgs e)
    {
        AdoptVendorButton.IsEnabled = false;
        try
        {
            var r = await Task.Run(() => _api.Post("/api/vendor/stop", new JsonObject()));
            Toast(r.Ok ? Loc.T("已退出原厂软件，采集继续") : r.Why(Loc.T("退出原厂软件失败")), r.Ok);
        }
        finally
        {
            AdoptVendorButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 「结束」：提前结束这次采集（与小窗那颗同名同义，**任何阶段**都能按）。
    ///
    /// 只置一个标志 —— 后端在各阶段边界检查它：采样 / 写验证各自会在
    /// 当前这一小步收尾时停；第 4 段（引导原厂）等同于"观察到此为止"，
    /// 已经抓到的写帧照常进档案。前 3 段停下则本轮作废（不写半份档案）。
    /// 这里不做乐观隐藏：真停下之后由 <see cref="AdoptAsync"/> 的收尾统一收进度区。
    /// </summary>
    private void AdoptStop_Click(object sender, RoutedEventArgs e)
    {
        if (!_adoptBusy || _adoptStopping) return;
        _adoptStopping = true;
        AdoptStopButton.IsEnabled = false;
        _api.RequestObserveStop();
        AdoptHint.Text = Loc.T("正在结束：这一段收尾后就停");
        AdoptHint.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
    }

    /// <summary>采集结束（成功/失败）把进度区收掉：那些格子只属于"正在采"这一刻。</summary>
    private void HideAdoptProgress()
    {
        foreach (var seg in _adoptSegs)
        {
            seg.BeginAnimation(OpacityProperty, null);
            seg.Opacity = 1;
        }
        _pulseStep = -1;
        AdoptProgressBox.Visibility = Visibility.Collapsed;
        AdoptVendorButton.Visibility = Visibility.Collapsed;
        // 「结束」在操作行里（不在进度区）：进度区一收就得单独把它收掉，
        // 否则采集结束后这儿还留着一颗点了没反应的「结束」。
        AdoptStopButton.Visibility = Visibility.Collapsed;
        AdoptStopButton.IsEnabled = true;
        // 第 4 段把提示染成了警告色：收进度区时一并还原，否则下一次采集开始前
        // 那行字一直是橙的（用户会以为又出事了）。
        AdoptHint.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
    }

    private void StopAdoptPoll()
    {
        _adoptPoll?.Stop();
        _adoptPoll = null;
    }

    /// <summary>
    /// 「重启生效」：真的按新档案重启控制中心。
    ///
    /// 为什么要重启而不是热切换：当前 Device 已经被 EcHal / FanCurveEngine / HotkeyService
    /// 一路持有（GmWmi 也是照它的 spec 建的），换档案等于重建整条链。那件事在用户点按钮的
    /// 那一刻做，出问题就是"点了下按钮，风扇曲线没了" —— 不如老老实实换一个进程。
    ///
    /// 走的是既有的「零 UAC 任务代启」（`UiElevate`）：新进程会请本进程退出再接管端口，
    /// 本进程**不要**自己抢着退，否则会暴露"新进程还没绑上端口"的空窗。
    /// </summary>
    private async void AdoptRestart_Click(object sender, RoutedEventArgs e)
    {
        var ok = await UiDialog.ConfirmAsync(
            this,
            Loc.T("重启控制中心？"),
            Loc.T("新档案只在启动时读取：重启后这台机器才会按它显示温度与转速。")
            + Loc.T("重启期间风扇曲线会短暂交回 EC 自动控制（约 1 秒），窗口会自动回来。"),
            okText: Loc.T("重启"));
        if (!ok) return;

        var result = UiElevate.RestartElevated("about");
        switch (result.Status)
        {
            case QControl.Hal.Sys.ElevateStatus.Started:
                Toast(Loc.T("正在重启：窗口会自动回来"), true);
                break;

            case QControl.Hal.Sys.ElevateStatus.Cancelled:
                Toast(Loc.T("已取消（UAC 上点了「否」）"), false);
                break;

            default:
                Toast(Loc.T("重启失败：") + (result.Detail ?? Loc.T("原因未知")), false);
                break;
        }
    }

    /// <summary>在资源管理器里选中刚导出那份文件（打开目录 ≠ 让人一眼看到文件）。</summary>
    private void RevealInExplorer(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
        }
        catch
        {
            // 打不开资源管理器不影响导出本身，文件已经在磁盘上了
        }
    }

    /// <summary>
    /// 卡头 tag 与说明文案。
    ///
    /// ⚠️ 判据是**本机**是否可信（`MachineTrusted`），不是档案的 `verified`（2026-12-09）：
    ///    档案 verified 只说明"这份档案在作者机器上标定过"，本机型号没命中 `calibrated_for` 时
    ///    EC 一个字节都不发（顶栏胶囊写着「未适配机型 · EC 已停用」）。以前这里按 verified 画，
    ///    于是同一台机器上出现"关于页说本机已标定、胶囊说未适配"——两个界面互相打脸。
    ///    三种状态分开说，别把"档案验过但本机没命中"混成"已适配"或"完全没适配"。
    /// </summary>
    /// <param name="odm">综合模具厂判定（SMBIOS 整机厂 + 显卡 ODM）。只用于提示：
    /// 明确不是广达时说明本机模具与本程序的支持范围；识别不出（Unknown）时不下结论，
    /// 仍按普通"未适配"处理 —— 宁可不提，也不能把广达机误说成别的模具。</param>
    private void RenderAdopt(bool trusted, bool verified, QControl.Core.Devices.MachineOdmInfo odm)
    {
        AdoptTagBox.Style = (Style)FindResource(trusted ? "CardTag" : "CardTagWarn");
        AdoptTag.Style = (Style)FindResource(trusted ? "CardTagText" : "CardTagTextWarn");

        if (trusted)
        {
            AdoptTag.Text = Loc.T("已验证 · 报告可选");
            AdoptDesc.Text = Loc.T("本机已标定。要回归对照就采一份：报告含 EC 原始应答与写入读回值。")
                             + Loc.T("只看读数点「只读采集」。");
            return;
        }

        // 综合判定明确不是广达（同方 / 比亚迪 / 蓝天 …）：这台不是广达模具，本程序不支持。
        // 说清"是什么模具 + 支持范围"，免得用户按广达机的方式反复采集、提交无法适配的包。
        // 只在"未适配"这一档提示：trusted 已排除；verified 未命中是广达家族内换牌，不适用。
        if (!verified && odm.IsNonQuanta)
        {
            AdoptTag.Text = Loc.T("非广达模具 · 不支持");
            AdoptDesc.Text = Loc.T("本机识别为") + odm.Name + Loc.T("模具，不是广达模具。")
                             + Loc.T("本程序仅支持广达 RW_GMWMI 机型，EC 读写保持关闭；")
                             + Loc.T("温度与占用取自 CPU / 显卡自身传感器。这类机型无需采集，采集包也无法用于适配。");
            return;
        }

        if (verified)
        {
            // 档案验过、但本机型号不在它的标定范围内：说"本机已标定"是假的（EC 全停）。
            AdoptTag.Text = Loc.T("档案已验证 · 本机未命中");
            AdoptDesc.Text = Loc.T("本机型号未落在该档案的标定范围内，EC 读写已停用，")
                             + Loc.T("温度与占用取自 CPU / 显卡自身的传感器。")
                             + Loc.T("点「一键采集」按本机实测生成档案，采完点「启用本机」重启生效。");
            return;
        }

        AdoptTag.Text = Loc.T("未适配 · 需要这份报告");
        AdoptDesc.Text = Loc.T("本机还没适配：温度取自 CPU 内部传感器，EC 写入关闭。点「一键采集」，")
                         + Loc.T("照小窗在原厂里做几步，能确认的能力才打开，没证据的如实关掉。")
                         + Loc.T("采完点「启用本机」重启生效。");
    }

    // ================================================================ 版本更新
    //
    // 这一块干两件事：**检测**（后端查一次最新发布，GitHub → Gitee 回退）和
    // **下载 / 安装**（把安装包下到本机、校验、再起安装器）。
    //
    // 为什么不再"交给浏览器"（2026-11-14 用户要求）：点「前往下载」要跳出去、在对的附件里挑、
    // 下完再回来关程序 —— 三步里任一步走散都是"更新失败"（下成便携版 zip、下到旧版本、
    // 忘了先退出导致覆盖安装失败）。现在点一次就下到本机，SHA256 对上了才允许安装。
    //
    // ⚠️ 界面从不自己判断"能不能装"：能装与否由后端在 install 里再核一遍
    //    （文件还在不在、哈希是否通过），这里只负责把后端状态画出来。
    // ⚠️ 检查是**异步**的：后端起后台任务立刻返回，这里每 500 ms 拉一次内存状态直到出结果。
    //    为什么不在 UI 线程等：两个源各自 8 秒超时，最坏 16 秒，等到最后窗口就是假死。
    //    下载期间同样靠这个轮询画进度（后端读的是内存计数，不打网络）。

    private UpdateDto? _update;
    private DispatcherTimer? _updatePoll;
    private int _updatePollTicks;

    /// <summary>下载相关的三个瞬时态 —— 只有它们需要界面继续轮询。</summary>
    private static bool DlBusy(UpdateDownloadDto? d)
        => d?.State is "probing" or "downloading" or "cancelling" or "verifying";

    /// <summary>
    /// 把 `/api/app/update` 快照画成作者卡底部那一块：**版本号 + 状态短标签 + 说明 + 按钮**。
    ///
    /// 为什么版本号和更新检查挤在同一块：它们是同一件事的两面（"我这一版" / "有没有下一版"），
    /// 拆到两张卡里就得来回看；而右边「应用信息」本就该只讲运行信息
    /// （机型 / 端口 / 启动时间 / 已运行），六项全堆那儿太挤。
    /// </summary>
    private void RenderUpdate(UpdateDto? u)
    {
        _update = u;

        if (u is null)
        {
            VerValue.Text = "—";
            VerValue.ToolTip = null;
            PaintUpdate(dot: "DimBrush", title: "DimBrush");
            UpdateTitle.Text = "";
            UpdateDesc.Text = Loc.T("读不到后端状态，请重启控制中心");
            UpdateDesc.ToolTip = null;
            HideAlt();
            SetPrimary(Loc.T("检查更新"), enabled: false, tip: null);
            StopUpdatePoll();
            return;
        }

        var latest = u.Latest;
        var current = string.IsNullOrEmpty(u.Current) ? "—" : u.Current!;
        VerValue.Text = current;
        VerValue.ToolTip = Loc.T("当前版本 ") + current;

        switch (u.State)
        {
            case "checking":
                PaintUpdate(dot: "AccBrush", title: "DimBrush");
                UpdateTitle.Text = Loc.T("正在查询…");
                UpdateDesc.Text = Loc.T("向 GitHub / Gitee 查一次最新发布");
                UpdateDesc.ToolTip = null;
                HideAlt();
                SetPrimary(Loc.T("检查中…"), enabled: false, tip: Loc.T("正在查询：两个源各 8 秒超时，最长 16 秒"));
                StartUpdatePoll();
                return;      // 还在查：保持轮询，别在这里停表

            case "newer" when latest is not null:
                // 下载 / 校验 / 已下好这几态都在这里画；只有"还没下"才是纯提示
                if (RenderNewer(u, latest))
                {
                    StartUpdatePoll();
                    return;
                }
                break;

            case "latest":
                PaintUpdate(dot: "OkBrush", title: "OkBrush");   // 绿 = 这一路通了、且已是最新
                UpdateTitle.Text = Loc.T("已是最新");
                UpdateDesc.Text = string.IsNullOrEmpty(u.CheckedAt)
                    ? Loc.T("与更新源上的版本一致")
                    : Loc.T("上次检查 ") + u.CheckedAt;
                UpdateDesc.ToolTip = null;
                HideAlt();
                SetPrimary(Loc.T("检查更新"), enabled: true, tip: Loc.T("再查一次（自动检查每天一次）"));
                break;

            case "empty":
                // 两家更新源都 404：还没对外发布过任何版本（仓库私有也是这个响应）。
                // 说法要中性、颜色也要中性 —— 这不是错误，别让人以为控制中心坏了。
                PaintUpdate(dot: "DimBrush", title: "DimBrush");
                UpdateTitle.Text = Loc.T("还未发布");
                UpdateDesc.Text = Loc.T("更新源上还没有发布过版本");
                UpdateDesc.ToolTip = Loc.T("仓库可能仍为私有，或尚未创建 release；发布首个版本后此处会自动提示");
                HideAlt();
                SetPrimary(Loc.T("再查一次"), enabled: true, tip: Loc.T("尚未对外发布；发布首个版本后将在此显示新版本提示与下载入口"));
                break;

            case "error":
                PaintUpdate(dot: "HotBrush", title: "HotBrush",
                            border: "HotBrush", background: "HotSoftBrush");
                UpdateTitle.Text = Loc.T("检查失败");
                var why = ErrorText(u) ?? Loc.T("更新源没给原因");
                UpdateDesc.Text = why;
                UpdateDesc.ToolTip = why;      // 一行放不下的部分靠悬停看
                HideAlt();
                SetPrimary(Loc.T("重试"), enabled: true, tip: Loc.T("重新查询 GitHub / Gitee"));
                break;

            default:   // idle：进程刚起来、还没查过
                PaintUpdate(dot: "DimBrush", title: "DimBrush");
                UpdateTitle.Text = Loc.T("还没检查");
                UpdateDesc.Text = Loc.T("打开窗口时每天自动查一次");
                UpdateDesc.ToolTip = null;
                HideAlt();
                SetPrimary(Loc.T("检查更新"), enabled: true,
                           tip: Loc.T("向 GitHub 查一次最新发布（不通再走 Gitee）"));
                break;
        }

        StopUpdatePoll();
    }

    /// <summary>
    /// 「有新版本」这一态的全部子状态：未下载 / 下载中 / 取消中 / 校验中 / 已就绪 / 安装中 / 下载失败。
    ///
    /// 返回 true = 还在动（下载 / 取消 / 校验），调用方要继续轮询；false = 停在等用户动手。
    ///
    /// ⚠️ 判断"这份下载是不是属于当前这个新版本"必须比 tag：用户可能先下过 v0.2.0，
    ///    之后更新源又发了 v0.3.0 —— 拿旧包去装就是把版本装回去。
    /// </summary>
    private bool RenderNewer(UpdateDto u, UpdateLatestDto latest)
    {
        var dl = u.Download;
        // 判定在 Core（UpdateCard）：这份下载属不属于当前这一版、停在哪个子状态。
        // 文案与配色仍在这里 —— Core 只回答"是哪一种"。
        var stage = UpdateCard.Stage(UpdateCard.SameRelease(dl?.Version, latest.Tag), dl?.State);
        var d = dl!;   // stage ≠ Newer 时必不为 null：SameRelease 要求版本能比上

        var lv = string.IsNullOrEmpty(latest.Version) ? Loc.T("新版本") : latest.Version!;
        var pre = latest.Prerelease == true ? Loc.T("（预发布）") : "";

        if (stage == UpdateCardStage.Probing)
        {
            // 测速段还没有可信进度：如实说在挑通道，摆一个 0% 反而是假数据。
            PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush", background: "AccSoftBrush");
            UpdateTitle.Text = Loc.T("正在选下载通道…");
            UpdateDesc.Text = Loc.T("同时测一下 GitHub 与 Gitee，选最快的那条");
            UpdateDesc.ToolTip = Loc.T("每条只借 256 KB 测速；最终仍按整包体积与 SHA256 校验");
            SetPrimary(Loc.T("取消"), enabled: true, tip: Loc.T("停止测速并退出下载"));
            ShowRelease(latest);
            return true;
        }

        if (stage == UpdateCardStage.Downloading)
        {
            // 下载中是**唯一**该把整行点亮又带进度的时候：强调色 + 实心圆点，
            // 但按钮降级成普通样式（这时候主动作是"取消"，不是"继续"）。
            PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush", background: "AccSoftBrush");
            UpdateTitle.Text = Loc.T($"正在下载 {d.Percent ?? 0}%");
            var parts = new List<string>
            {
                $"{Humanize.BytesOrDash(d.Received)} / {Humanize.BytesOrDash(d.Total)}",
                Humanize.Rate(d.Speed),
            };
            if (Humanize.Eta(d.Eta) is { } eta) parts.Add(eta);
            UpdateDesc.Text = string.Join(" · ", parts);
            UpdateDesc.ToolTip = DownloadTip(d);
            SetPrimary(Loc.T("取消"), enabled: true, tip: Loc.T("停止下载并删掉半截文件"));
            ShowRelease(latest);
            return true;
        }

        if (stage == UpdateCardStage.Cancelling)
        {
            PaintUpdate(dot: "DimBrush", title: "DimBrush");
            UpdateTitle.Text = Loc.T("正在取消…");
            UpdateDesc.Text = Loc.T("停掉下载并删掉半截文件");
            UpdateDesc.ToolTip = null;
            SetPrimary(Loc.T("取消中…"), enabled: false, tip: null);
            ShowRelease(latest);
            return true;
        }

        if (stage == UpdateCardStage.Verifying)
        {
            PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush", background: "AccSoftBrush");
            UpdateTitle.Text = Loc.T("正在校验…");
            UpdateDesc.Text = Loc.T("核对 SHA256 与文件体积（几秒）");
            UpdateDesc.ToolTip = d.File;
            SetPrimary(Loc.T("校验中…"), enabled: false, tip: null);
            ShowRelease(latest);
            return true;
        }

        if (stage is UpdateCardStage.Ready or UpdateCardStage.Installing)
        {
            var installing = stage == UpdateCardStage.Installing;
            PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush", background: "AccSoftBrush",
                        accentButton: !installing);
            UpdateTitle.Text = installing ? Loc.T("正在安装…") : Loc.T($"已下载 {lv}{pre}");
            UpdateDesc.Text = installing
                ? Loc.T("静默覆盖安装中，装完控制中心会自动重新打开")
                : d.Verified == true
                    ? Loc.T("SHA256 校验通过 · 点「安装」覆盖安装并自动重启")
                    : Loc.T("发布未提供 SHA256，无法自动安装 · 请到发布页手动下载");
            UpdateDesc.ToolTip = UpdateCard.ReadyTip(
                d.Target, d.Portable == true, d.File, d.ExpectedSha256, latest.Tag, latest.Version);

            // 没有官方校验和的包**不提供**自动安装入口：那份文件从哪来无从判断，
            // 而安装会提权执行（2026-12-06 审查 S4）。按钮改成"打开发布页"。
            var installable = installing || d.Verified == true;
            SetPrimary(installing ? Loc.T("安装中…") : installable ? Loc.T("安装") : Loc.T("打开发布页"),
                       enabled: !installing,
                       tip: installing ? Loc.T("安装程序正在写文件")
                           : installable ? Loc.T("安装前会再核一遍 SHA256；会弹管理员授权")
                                         : Loc.T("发布未提供校验和，只能到发布页手动下载核对"));
            ShowRelease(latest);
            return false;
        }

        if (stage == UpdateCardStage.DownloadFailed)
        {
            PaintUpdate(dot: "HotBrush", title: "HotBrush", border: "HotBrush", background: "HotSoftBrush");
            UpdateTitle.Text = Loc.T("下载失败");
            var why = DlError(d) ?? Loc.T("更新源没给原因");
            UpdateDesc.Text = why;
            UpdateDesc.ToolTip = why;
            ShowRelease(latest);
            SetPrimary(InstallerAsset(latest) is null ? Loc.T("打开发布页") : Loc.T("重试下载"), enabled: true,
                       tip: Loc.T("重新下载安装包"));
            return false;
        }

        // ---- 还没下：正常的新版本提示 ----
        // 这一态是**唯一**值得把整行点亮的时候：强调色圆点 + 淡强调底 + 实心按钮。
        // 圆点**不脉冲** —— 脉冲表示"正在进行"，而"有新版本"是已经出结果、等你动手。
        PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush",
                    background: "AccSoftBrush", accentButton: true);
        UpdateTitle.Text = Loc.T($"有新版本 {lv}{pre}");

        var bits = new List<string>();
        if (Humanize.Day(latest.PublishedAt) is { } day) bits.Add(day + Loc.T(" 发布"));
        // 摘要取公告的**第一条正文**（不是原始 Markdown）：以前直接把 body 前 48 字塞进来，
        // 于是这一行显示的是「## 更新内容 ### 新增 **侧栏新…」—— 标记全露在外面。
        if (NotesSummary(latest.Notes) is { Length: > 0 } note) bits.Add(Humanize.OneLine(note, 48));
        UpdateDesc.Text = bits.Count > 0 ? string.Join(" · ", bits) : Loc.T("点「下载」把安装包下到本机");
        // 说明只占一行，长的部分会被省略号吃掉 —— 完整公告点「更新说明」看弹窗
        UpdateDesc.ToolTip = latest.Notes is { Length: > 0 } full ? full : null;

        var exe = InstallerAsset(latest);
        SetPrimary(exe is null ? Loc.T("打开发布页") : Loc.T("下载"), enabled: true,
                   tip: exe is null
                       ? Loc.T("该版本没附安装包，只能到发布页手动下载")
                       : Loc.T($"自动选最快的通道下载（{(exe.Size is long sz && sz > 0 ? Humanize.BytesOrDash(sz) : "体积未知")}），") +
                         Loc.T("显示预计剩余时间，下完校验 SHA256"));
        ShowRelease(latest);
        return false;
    }

    /// <summary>下载失败的原因（DTO 里是 JsonElement?，可能为 null）。</summary>
    private static string? DlError(UpdateDownloadDto? dl)
        => dl?.Error is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;

    /// <summary>下载中的悬停详情：用了哪条通道、预计还要多久、包落在哪。</summary>
    private static string DownloadTip(UpdateDownloadDto d)
    {
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(d.Channel)) lines.Add(Loc.T("通道：") + d.Channel);
        if (Humanize.Eta(d.Eta) is { } eta) lines.Add(eta);
        if (!string.IsNullOrEmpty(d.File)) lines.Add(Loc.T("安装包：") + d.File);
        return lines.Count > 0 ? string.Join("\n", lines) : Loc.T("正在下载");
    }

    /// <summary>发布附件里的安装包：选包规则在 Core（优先 setup，其次第一个 exe）。</summary>
    private static UpdateLatestAssetsItemDto? InstallerAsset(UpdateLatestDto latest)
    {
        var assets = latest.Assets;
        if (assets is not { Count: > 0 }) return null;
        var idx = UpdateCard.PickInstallerIndex(assets.Select(a => a.Name).ToList());
        return idx < 0 ? null : assets[idx];
    }

    private void SetPrimary(string text, bool enabled, string? tip)
    {
        UpdateButton.Content = text;
        UpdateButton.IsEnabled = enabled;
        if (tip is null) UpdateButton.ClearValue(FrameworkElement.ToolTipProperty);
        else UpdateButton.ToolTip = tip;
    }

    /// <summary>显示次按钮（目前只有「发布页」）：地址缺失就整颗藏掉，别留一个点了没反应的控件。</summary>
    private void ShowAlt(string text, string? url)
    {
        var ok = !string.IsNullOrEmpty(url);
        UpdateAltButton.Content = text;
        UpdateAltButton.Tag = ok ? url : null;
        UpdateAltButton.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        UpdateAltButton.IsEnabled = ok;
    }

    private void HideAlt() => UpdateAltButton.Visibility = Visibility.Collapsed;

    /// <summary>
    /// 次按钮：**有公告就打开公告弹窗**，发布本身没写公告才退回「发布页」。
    ///
    /// 为什么不是三颗按钮（下载 / 更新说明 / 发布页）：这一行只占半幅卡，
    /// 三颗并排会把版本号和「有新版本 x.y.z」挤成半行 —— 挤掉的正是用户要看的那句。
    /// 公告弹窗里另有「打开发布页」，去发布页这条路没断。
    /// </summary>
    private void ShowRelease(UpdateLatestDto latest)
    {
        var notes = HasNotes(latest);
        ShowAlt(notes ? Loc.T("更新说明") : Loc.T("发布页"), latest.Url);
        UpdateAltButton.ToolTip = notes
            ? Loc.T("在弹窗里看这一版改了什么（发布说明全文）")
            : Loc.T("在浏览器里打开发布页（看完整说明与校验和）");
    }

    private static bool HasNotes(UpdateLatestDto latest) => latest.Notes is { Length: > 0 };

    /// <summary>
    /// 那一行说明的摘要：取公告里**第一条正文**（跳过 `## 更新内容` / `### 新增` 这类标题），
    /// 没有正文才退回第一块。解析在 Core（<see cref="ReleaseNotes"/>），这里不另写一份。
    /// </summary>
    private static string? NotesSummary(string? notes)
    {
        var blocks = ReleaseNotes.Parse(notes);
        var first = blocks.FirstOrDefault(b => b.Kind is NotesBlockKind.Paragraph or NotesBlockKind.Bullet)
                    ?? blocks.FirstOrDefault();
        if (first is null) return null;
        var text = string.Concat(first.Spans.Select(s => s.Text)).Trim();
        return text.Length > 0 ? text : null;
    }

    /// <summary>
    /// 给这一块上状态色：圆点 + 状态标签字色 +（必要时）行底色/描边 + 按钮等级。
    ///
    /// ⚠️ 一律 <c>SetResourceReference</c> / <c>ClearValue</c>，**不要**直接赋 SolidColorBrush：
    ///    本地写死的画刷在切主题后会停在旧颜色上（CapBox / AutoBox 踩过同一个坑）。
    /// ⚠️ 只有「有新版本」「检查失败」两态才染底色与描边，其余 ClearValue 回样式默认 ——
    ///    本地值会压掉 SetRow 的 hover 描边 Trigger，还回去才有点击反馈。
    /// </summary>
    private void PaintUpdate(string dot, string title,
                             string? border = null, string? background = null,
                             bool accentButton = false)
    {
        UpdateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dot);
        UpdateTitle.SetResourceReference(TextBlock.ForegroundProperty, title);

        // 原「正在查」的脉冲呼吸已删（2026-10-28 全部装饰动效下架）：那一态仍然靠
        // AccBrush 亮点 + 「正在检查…」文案区分，只是不再闪。
        UpdateDot.Opacity = dot == "DimBrush" ? 0.45 : 1;

        if (border is null) UpdateRow.ClearValue(Border.BorderBrushProperty);
        else UpdateRow.SetResourceReference(Border.BorderBrushProperty, border);

        if (background is null) UpdateRow.ClearValue(Border.BackgroundProperty);
        else UpdateRow.SetResourceReference(Border.BackgroundProperty, background);

        UpdateButton.Style = (Style)FindResource(accentButton ? "MiniButtonAccent" : "MiniButton");
    }

    /// <summary>
    /// 点按钮：**有新版时它只负责去下载**（一个控件只表达一件事），
    /// 其余状态都是"查一次"。
    /// </summary>
    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        var u = _update;
        var latest = u?.Latest;

        if (u?.State == "newer" && latest is not null)
        {
            var dl = u.Download;
            var same = dl is not null && latest.Tag is { Length: > 0 } tag
                       && string.Equals(dl.Version, tag, StringComparison.OrdinalIgnoreCase);

            if (same && UpdateCard.CancelApplies(dl!.State))
            {
                await PostUpdateAsync("/api/app/update/cancel", Loc.T("取消下载失败"));
                return;
            }

            if (same && dl!.State is "ready" or "installing")
            {
                // 没有官方校验和的包不自动装（后端也会拒）：直接去发布页手动下载。
                if (dl.State == "ready" && dl.Verified != true)
                {
                    OpenUrl(latest.Url, Loc.T("发布页"));
                    return;
                }
                await InstallAsync(latest, dl);
                return;
            }

            // 发布里没有 exe 附件：只能去发布页（别让用户点一下只收到"没有安装包"的报错）
            if (InstallerAsset(latest) is null)
            {
                OpenUrl(latest.Url, Loc.T("发布页"));
                return;
            }

            await PostUpdateAsync("/api/app/update/download", Loc.T("下载失败"));
            return;
        }

        // 其余状态：查一次
        UpdateButton.IsEnabled = false;
        var result = await Task.Run(() => _api.Post("/api/app/update/check", new JsonObject()));
        if (!result.Ok)
        {
            Toast(result.Why(Loc.T("检查更新失败")), false);
            UpdateButton.IsEnabled = true;
            return;
        }

        _updatePollTicks = 0;
        RenderUpdate(_api.Update());     // 后端已置 checking，立刻切态并开始轮询
    }

    /// <summary>
    /// 次按钮：有公告就弹公告（<see cref="ReleaseNotesDialog"/>），没有才去浏览器打开发布页。
    /// 地址一律从渲染时写进 Tag 的那份取，这里不猜。
    /// </summary>
    private async void UpdateAlt_Click(object sender, RoutedEventArgs e)
    {
        var latest = _update?.Latest;
        if (latest is not null && HasNotes(latest))
        {
            await ReleaseNotesDialog.ShowAsync(
                this, NotesTitle(latest), NotesMeta(latest), NotesSections(latest));
            return;
        }
        OpenUrl(UpdateAltButton.Tag as string ?? latest?.Url, Loc.T("发布页"));
    }

    /// <summary>
    /// 公告弹窗的每一节 = 一个版本。后端从本机版本起把**中间跳过的每一版**都列出来
    /// （按版本号倒序），于是"隔了三个版本没更新"时能看到三段改动，而不是只有最后一版。
    /// 列表没取到就退回只有 latest 一版 —— 与旧行为一致，不留白。
    /// </summary>
    private List<ReleaseNotesDialog.NotesSection> NotesSections(UpdateLatestDto latest)
    {
        var list = _update?.Releases;
        if (list is not { Count: > 0 })
            return [new ReleaseNotesDialog.NotesSection(null, latest.Notes, latest.Url)];

        // 只有一版时不必画版本号分节标题：弹窗顶上已经写着这一版是哪个
        var multi = list.Count > 1;
        return list.Select(r => new ReleaseNotesDialog.NotesSection(
            multi ? VersionLabel(r) : null, r.Notes, r.Url)).ToList();
    }

    /// <summary>多版时分节标题：`0.2.0 · 11-14 发布`。</summary>
    private static string VersionLabel(UpdateReleasesItemDto r)
    {
        var ver = string.IsNullOrEmpty(r.Version) ? r.Tag : r.Version;
        var pre = r.Prerelease == true ? Loc.T("（预发布）") : "";
        var day = Humanize.Day(r.PublishedAt);
        return (string.IsNullOrEmpty(ver) ? Loc.T("新版本") : ver) + pre + (day is null ? "" : " · " + day);
    }

    /// <summary>公告弹窗的标题：`更新内容 · 0.2.0（预发布）`。</summary>
    private static string NotesTitle(UpdateLatestDto latest)
    {
        var ver = string.IsNullOrEmpty(latest.Version) ? latest.Tag : latest.Version;
        var pre = latest.Prerelease == true ? Loc.T("（预发布）") : "";
        return string.IsNullOrEmpty(ver) ? Loc.T("更新内容") : Loc.T($"更新内容 · {ver}{pre}");
    }

    /// <summary>
    /// 标题下那行小字：多版时说明"从哪一版起一共几版"（这才是用户最想知道的信息），
    /// 单版仍写发布日期（精确到秒没意义，见 <see cref="Humanize.Day"/>）。
    /// </summary>
    private string? NotesMeta(UpdateLatestDto latest)
    {
        if (_update?.Releases is { Count: > 1 } list)
        {
            var to = string.IsNullOrEmpty(latest.Version) ? latest.Tag : latest.Version;
            var from = _update?.Current;
            return string.IsNullOrEmpty(from)
                ? Loc.T($"共 {list.Count} 个版本的更新")
                : Loc.T($"从 {from} 到 {to}，共 {list.Count} 个版本的更新");
        }

        return Humanize.Day(latest.PublishedAt) is { } day ? day + Loc.T(" 发布") : null;
    }

    /// <summary>
    /// 起下载 / 取消下载。两者都是"后端只置状态、活儿在后台"，所以发完请求立刻重画状态。
    ///
    /// ⚠️ 后端回 200 也可能是失败（`ok:false` + error）—— 那不是 HTTP 错，是"这下下不了"，
    ///    所以统一从快照的 `download.error` 取人话，而不是只看 HTTP 结果。
    /// </summary>
    private async Task PostUpdateAsync(string path, string failLabel)
    {
        UpdateButton.IsEnabled = false;
        var r = await Task.Run(() => _api.Post(path, new JsonObject()));
        var now = _api.Update();
        RenderUpdate(now);

        var why = DlError(now?.Download);
        if (why is { Length: > 0 }) Toast(why, false);
        else if (!r.Ok) Toast(r.Why(failLabel), false);
    }

    /// <summary>
    /// 点「安装」：先确认，再交给后端提权起安装器。
    ///
    /// 为什么要确认：这一步会弹 UAC，然后**静默覆盖安装**并自动重启控制中心
    /// （安装期间风扇会交回 EC 固件，按它自己的曲线调速）。一句话说清"会发生什么"比让人自己猜强。
    /// </summary>
    private async Task InstallAsync(UpdateLatestDto latest, UpdateDownloadDto dl)
    {
        var ver = string.IsNullOrEmpty(latest.Version) ? Loc.T("新版本") : latest.Version!;
        var lines = new List<string>
        {
            Loc.T("点「安装」后会弹出管理员授权，随后静默覆盖安装；装完控制中心会自动重新打开，")
            + Loc.T("并提示更新结果。\n安装期间风扇交回 EC 固件按它自己的曲线调速，属正常现象。"),
        };
        if (dl.Target is { Length: > 0 } target) lines.Insert(0, Loc.T("安装到：") + target);
        if (dl.Portable == true)
            lines.Insert(1, Loc.T("当前这份不是安装版：装完会在上面的目录里多出一份，当前位置的文件不会被动。"));

        var ok = await UiDialog.ConfirmAsync(
            this,
            Loc.T($"安装 {ver}？"),
            string.Join("\n\n", lines),
            okText: Loc.T("安装"));
        if (!ok) return;

        UpdateButton.IsEnabled = false;
        var r = await Task.Run(() => _api.Post("/api/app/update/install", new JsonObject()));
        var now = _api.Update();
        RenderUpdate(now);

        var why = DlError(now?.Download);
        if (why is { Length: > 0 }) Toast(why, false);
        else if (!r.Ok) Toast(r.Why(Loc.T("启动安装程序失败")), false);
        else Toast(Loc.T("正在静默安装，装完会自动重开控制中心"), true);
    }

    /// <summary>在浏览器里打开一个地址。非 https 一律拦下（更新源被劫持时这是第一道闸）。</summary>
    private void OpenUrl(string? url, string what)
    {
        if (string.IsNullOrEmpty(url))
        {
            Toast(what + Loc.T("地址缺失"), false);
            return;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
        {
            Toast(what + Loc.T("地址不是 https，已拦下：") + url, false);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
            Toast(Loc.T("已在浏览器打开") + what, true);
        }
        catch (Exception ex)
        {
            Toast(Loc.T("打不开浏览器：") + ex.Message, false);
        }
    }

    /// <summary>检查 / 下载期间每 500 ms 看一眼后端状态。快照是内存拼的，不打网络。</summary>
    private void StartUpdatePoll()
    {
        if (!IsLoaded) return;      // 卸载态别起表，切回来由 Loaded 接上
        if (_updatePoll is null)
        {
            _updatePoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _updatePoll.Tick += (_, _) =>
            {
                _updatePollTicks++;
                var now = _api.Update();

                // 下载不设上限：一个包在慢网里要十几分钟，超时判死只会把正在走的进度抹掉
                if (DlBusy(now?.Download))
                {
                    _updatePollTicks = 0;
                    RenderUpdate(now);
                    return;
                }

                if (now?.State != "checking")
                {
                    RenderUpdate(now);   // 出结果了：渲染 + 内部停表
                    return;
                }
                if (_updatePollTicks < 40) return;   // 20 秒还不出结果 = 后端那边卡住了

                StopUpdatePoll();
                SetPrimary(Loc.T("重试"), enabled: true, tip: Loc.T("重新查询 GitHub / Gitee"));
                UpdateDesc.Text = Loc.T("查询超时（网络不通或更新源无响应），请稍后重试");
            };
        }
        if (!_updatePoll.IsEnabled) _updatePoll.Start();
    }

    private void StopUpdatePoll()
    {
        _updatePoll?.Stop();
        _updatePollTicks = 0;
    }

    /// <summary>错误文案：`error` 在 DTO 里是 JsonElement?（采样时可能是 null）。</summary>
    private static string? ErrorText(UpdateDto u)
        => u.Error is { ValueKind: System.Text.Json.JsonValueKind.String } e ? e.GetString() : null;

    // ================================================================ 读取

    /// <summary>
    /// 重新拉一遍（再次进入本页时由 MainWindow 调）——
    /// 日志尾巴在长、区间记录状态可能变了。
    /// </summary>
    public void Refresh()
    {
        LoadAbout();
        LoadUsage();
        LoadGuard();
        RenderUpdate(_api.Update());
    }

    private void LoadAbout() => Offload(() => _api.About(), RenderAbout);

    private void LoadUsage() => Offload(() => _api.LogUsage(), RenderUsage);

    private void LoadGuard() => Offload(() => _api.Guard(), RenderGuard);

    /// <summary>
    /// 硬件防护卡。数据来自 `GET /api/guard`（后端每拍判定，这里只画快照）。
    ///
    /// <para>
    /// 三条信息按"现在要不要紧"排：**能力**（防护到底有没有在起作用）→ **活动告警**
    /// （此刻正在发生什么）→ **最近一条**（刚刚发生过什么）。能力不可用时必须**点名**
    /// 是哪一项（没标定温度偏移 / 非管理员 / 没转速传感器）—— 画一个假绿点比不画更坏。
    /// </para>
    /// </summary>
    private void RenderGuard(JsonObject? g)
    {
        if (g is null)
        {
            GuardTagBox.Style = (Style)FindResource("CardTagWarn");
            GuardTag.Style = (Style)FindResource("CardTagTextWarn");
            GuardTag.Text = Loc.T("读不到");
            _guardCapValue.Text = Loc.T("后端未就绪");
            _guardActiveValue.Text = "--";
            _guardLastValue.Text = "--";
            _guardWriteValue.Text = "--";
            return;
        }

        var level = g["level"]?.GetValue<string>() ?? "ok";
        var unacked = IntOf(g["alerts"]?["unacked"]);

        GuardTagBox.Style = (Style)FindResource(level == "critical" ? "CardTagHot"
            : level == "warn" ? "CardTagWarn" : "CardTagOk");
        GuardTag.Style = (Style)FindResource(level == "critical" ? "CardTagTextHot"
            : level == "warn" ? "CardTagTextWarn" : "CardTagTextOk");
        GuardTag.Text = level == "critical" ? Loc.T("危险")
            : level == "warn" ? (unacked > 0 ? Loc.T($"告警 · {unacked}") : Loc.T("告警"))
            : Loc.T("正常");

        // ---- 能力检测：几项可用 + 不可用的点名 ----
        var caps = g["capabilities"] as JsonObject;
        var total = 0;
        var off = new List<string>();
        var details = new List<string>();
        if (caps is not null)
        {
            foreach (var (key, node) in caps)
            {
                total++;
                var available = node?["available"]?.GetValue<bool>() == true;
                var detail = node?["detail"]?.GetValue<string>() ?? "";
                var name = CapName(key);
                if (!available) off.Add(name);
                details.Add($"{(available ? "✓" : "✗")} {name}：{detail}");
            }
        }
        _guardCapValue.Text = total == 0 ? "--"
            : off.Count == 0 ? Loc.T($"{total}/{total} 项可用")
            : Loc.T($"{total - off.Count}/{total} 项可用（{string.Join("、", off)} 不可用）");
        _guardCapValue.ToolTip = details.Count == 0 ? null : string.Join("\n", details);

        // ---- 活动告警 ----
        var active = g["active"] as JsonArray;
        if (active is null || active.Count == 0)
        {
            _guardActiveValue.Text = Loc.T("无");
            _guardActiveValue.ToolTip = null;
        }
        else
        {
            var titles = new List<string>();
            var tips = new List<string>();
            foreach (var n in active)
            {
                titles.Add(n?["title"]?.GetValue<string>() ?? Loc.T("告警"));
                tips.Add($"{n?["title"]?.GetValue<string>()}：{n?["detail"]?.GetValue<string>()}");
            }
            _guardActiveValue.Text = Loc.T($"{active.Count} 条（{string.Join("、", titles)}）");
            _guardActiveValue.ToolTip = string.Join("\n", tips);
        }

        // ---- 最近一条（新的在前） ----
        var first = (g["alerts"]?["items"] as JsonArray)?.FirstOrDefault() as JsonObject;
        if (first is null)
        {
            _guardLastValue.Text = Loc.T("没有记录");
            _guardLastValue.ToolTip = null;
        }
        else
        {
            var at = first["at"]?.GetValue<string>() ?? "";
            var title = first["title"]?.GetValue<string>() ?? "";
            _guardLastValue.Text = $"{at}  {title}{(first["acked"]?.GetValue<bool>() == true ? "（已读）" : "")}";
            _guardLastValue.ToolTip = $"{first["detail"]?.GetValue<string>()}";
        }

        // ---- 写入确认（两阶段提交的等待窗口）----
        var rec = g["recovery"] as JsonObject;
        var pending = rec?["cpu_pending"]?.GetValue<bool>() == true;
        var rollback = rec?["cpu_rollback"] as JsonObject;
        if (pending)
        {
            _guardWriteValue.Text = Loc.T($"已写 MSR，{NumText(rec?["cpu_commit_in_s"])} 秒后确认");
            _guardWriteValue.ToolTip = Loc.T("这段时间里如果蓝屏/断电，下次启动会自动回退到上一份已确认的设定，")
                                       + Loc.T("不会照着可疑的值再写一遍。");
        }
        else if (rollback is not null)
        {
            _guardWriteValue.Text = Loc.T("上次写入已回退");
            _guardWriteValue.ToolTip = Loc.T("上次写入后没能确认（蓝屏 / 断电 / 强杀）：已放弃那份设定，")
                                       + Loc.T("CPU 调校总开关被自动关掉。查看「最近告警」里的详情。");
        }
        else
        {
            _guardWriteValue.Text = Loc.T("无待确认写入");
            _guardWriteValue.ToolTip = Loc.T("MSR 写入会在稳定运行 60 秒后自动确认。");
        }
    }

    private static string CapName(string key) => key switch
    {
        "thermal" => Loc.T("温度"),
        "tacho" => Loc.T("风扇转速"),
        "ec_link" => Loc.T("EC 链路"),
        "write_guard" => Loc.T("写入权限"),
        "write_shield" => Loc.T("禁写名单"),
        "write_rate" => Loc.T("写入速率"),
        _ => key,
    };

    private static string NumText(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d.ToString("0.#", CultureInfo.InvariantCulture);
            if (v.TryGetValue<int>(out var i)) return i.ToString(CultureInfo.InvariantCulture);
        }
        return "--";
    }

    /// <summary>把告警标为已读。只改未读标记，不删记录、不影响正在生效的判定。</summary>
    private async void GuardAck_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            var r = await Task.Run(() => _api.Post("/api/guard/ack", new JsonObject()));
            var n = IntOf(r.Raw?["acked"]);
            Toast(r.Ok
                ? (n > 0 ? Loc.T($"已标记 {n} 条告警为已读") : Loc.T("没有未读告警"))
                : r.Why(Loc.T("标记已读失败")), r.Ok);
        }
        finally
        {
            _busy = false;
            LoadGuard();
        }
    }

    /// <summary>
    /// 记录状态对时（每 2 秒一次，见 <see cref="_pollTimer"/>）：自动档会**自己**开一段、
    /// 自己收一段，界面必须跟上，否则那两格会挂着早就不成立的状态
    /// （"记录中 12:31"，其实早就导出完了）。
    ///
    /// ⚠️ 只重画那两格：日志尾巴 / 占用 / 更新状态不在轮询里刷 —— 它们只在切页与写操作后拉一次，
    ///    每 2 秒读一遍日志文件不是这个页面该付的代价。
    /// </summary>
    private void SyncCapture()
    {
        if (_busy) return;              // 有写操作在飞：别拿（提交前的）旧状态盖掉刚回来的结果
        var cap = _api.Capture();
        if (cap is null) return;        // 纯桩模式（没有 AppState）：保持原样
        RenderCapture(cap);
        RenderAuto(cap);
    }

    /// <summary>
    /// 后台读一次、回 UI 线程渲染。三种情况都要吞掉：窗口已关、后台抛异常、
    /// 读不到（null）—— 否则每次关窗都会在日志里留一条"看起来像 bug"的异常。
    /// </summary>
    private void Offload<T>(Func<T> work, Action<T> render)
    {
        Task.Run(work).ContinueWith(t =>
        {
            if (t.Status != TaskStatus.RanToCompletion) return;
            try { Dispatcher.BeginInvoke(new Action(() => render(t.Result))); }
            catch { /* 窗口已关，结果没地方放 */ }
        }, TaskScheduler.Default);
    }

    private void RenderAbout(AboutDto? v)
    {
        if (v is null)
        {
            RuntimeTag.Text = Loc.T("读不到");
            LogPath.Text = Loc.T("读取失败：后端可能还没就绪（重启控制中心后再试）");
            LogTagBox.Style = (Style)FindResource("CardTagWarn");
            LogTag.Text = Loc.T("未知");
            LogTag.Style = (Style)FindResource("CardTagTextWarn");
            CapButton.IsEnabled = false;
            return;
        }

        // ---------------- 应用信息 ----------------
        RuntimeTag.Text = v.Runtime ?? "--";
        // 综合模具厂只用于提示：明确不是广达时在机型栏点出本机模具，与采集卡保持一致。
        // 识别不出（Unknown）就当无事发生 —— 不误报、不把广达机说成别的模具。
        var odm = _api.Odm();
        var nonQuanta = odm.IsNonQuanta;
        _devValue.Text = (string.IsNullOrEmpty(v.Device) ? Loc.T("未知机型") : Loc.T(v.Device!))
            + (v.DeviceVerified == true ? Loc.T(" · 已验证") : Loc.T(" · 未验证"))
            + (nonQuanta ? Loc.T(" · 非广达（") + odm.Name + "）" : "");
        _devValue.ToolTip = nonQuanta
            ? _devValue.Text + Loc.T("\n本机识别为") + Loc.T(odm.Name) + Loc.T("模具，不是广达模具；本程序仅支持广达机型。")
            : _devValue.Text;
        _portValue.Text = v.Port?.ToString(CultureInfo.InvariantCulture) ?? "--";
        _startedValue.Text = string.IsNullOrEmpty(v.Started) ? "--" : v.Started!;
        // 「已运行」不直接落文本：这一页的数据只在切进来时拉一次，而"已运行"是**随时在走**的。
        // 直接落一次的结果是——开机就停在关于页时永远显示「0 秒」（2026-10-31 截图发现），
        // 或者盯着一页看十分钟它还是「1 分」。这里记下基准（后端给的秒数 + 当时的单调时钟），
        // 由每秒一拍自己往后数（见 RenderUptime）。
        _upBaseSec = v.UptimeS ?? -1;
        _upBaseTick = Environment.TickCount64;
        RenderUptime();

        // 机型适配卡：按**本机**是否可信画（见 RenderAdopt 的注释），不是按档案 verified。
        RenderAdopt(_api.MachineTrusted, v.DeviceVerified == true, odm);

        // ---------------- 日志卡：总开关 ----------------
        // 开关读 `enabled`（用户要不要写），状态标签读 `active` / `healthy`（到底写没写）——
        var log = v.Log ?? new AboutLogDto();
        // 两件事分开说：目录不可写时开关仍是开、标签写「写入失败」，
        // 否则用户点了开关会被弹回"关"，以为开关坏了。
        var logOn = log.Enabled == true;
        var offReason = log.OffReason;   // 后端给的原文（"日志总开关已关闭" / "--no-log" / 目录不可写）
        LogSwitch.IsOn = logOn;
        LogSwitchHint.Text = logOn
            ? Loc.T("程序输出同时写入日志目录（按天分文件，保留 7 天）")
            : Loc.T("关闭中：不再写日志文件；打开后从下一行开始记，历史文件保留");

        // ---------------- 日志卡：文件现状 ----------------
        var active = log.Active == true;
        var healthy = log.Healthy == true;
        LogTagBox.Style = (Style)FindResource(!logOn ? "CardTag"
            : healthy ? "CardTagOk" : "CardTagWarn");
        LogTag.Style = (Style)FindResource(!logOn ? "CardTagText"
            : healthy ? "CardTagTextOk" : "CardTagTextWarn");
        LogTag.Text = !logOn ? Loc.T("已关闭") : !active ? Loc.T("未启用") : healthy ? Loc.T("已启用") : Loc.T("写入失败");

        var path = Str(log.Path);
        var file = Str(log.File);
        LogPath.Text = active
            ? $"{(string.IsNullOrEmpty(file) ? "（今天还没有内容）" : file)} · {log.Dir ?? ""}"
            : Loc.T("没有在写 · ") + (string.IsNullOrEmpty(offReason) ? Loc.T("日志未启用") : offReason!);
        LogPath.ToolTip = path ?? log.Dir ?? "";

        // 崩溃现场：只有存在 crash-*.log 才显示这一行（没有就整行隐藏）；
        // 「打开文件」直接在资源管理器里选中最新那份，不用自己到目录里认文件名。
        _crashFile = Str(log.CrashFile);
        var crashFiles = log.CrashFiles ?? 0;
        if (crashFiles > 0)
        {
            CrashRow.Visibility = Visibility.Visible;
            var crashSize = Humanize.TryBytes(log.CrashBytes);
            CrashPath.Text = _crashFile is { Length: > 0 } cf
                ? (crashFiles > 1 ? Loc.T($"{cf}（共 {crashFiles} 个，这是最新一份）") : cf)
                  + (crashSize is null ? "" : $" · {crashSize}")
                : Loc.T($"日志目录中有 {crashFiles} 个崩溃现场文件");
            CrashPath.ToolTip = string.IsNullOrEmpty(log.Dir) || string.IsNullOrEmpty(_crashFile)
                ? log.Dir
                : System.IO.Path.Combine(log.Dir, _crashFile);
        }
        else
        {
            _crashFile = null;
            CrashRow.Visibility = Visibility.Collapsed;
        }

        // 写锁超时丢的行不置 Dead（Healthy 仍为真），只能靠这个计数如实显示：
        // 日志少了几行，但控制线程没有被冻住 —— 两件事不能互相代替。
        var dropped = log.DroppedLines ?? 0;
        LogSize.Text = active
            ? Humanize.TryBytes(log.Bytes) + (dropped > 0 ? Loc.T($" · 未落盘 {dropped} 行") : "")
            : dropped > 0 ? Loc.T($"未落盘 {dropped} 行") : "";
        LogSize.ToolTip = dropped > 0
            ? Loc.T($"本进程有 {dropped} 行日志因跨进程写锁超时未落盘；控制线程未被阻塞，行号不连续。")
            : null;
        RenderLogTail(logOn, active, log.Tail);
        TailScroll.ScrollToEnd();       // 看最新的一条要滚到底
        OpenButton.IsEnabled = !string.IsNullOrEmpty(log.Dir);

        // ---------------- 区间记录 ----------------
        RenderCapture(v.Capture ?? new AboutCaptureDto());
        // ---------------- 自动记录 ----------------
        RenderAuto(v.Capture ?? new AboutCaptureDto());
        // ---------------- 日志没在写 ⇒ 记录类控件一律禁用 ----------------
        ApplyLogGate(active && healthy, offReason);
    }

    /// <summary>
    /// 最近日志：普通行沿用默认色，ERR / FATAL 行标红、WARN 行标橙 —— 翻尾部时不用逐行找。
    /// ⚠️ 用 SetResourceReference 绑动态画刷（TextElement.ForegroundProperty），切主题后颜色跟着走。
    /// </summary>
    private void RenderLogTail(bool logOn, bool active, IReadOnlyList<string>? tail)
    {
        LogTail.Inlines.Clear();
        if (tail is not { Count: > 0 })
        {
            LogTail.Inlines.Add(new Run(active ? Loc.T("（今天的日志文件还没有内容）")
                                         : logOn ? Loc.T("（日志没有在写：目录写不进去）") : Loc.T("（日志已关闭）")));
            return;
        }
        for (var i = 0; i < tail.Count; i++)
        {
            if (i > 0) LogTail.Inlines.Add(new LineBreak());
            var line = tail[i] ?? "";
            var run = new Run(line);
            if (line.Contains("[WARN]", StringComparison.Ordinal) && !line.Contains("[FATAL]", StringComparison.Ordinal))
                run.SetResourceReference(TextElement.ForegroundProperty, "WarnBrush");
            else if (line.Contains(" ERR ", StringComparison.Ordinal) || line.Contains("[FATAL]", StringComparison.Ordinal))
                run.SetResourceReference(TextElement.ForegroundProperty, "HotBrush");
            LogTail.Inlines.Add(run);
        }
    }

    // ---------------------------------------------------------------- 区间记录

    private void RenderCapture(AboutCaptureDto cap)
    {
        _capActive = cap.Active == true;
        _capAuto = cap.AutoRunning == true;

        // ⚠️ 这一格**只说手动那一段**（2026-11-08 用户报：没有温度数据时，自动记录一开，
        //    左边「手动记录」也跟着变"记录中"）。原来两格共用一个"当前这一段"的渲染：
        //    自动档自己开的那段会写进左格（状态字 / 绿点 / 描边 / 按钮变「结束并导出」），
        //    于是看起来就是"手动记录被自动记录打开了"。
        //    现在各说各的：自动段只在右边那格显示（见 RenderAuto）。
        var manualOn = _capActive && !_capAuto;
        var autoOn = _capActive && _capAuto;

        // 状态点/边框也走 DynamicResource：抓 PaletteBrush 实例切主题后会留在旧色上。
        // ⚠️ 与右边「自动记录」用**同一套信号**（活跃 = OkBrush 实心点 + 同色描边，
        //    不活跃 = DimBrush 半透明 + LineBrush）：两块是同一类东西，别一边红一边绿。
        CapBox.SetResourceReference(Border.BorderBrushProperty, manualOn ? "OkBrush" : "LineBrush");
        CapDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            manualOn ? "OkBrush" : "DimBrush");
        CapDot.Opacity = manualOn ? 1 : 0.35;
        // 呼吸脉冲已删（2026-10-28 用户要求删掉全部装饰动效）：「正在录」靠颜色
        // （OkBrush 实心点 + 边框）表达，不再闪。真在录这一点看计时器更准。

        CapButton.Content = manualOn ? Loc.T("结束并导出") : Loc.T("开始记录");
        if (!manualOn) CapState.Text = Loc.T("手动记录 · 未开始");    // 记录中由计时器每秒刷

        // 计时起点：后端给的 since（本机本地时间）；解析不了就按秒数倒推
        _capSince = DateTime.TryParse(Str(cap.Since), CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var since)
            ? since
            : DateTime.Now - TimeSpan.FromSeconds(cap.Seconds ?? 0);

        if (_capActive)
        {
            // Offload 回读可能在页面已经切走之后才回来：卸载态不许把计时器点着
            if (IsLoaded) _capTimer.Start();
            RenderCapStateText();
        }
        else
        {
            _capTimer.Stop();
        }
        UpdateCapEnabled();

        // 两块的说明统一成一句：**怎么开始 → 怎么结束 → 产物**，都用"存成文件"收尾。
        // ⚠️ 每句控制在 ~26 字内（一行放得下）：左盒右侧还有按钮，可用宽度只有 ~330px，
        //    多两个换行出来的字就是"最后一行只剩一个字"那种难看。
        // ⚠️ **不报"已存几段"**（2026-10-29 用户："不用记存了几段"）：段数是开发者视角的记账，
        //    用户只关心"这一段怎么标、存哪去了"。后端 seq 还在（日志标记 #N + 导出文件防撞名），
        //    只是不再往界面上搬。
        CapHint.Text = manualOn
            ? Loc.T("正在写入当前日志；点「结束并导出」单独存成文件")
            : autoOn
                ? Loc.T("自动记录正在录这一段，关掉右边的开关即结束")
                : cap.Auto == true
                    ? Loc.T("点「开始记录」标出这一段，自动档也会自己开一段")
                    : Loc.T("点「开始记录」标出这一段，结束时单独存成文件");

        var last = cap.Last;
        if (last is { File: { } lf })
        {
            CapLast.Visibility = Visibility.Visible;
            CapLastText.Text = Loc.T("最近导出 ") + lf
                + Loc.T($" · {(last.Lines?.ToString(CultureInfo.InvariantCulture)) ?? "--"} 行")
                + $" · {Humanize.TryBytes(last.Bytes) ?? "--"}";
            CapLast.ToolTip = last.Path;
        }
        else
        {
            CapLast.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>「&lt;模式&gt;记录 · 记录中 mm:ss」—— 记录中每秒刷一次。
    /// ⚠️ 自动段**只写右边那格**，左边保持「手动记录 · 未开始」；手动段反之。
    ///    两格各表达自己那种记录，别再把自动段写成"手动记录 · 记录中"。</summary>
    private void RenderCapStateText()
    {
        if (!_capActive) return;
        var sec = Math.Max(0, (DateTime.Now - _capSince).TotalSeconds);
        if (_capAuto)
        {
            AutoState.Text = Loc.T("自动记录 · 记录中 ") + Humanize.Clock((int)sec);
            return;
        }
        CapState.Text = Loc.T("手动记录 · 记录中 ") + Humanize.Clock((int)sec);
    }

    /// <summary>
    /// 日志没在写（总开关关着 / 目录写不进去）时，「开始记录」和「自动记录」都不会有任何产出 ——
    /// 直接禁用并写明原因，比让用户点了再弹一句"没有日志可截"干净（一个控件只表达一件事）。
    ///
    /// ⚠️ 只闸这三件跟"写"有关的控件：清理、打开目录、总开关本身都不受影响 ——
    ///    它们操作的是**磁盘上已经存在的文件**，日志关着也该能用。
    /// ⚠️ **正在记的那一段例外**（2026-10-29 修）：sink 中途写坏（盘满 / 权限变了）时
    ///    `active` 还是 true、`healthy` 已经 false —— 这时若把「结束并导出」也禁用，
    ///    这一段就**永远收不了尾**（按钮灰着，只能重启，而重启等于把这段丢掉）。
    ///    开始要闸、结束不闸：结束只读文件 + 写一个导出文件，不依赖 sink。
    /// ⚠️ 同一条例外也适用于**自动档的开关**（2026-11-08）：自动段在录时，手动那颗按钮
    ///    是灰的（不是它那一段），此时若把开关也禁用，就没有任何入口能结束这一段了 ——
    ///    关掉开关正是「立刻收尾并导出」（见 LogCapture.SetAuto）。反向（打开）不需要例外：
    ///    sink 坏着时 StartLocked 本来就不会开录。
    /// </summary>
    private void ApplyLogGate(bool ready, string? reason)
    {
        _logReady = ready;
        UpdateCapEnabled();
        AutoSwitch.IsEnabled = ready || (_capActive && _capAuto);
        AutoTempSlider.IsEnabled = ready;
        if (ready || _capActive) return;

        var why = string.IsNullOrEmpty(reason) ? Loc.T("日志没在写") : reason;
        CapHint.Text = Loc.T($"{why}；先打开上面的「写日志文件」");
        AutoHint.Text = Loc.T($"{why}；先打开上面的「写日志文件」");
    }

    /// <summary>
    /// 「开始记录」这颗按钮什么时候可点 —— 三条规则的唯一出口。
    ///
    /// ① 日志没在写 ⇒ 不许**开始**（没有任何产出）；
    /// ② 正在记的那一段**永远可以结束**：结束只读文件 + 写一个导出文件，不依赖 sink；
    /// ③ 自动档正在录时不许再手动开一段（后端也会拒："已经在记录了"）——
    ///    按钮灰着、说明由 <see cref="RenderCapture"/> 写在 hint 里，别让用户点了才挨一句错。
    /// </summary>
    private void UpdateCapEnabled()
    {
        var manualOn = _capActive && !_capAuto;
        CapButton.IsEnabled = !_busy && (manualOn || (!_capActive && _logReady));
    }

    // ---------------------------------------------------------------- 自动记录

    private void RenderAuto(AboutCaptureDto cap)
    {
        var on = cap.Auto == true;
        // 自动档**这一刻是不是正在录一段**（与"开关开着"是两件事：开着也可能没触发）
        var running = cap.AutoRunning == true;
        var temp = (int)(cap.AutoTemp ?? 90);

        // ⚠️ 点的颜色只表达一件事：**这一刻有没有在记录**（2026-10-29 用户问「怎么手动是灰点、
        //    自动是绿点」）。原来这里的点跟"开关开着"走，左边跟"正在录"走 —— 同一张卡里
        //    两个点两种语义，看着就是"凭什么它绿我灰"。开关状态由标题文字 + 开关自己表达，
        //    不占这个点；两块统一：绿 = 正在写这一段，灰 = 没在写。
        AutoBox.SetResourceReference(Border.BorderBrushProperty, running ? "OkBrush" : "LineBrush");
        AutoDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            running ? "OkBrush" : "DimBrush");
        AutoDot.Opacity = running ? 1 : 0.35;
        // 同上：呼吸脉冲已删。

        // 「记录中 mm:ss」由计时器每秒刷（RenderCapStateText）：自动段**只在这一格**显示，
        // 不再借左边「手动记录」那格。起点优先用 RenderCapture 记下的 since，没有就退回后端秒数。
        var secs = _capSince == default
            ? (int)(cap.Seconds ?? 0)
            : (int)Math.Max(0, (DateTime.Now - _capSince).TotalSeconds);
        AutoState.Text = running
            ? Loc.T("自动记录 · 记录中 ") + Humanize.Clock(secs)
            : on ? Loc.T($"自动记录 · 开（≥{temp}°C）") : Loc.T("自动记录 · 关");

        // 与左边手动那块同一句式：怎么开始 → 怎么结束 → 产物。
        // ⚠️ 正在录的那几秒换成「这一次是为什么开的」（2026-11-08 用户报「没到温度又开始记录了」：
        //    真正触发的是传感器那条 ERR，而界面只有"记录中"，看着就像阈值算错了）。
        //    这一行只放短句：右侧钉着开关、盒子只有半幅宽，长句会折成两行把整张卡顶高。
        //    完整说法（回落后自动结束并存成文件）放 ToolTip。
        var why = cap.AutoReason;
        if (running)
        {
            AutoHint.Text = Loc.T("本次自动触发：") + (string.IsNullOrEmpty(why) ? Loc.T("已触发") : why);
            AutoHint.ToolTip = Loc.T("达到阈值或出现新的错误即自动开始这一段的记录；回落后自动结束并存成 capture-*.log");
        }
        else
        {
            AutoHint.Text = on
                ? Loc.T($"达到 {temp}°C 或出现新错误即自动记一段，回落后自动结束并存成文件")
                : Loc.T("打开后，达到阈值或出现新错误即自动记一段，回落后自动结束并存成文件");
            AutoHint.ToolTip = null;
        }

        AutoSwitch.IsOn = on;

        // 滑块真值回写：闸住 ValueChanged，否则每次拉数据都会走一遍「防抖 → 提交」。
        // 正在拖的时候不回写（否则拉到一半被刷回旧值，两边打架），与背光档位同一处理。
        if (AutoTempSlider.IsMouseCaptureWithin) return;

        _autoTempSyncing = true;
        try
        {
            AutoTempSlider.Value = Math.Clamp(temp, (int)AutoTempSlider.Minimum, (int)AutoTempSlider.Maximum);
            AutoTempValue.Text = temp.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _autoTempSyncing = false;
        }
    }

    // ---------------------------------------------------------------- 占用

    private void RenderUsage(LogUsageDto? u)
    {
        if (u is null || u.Ok != true)
        {
            LogUsage.Text = Loc.T("读取失败：后端可能未启动，请重启控制中心");
            ClearButton.IsEnabled = false;
            return;
        }

        // 采集包躺在同一个 logs\ 里，但**不是日志**：不单列的话这行会报"共 0 B · 1 个文件"，
        // 而目录里已经堆了几百 KB 的 adopt-*，用户看到的就是"清理清不掉的东西越积越多"。
        var logFiles = u.Files ?? 0;
        var logBytes = u.Bytes ?? 0;
        var packFiles = u.PackFiles ?? 0;
        var packBytes = u.PackBytes ?? 0;

        var parts = new List<string>
        {
            Loc.T($"共 {Humanize.TryBytes(logBytes + packBytes) ?? "0 B"} · {logFiles + packFiles} 个文件"),
        };
        if (u.CcFiles is { } ccf && ccf > 0) parts.Add(Loc.T($"日志 {ccf} 个（{Humanize.TryBytes(u.CcBytes)}）"));
        if (u.OldFiles is { } of && of > 0) parts.Add(Loc.T($"轮转旧档 {of} 个（{Humanize.TryBytes(u.OldBytes)}）"));
        if (u.CapFiles is { } cf && cf > 0) parts.Add(Loc.T($"区间导出 {cf} 个（{Humanize.TryBytes(u.CapBytes)}）"));
        if (u.CrashFiles is { } crf && crf > 0) parts.Add(Loc.T($"崩溃现场 {crf} 个（{Humanize.TryBytes(u.CrashBytes)}）"));
        if (u.DumpFiles is { } df && df > 0) parts.Add(Loc.T($"界面转储 {df} 个（{Humanize.TryBytes(u.DumpBytes)}）"));
        if (packFiles > 0) parts.Add(Loc.T($"采集包 {packFiles} 个（{Humanize.TryBytes(packBytes)}）"));
        // 机型档案**不在**"共 N 个文件"里（那在 devices\，不在这条目录下）：单独说
        if (u.ProfileFiles is { } pf && pf > 0)
            parts.Add(Loc.T($"机型档案 {pf} 个（{Humanize.TryBytes(u.ProfileBytes)}，另存）"));
        LogUsage.Text = string.Join(" · ", parts);
        var tip = u.Dir ?? "";
        if (u.ProfileFiles is { } n && n > 0) tip += Loc.T("\n机型档案：") + u.ProfileDir;
        if (u.DumpFiles is { } dfn && dfn > 0)
            tip += Loc.T("\n界面转储（ui-stall-*.dmp）只保留最近 2 份，更早的自动清理");
        LogUsage.ToolTip = tip;

        // 日志清空了但还留着采集包 / 本机档案时按钮仍要可点 —— 否则"清理它们"没有入口
        ClearButton.IsEnabled = logFiles > 0 || packFiles > 0 || (u.ProfileFiles ?? 0) > 0;
    }

    // ================================================================ 写入

    /// <summary>开始 / 结束（同一颗按钮两态）：状态以**后端返回**为准，不靠界面自己翻。</summary>
    private async void Cap_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var stopping = _capActive;
        _busy = true;
        CapButton.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => _api.Post(
                stopping ? "/api/app/log/capture/stop" : "/api/app/log/capture/start", new JsonObject()));

            if (!result.Ok)
            {
                Toast(result.Why(stopping ? Loc.T("结束记录失败") : Loc.T("开始记录失败")), false);
                // 失败也要把状态对齐：后端说没在记就回到"未在记录"，别卡在"记录中"
                if (result.Raw?["capture"] is JsonObject cap)
                    RenderCapture(cap.Deserialize<AboutCaptureDto>(ApiResponse.JsonOptions) ?? new AboutCaptureDto());
                else LoadAbout();
                return;
            }

            if (stopping)
            {
                var ex = result.Raw?["export"];
                var file = ex?["file"] is JsonValue fv && fv.TryGetValue(out string? f) ? f : Loc.T("日志");
                var lines = ex?["lines"]?.ToString();
                Toast(Loc.T($"已导出 {file}（{(lines ?? "?")} 行）"), true);
            }
            else
            {
                Toast(Loc.T("已开始记录：复现问题后按「结束并导出」"), true);
            }

            if (result.Raw?["capture"] is JsonObject cap2)
                RenderCapture(cap2.Deserialize<AboutCaptureDto>(ApiResponse.JsonOptions) ?? new AboutCaptureDto());
            else LoadAbout();
            LoadUsage();     // 顺手对齐占用（导出会多一个文件）
        }
        finally
        {
            _busy = false;
            UpdateCapEnabled();   // 日志关着时别顺手把它又点亮；自动段在录时也不许手动再开一段
        }
    }

    /// <summary>
    /// 日志总开关：关 = 后端立刻放开文件句柄（此后一行都不落盘），开 = 立刻接着写。
    /// 状态**以返回值为准**（成功后重新拉一次 about），开关不自己翻 —— 与自动记录那颗同一纪律。
    /// 关掉不删任何历史文件，要腾空间请用下面的「清理」。
    /// </summary>
    private async void LogSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var want = !LogSwitch.IsOn;
        _busy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/settings",
                new JsonObject { ["log_enabled"] = want }));
            var note = result.Raw?["note"] is JsonValue nv && nv.TryGetValue(out string? ns) ? ns : null;
            Toast(result.Ok ? (note ?? (want ? Loc.T("已开始写日志") : Loc.T("已停止写日志")))
                : result.Why(Loc.T("切换日志开关失败")), result.Ok);
        }
        finally
        {
            _busy = false;
            LoadAbout();      // 无论成败都回到真值
        }
    }

    private async void Auto_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var want = !AutoSwitch.IsOn;
        _busy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/settings",
                new JsonObject { ["log_auto"] = want }));
            var note = result.Raw?["note"] is JsonValue nv && nv.TryGetValue(out string? ns) ? ns : null;
            Toast(result.Ok ? (note ?? (want ? Loc.T("已开启自动记录") : Loc.T("已关闭自动记录")))
                : result.Why(Loc.T("自动记录保存失败")), result.Ok);
        }
        finally
        {
            _busy = false;
            LoadAbout();      // 无论成败都回到真值
        }
    }

    /// <summary>
    /// 触发温度滑块：只改读数，停手 350ms 才提交（拖动中每一格都发 POST 会把
    /// presets.log 写爆，而且返回的快照会把滑块拽回去 —— 与背光档位同一个处理）。
    /// </summary>
    private void AutoTemp_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var t = (int)Math.Round(AutoTempSlider.Value);
        AutoTempValue.Text = t.ToString(CultureInfo.InvariantCulture);
        if (_autoTempSyncing) return;

        _autoTempTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _autoTempTimer.Stop();
        _autoTempTimer.Tick -= AutoTempTimer_Tick;
        _autoTempTimer.Tick += AutoTempTimer_Tick;
        _autoTempTimer.Start();
    }

    private void AutoTempTimer_Tick(object? sender, EventArgs e)
    {
        _autoTempTimer?.Stop();
        if (_busy) { _autoTempTimer?.Start(); return; }   // 有别的写在跑：下一拍再试
        _ = CommitAutoTempAsync((int)Math.Round(AutoTempSlider.Value));
    }

    private async Task CommitAutoTempAsync(int t)
    {
        _busy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/settings",
                new JsonObject { ["log_auto_temp"] = t }));
            var back = result.Raw?["log_auto_temp"]?.ToString();
            Toast(result.Ok ? Loc.T($"触发温度：{back ?? t.ToString(CultureInfo.InvariantCulture)}°C")
                : result.Why(Loc.T("触发温度保存失败")), result.Ok);
        }
        finally
        {
            _busy = false;
            LoadAbout();      // 无论成败都回到真值
        }
    }

    /// <summary>
    /// 清理：先拉实时占用 → 确认框摆出"删几个、多大" → 才真删（删除不可逆）。
    ///
    /// 采集包（logs\adopt-*）与机型档案（devices\*.json）**默认都不清**：前者是要发给作者的
    /// 交付物，后者是本机采出来的偏移 —— 只有确认框里明确选"都清"才带上
    /// `packs:true` / `profiles:true`。
    /// 档案目录是源码仓库时后端会拒（那是手改真源），这里连选项都不摆。
    /// ⚠️ 采集包原来**根本清不掉**（只认三类日志文件，界面还报 0 B，2026-11-08 用户报）。
    /// </summary>
    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        ClearButton.IsEnabled = false;
        LogUsageDto? usage;
        try
        {
            usage = await Task.Run(() => _api.LogUsage());
        }
        catch
        {
            usage = null;
        }
        ClearButton.IsEnabled = true;

        if (usage is null || usage.Ok != true)
        {
            Toast(Loc.T("读取日志占用失败，请稍后重试"), false);
            return;
        }

        var cap = usage.CapFiles is { } cf && cf > 0 ? Loc.T($"（其中区间导出 {cf} 个）") : "";
        var logFiles = usage.Files ?? 0;
        var logText = Loc.T($"日志：{logFiles} 个文件，合计 {Humanize.TryBytes(usage.Bytes) ?? "0 B"}{cap}。\n")
                      + Loc.T("会删掉 logs 目录里的日志文件：当天与历史日志（cc-*.log）、轮转旧档（cc-*.old.log）、")
                      + Loc.T("区间记录导出（capture-*.log）、崩溃现场（crash-*.log）、界面转储（ui-stall-*.dmp）。正在写的那份当天日志也会被清掉，随后立刻新建一份空的继续写。");

        var profFiles = usage.ProfileFiles ?? 0;
        var profCleanable = usage.ProfileCleanable != false;
        var packFiles = usage.PackFiles ?? 0;
        var withProfiles = false;
        var withPacks = false;

        var hasProfiles = profFiles > 0 && profCleanable;
        var hasPacks = packFiles > 0;

        if (hasPacks || hasProfiles)
        {
            // 三个问题一次问清：只清日志（保守默认） / 连采集包、档案一起清 / 取消
            // ⚠️ 默认必须是「只清日志」：采集包是要发给作者的交付物、档案是本机标定结果，
            //    回车就把它们删掉是绝不能接受的默认态。
            var extra = new System.Text.StringBuilder(logText);

            if (hasPacks)
            {
                var names = usage.PackNames ?? [];
                var list = string.Join("\n", names.Take(4).Select(n => "  · " + n));
                if (names.Count > 4) list += Loc.T($"\n  · 另有 {names.Count - 4} 个");
                extra.Append(Loc.T("\n\n采集包：")).Append(packFiles)
                     .Append(Loc.T(" 个，合计 ")).Append(Humanize.TryBytes(usage.PackBytes) ?? "0 B")
                     .Append(Loc.T("（logs\\adopt-*.json 与同名 .txt —— 「一键采集」生成、要发给作者的那份）"))
                     .Append(list.Length > 0 ? "\n" + list : "");
            }

            if (hasProfiles)
            {
                var names = usage.ProfileNames ?? [];
                var list = string.Join("\n", names.Take(4).Select(n => "  · " + n));
                if (names.Count > 4) list += Loc.T($"\n  · 另有 {names.Count - 4} 个");
                extra.Append(Loc.T("\n\n机型档案：")).Append(profFiles)
                     .Append(Loc.T(" 个，合计 ")).Append(Humanize.TryBytes(usage.ProfileBytes) ?? "0 B")
                     .Append(Loc.T("（一键采集给本机存的温度/转速偏移）"))
                     .Append(list.Length > 0 ? "\n" + list : "")
                     .Append(Loc.T("\n删掉后要重启控制中心才会回落到内置档案；重启之前仍在用内存里那份。"));
            }

            extra.Append(Loc.T("\n\n删除后都不可恢复。"));

            var allLabel = hasPacks && hasProfiles ? Loc.T("全部清掉")
                : hasPacks ? Loc.T("日志和采集包都清")
                : Loc.T("日志和档案都清");

            var pick = await UiDialog.ChooseAsync(this, Loc.T("清理日志，还是连采集包/档案一起清？"),
                extra.ToString(),
                [
                    ("logs", Loc.T("只清日志"), true, false),
                    ("all", allLabel, false, true),
                    ("cancel", Loc.T("取消"), false, false),
                ]);
            if (pick is null or "cancel") return;
            withPacks = pick == "all" && hasPacks;
            withProfiles = pick == "all" && hasProfiles;
        }
        else
        {
            // 没有采集包 / 档案要清（或档案在源码目录里不给清）：维持原来的二选一
            var profNote = profFiles > 0 && !profCleanable
                ? Loc.T($"\n\n机型档案 {profFiles} 个在源码仓库目录里，本次不会动它们。")
                : "";
            var go = await UiDialog.ConfirmAsync(this, Loc.T("清理日志文件？"),
                logText + Loc.T("\n\n删除后不可恢复。") + profNote,
                Loc.T("确认清理"), Loc.T("取消"), danger: true);
            if (!go) return;
        }

        _busy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/log/clear",
                new JsonObject { ["packs"] = withPacks, ["profiles"] = withProfiles }));
            if (result.Ok)
            {
                var deleted = Long(result.Raw?["deleted"]);
                var freed = Long(result.Raw?["freed"]);
                var packDeleted = Long(result.Raw?["packs_deleted"]);
                var packFreed = Long(result.Raw?["packs_freed"]);
                var profDeleted = Long(result.Raw?["profiles_deleted"]);
                var profFreed = Long(result.Raw?["profiles_freed"]);

                // 回执要把"删了几类"说全 —— 只报日志会让用户以为采集包还躺在那里
                var what = new List<string> { Loc.T($"{deleted} 个日志/转储") };
                if (packDeleted > 0) what.Add(Loc.T($"{packDeleted} 个采集包"));
                if (profDeleted > 0) what.Add(Loc.T($"{profDeleted} 个机型档案"));

                var tail = profDeleted > 0 ? Loc.T("；重启后档案才回落") : "";
                Toast(Loc.T($"已清理 {string.Join(" + ", what)}，")
                      + Loc.T($"释放 {Humanize.TryBytes(freed + packFreed + profFreed) ?? "0 B"}{tail}"), true);

                // 采集包删掉了就别再在界面上指着它（「提交采集包」那个按钮会指向不存在的文件）
                if (packDeleted > 0 && _adoptPackPath is { Length: > 0 } pack
                    && !System.IO.File.Exists(pack))
                {
                    _adoptPackPath = null;
                    AdoptSubmitButton.Visibility = Visibility.Collapsed;
                    AdoptHint.Text = Loc.T("采集包已随这次清理删除 —— 要发给作者的话请重新采集。");
                }

                if (profDeleted > 0)
                {
                    AdoptRestartButton.Visibility = Visibility.Collapsed;
                    AdoptState.Text = Loc.T("本机档案已清理（重启后回落内置档案）");
                }

                // 后端拒了档案/没删掉（源码目录 / 被占用）：日志已经清了，这里只补一句实话
                if (Text(result.Raw?["profile_error"]) is { Length: > 0 } why)
                    Toast(why, false);
                if (Text(result.Raw?["packs_error"]) is { Length: > 0 } pwhy)
                    Toast(pwhy, false);
            }
            else
            {
                Toast(result.Why(Loc.T("清理失败")), false);
            }
        }
        finally
        {
            _busy = false;
            LoadUsage();
            LoadAbout();
        }
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var result = await Task.Run(() => _api.Post("/api/app/log/open", new JsonObject()));
        if (!result.Ok) Toast(result.Why(Loc.T("打不开日志目录")), false);
    }

    /// <summary>「崩溃现场 · 打开文件」：在资源管理器里选中最新那份崩溃现场文件。</summary>
    private async void CrashOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var body = new JsonObject();
        if (_crashFile is { Length: > 0 } f) body["select"] = f;
        var result = await Task.Run(() => _api.Post("/api/app/log/open", body));
        if (!result.Ok) Toast(result.Why(Loc.T("打不开崩溃现场文件")), false);
    }

    // ================================================================ 小工具

    private void Toast(string text, bool ok) => (Window.GetWindow(this) as MainWindow)?.Toast(text, ok);

    /// <summary>JsonElement? → 字符串（log.path/file、capture.since 采样时可能是 null）。</summary>
    private static string? Str(System.Text.Json.JsonElement? el)
        => el is { } e && e.ValueKind == System.Text.Json.JsonValueKind.String ? e.GetString() : null;

    /// <summary>
    /// JsonNode? → 字符串。
    /// ⚠️ 与 <see cref="Str"/> 分开：`ActResult.Raw` 是 **JsonObject**（JsonNode 家族），
    ///    不是 JsonElement —— 混用会得到一串"无法从 JsonNode 转换为 JsonElement?"的编译错。
    /// </summary>
    private static string? Text(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>
    /// JsonNode? → long。数字节点可能是 int / long / double（后端用哪个类型装箱不一定），
    /// 所以按**字面量**解析，不用 `TryGetValue&lt;long&gt;`（强类型节点会抛）。
    /// </summary>
    private static long Long(JsonNode? n)
        => n is not null
           && long.TryParse(n.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
            ? v
            : 0;

    /// <summary>
    /// 把「已运行」按基准 + 单调时钟算出来。基准是**后端给的秒数**，不是本页打开的时刻 ——
    /// 这样切页拉到的快照与秒表严格一致，不会因为"这一页什么时候构造的"而错位。
    /// 时钟用 <see cref="Environment.TickCount64"/>（不是 DateTime.Now）：改系统时间/夏令时不会把它算歪。
    /// </summary>
    private void RenderUptime()
    {
        if (_upBaseSec < 0) { _uptimeValue.Text = "--"; return; }
        var extra = (Environment.TickCount64 - _upBaseTick) / 1000;
        _uptimeValue.Text = Humanize.Uptime(_upBaseSec + Math.Max(0, extra));
    }
}
