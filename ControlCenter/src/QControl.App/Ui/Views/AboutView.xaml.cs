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

    internal AboutView(LocalApi api, bool aboutOnly = false)
    {
        _api = api;
        InitializeConsole(new ConsoleLayout(this), aboutOnly);
        _adoptSegs = [AdoptSeg1, AdoptSeg2, AdoptSeg3, AdoptSeg4];
        HideAdoptProgress();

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

        _devValue = new TextBlock();
        _portValue = MakeInfoRow(Loc.T("监听端口"));
        _startedValue = MakeInfoRow(Loc.T("启动时间"));
        _uptimeValue = MakeInfoRow(Loc.T("已运行"));

        // 硬件防护三行：能力检测 / 活动告警 / 最近一条（数据来自 GET /api/guard）
        _guardCapValue = MakeInfoRow(Loc.T("防护能力"), GuardKv);
        _guardActiveValue = MakeInfoRow(Loc.T("活动告警"), GuardKv);
        _guardLastValue = MakeInfoRow(Loc.T("最近告警"), GuardKv);
        // 「程序在等什么、还剩多久」必须写出来：MSR 写入后要稳定 60 秒才确认，
        // 这段时间里崩溃会自动回退 —— 用户得看得见这个窗口。
        _guardWriteValue = MakeInfoRow(Loc.T("写入确认"), GuardKv);

        // 区间计时：记录中每秒刷一次「正在记录 mm:ss」
        _capTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _capTimer.Tick += (_, _) => RenderCapStateText();

        // 记录状态对时（手动 / 自动两格）：2 秒一次；采集进度有常驻脉动动画，
        // 刷新时钟必须留住 Normal 优先级（Background 会被动画时钟饿死）。
        _pollTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromSeconds(2),
        };
        _pollTimer.Tick += (_, _) => SyncCapture();

        // 「已运行」的秒表（与上面那个分开：区间计时只在记录中跑，这个要一直跑）
        _uptimeTimer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromSeconds(1) };
        _uptimeTimer.Tick += (_, _) => RenderUptime();

        // 触发温度滑块：点轨道直接跳
        AutoTempSlider.IsMoveToPointEnabled = true;
        AutoTempSlider.ValueChanged += AutoTemp_Changed;

        RenderAuthorLinks(true);

        Loaded += (_, _) =>
        {
            if (aboutOnly)
            {
                RenderUpdate(_api.Update());
                return;
            }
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
        if (_diagnosticRows != null || _profileName != null)
        {
            line.Padding = new Thickness(0,3,0,3);
            line.MinHeight = 24;
            value.FontWeight = FontWeights.Bold;
        }
        line.Child = grid;
        (host ?? InfoKv).Children.Add(line);
        return value;
    }

    /// <summary>三颗外链按钮：地址空/不合法 ⇒ 降透明度 + 「待补充」徽章（.lnkbtn.off 的语义）。</summary>
    private void RenderAuthorLinks(bool compact)
    {
        SetupLink(GithubButton, compact ? "GitHub" : Loc.T("GitHub 仓库"), AuthorLinks["github"]);
        SetupLink(GiteeButton, compact ? "Gitee" : Loc.T("Gitee 仓库"), AuthorLinks["gitee"]);
        SetupLink(BiliButton, compact ? Loc.T("哔哩哔哩") : Loc.T("B 站主页"), AuthorLinks["bilibili"]);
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
                var detail = Loc.T(node?["detail"]?.GetValue<string>());
                var name = CapName(key);
                if (!available) off.Add(name);
                details.Add($"{(available ? "✓" : "✗")} {name}{(Loc.IsEnglish ? ": " : "：")}{detail}");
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
                var title = Loc.T(n?["title"]?.GetValue<string>() ?? "告警");
                titles.Add(title);
                tips.Add(title + (Loc.IsEnglish ? ": " : "：") + Loc.T(n?["detail"]?.GetValue<string>()));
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
            _guardLastValue.Text = $"{at}  {Loc.T(title)}{(first["acked"]?.GetValue<bool>() == true ? Loc.T("（已读）") : "")}";
            _guardLastValue.ToolTip = Loc.T(first["detail"]?.GetValue<string>());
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
        if (_product != null && _profileInfo != null)
        {
            var identity = _api.ReadProfileIdentity();
            _product.Text = identity.Product ?? "";
            _product.ToolTip = identity.Product;
            ((FrameworkElement)_product.Parent).Parent.SetValue(VisibilityProperty,string.IsNullOrWhiteSpace(identity.Product) ? Visibility.Collapsed : Visibility.Visible);
            _profileInfo.Text = string.Join(" · ",new[] { identity.Vendor,identity.Mold?.Split('（')[0] }
                .Where(x => !string.IsNullOrWhiteSpace(x)));
            _profileInfo.ToolTip = identity.Mold;
            _profileInfo.Visibility = _profileInfo.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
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
        var offReason = Loc.T(log.OffReason);   // 后端给的原文（"日志总开关已关闭" / "--no-log" / 目录不可写）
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
            ? $"{(string.IsNullOrEmpty(file) ? Loc.T("（今天还没有内容）") : file)} · {log.Dir ?? ""}"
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
