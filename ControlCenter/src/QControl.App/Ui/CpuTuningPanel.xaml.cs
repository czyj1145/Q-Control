using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QControl.Core.Power;

namespace QControl.App.Ui;

/// <summary>
/// CPU 调校面板：三套配置（c1/c2/c3）各自独立，点行即切换（2026-11-29）。
///
/// 嵌在性能页左卡里 —— 进入时整张卡替换掉"系统模式"视图，点「‹ 返回」换回去。
/// 配置行**和电源计划同款**（PlanRow / PlanRowOn 长条，上下排列），选中态一眼可见；
/// 行尾 ✎ 是显式的改名入口（双击太隐蔽，用户看不出来能改）。
/// 与系统模式**无关**：切办公/游戏/狂暴不会改动这里选的配置。
/// 数值一律以**读回来的真值**为准，不拿滑块上的值冒充。
/// </summary>
internal partial class CpuTuningPanel : UserControl
{
    private LocalApi? _api;

    private readonly Dictionary<string, Button> _rows = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _nameLabels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _nameEdits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _pencils = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _vals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Slider> _voltSliders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _voltValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _voltMv = new(StringComparer.Ordinal);

    private static (string Plane, string Label, string Tip)[] VoltPlanes =>
    [
        ("core", "Core", Loc.T("Core 平面：CPU 核心。主力欠压项，掉压先表现为算错 / 蓝屏")),
        ("cache", "P Cache", Loc.T("P Cache 平面：P 核缓存 / Ring（MSR 0x150 的 Cache 域）。掉压往往先从这里崩")),
        ("e_cache", "E Cache", Loc.T("E Cache 平面：E 核 L2 缓存（Atom L2 平面）")),
        ("gt", "GT", Loc.T("GT 平面：核显 slice，独显直连下基本不影响")),
        ("gt_unslice", "GT Unslice", Loc.T("GT Unslice 平面：核显未切片域 / 媒体引擎，编解码与显示用")),
        ("sa", "SA", Loc.T("SA 平面：System Agent（内存控制器 / PCIe），压太狠先表现为内存不稳")),
    ];

    private string _active = "c1";
    private int? _pl1, _pl2;
    private bool _syncing;
    private bool _busy;

    /// <summary>已发起的"拉真值"序号：只渲染最新那一次（见 <see cref="Reload"/>）。只在 UI 线程自增。</summary>
    private int _reloadSeq;

    /// <summary>当前这组控件能不能改（总开关 / TS / 通道状态），由 ApplyLockState 维护。</summary>
    private bool _canEdit;

    /// <summary>本次运行已确认 CPU 拒收 FIVR 欠压写入（固件欠压保护 / Windows 虚拟化）：停用六路偏移，功耗墙仍可调。</summary>
    private bool _undervoltBlocked;

    /// <summary>失败那一路的实测证据（「Core：-50 → 0 mV」）与拦截来源，供状态行点名具体开关。</summary>
    private string? _undervoltEvidence;
    private string? _undervoltBlockSource;

    /// <summary>
    /// 上一次回填到滑块上的值（= 这一拍的基线）。「应用」只提交**偏离基线**的字段，
    /// 免得"只改 PL1、顺手把当前 MSR 里的六路欠压一起写成我们的配置"
    /// （2026-11-29 用户报「TS 的配置怎么显示在我们的 CPU 配置里」——
    ///  六路欠压的旧值往往就是 ThrottleStop 留下的，全量提交等于把它抄进这套配置）。
    /// </summary>
    private int? _basePl1, _basePl2;

    private readonly Dictionary<string, int> _baseMv = new(StringComparer.Ordinal);

    /// <summary>当前渲染的是不是 AMD 平台（按 CPU 厂商自动切换：Intel 显示 PL1/PL2+六路欠压，AMD 显示 SPL/sPPT/fPPT）。</summary>
    private bool _amd;
    private bool _hasRendered;
    internal (bool Ts,bool Xtu)? DisplayedOwner { get; private set; }
    private LocalApi.CpuPowerInfo? _latestPower;
    private int? _spl, _sppt, _fppt;
    private int? _baseSpl, _baseSppt, _baseFppt;
    private bool _amdSaved;
    private bool _amdSaveOnly;

    /// <summary>正在改名的那一套（null = 不在改名）。**唯一**的改名状态源，别再拿 TextBox.Visibility 判。</summary>
    private string? _renaming;

    /// <summary>这一拍鼠标按在 ✎ 上（隧道事件先置位，LostFocus 据此拒绝提交）。</summary>
    private bool _pencilDown;

    /// <summary>
    /// 这一拍点击只用来"关掉改名输入框"，别再当成"切配置"（切配置要写 MSR，不能让一次点空白带上去）。
    /// </summary>
    private bool _swallowRowClick;

    /// <summary>已挂上窗口级「点别处就保存」的窗口（只在 Loaded 里挂一次）。</summary>
    private Window? _clickHost;

    /// <summary>一条要给用户看见的短消息（改名成功 / 失败）：面板自己没有提示条，交给托管方弹。</summary>
    public event Action<string, bool>? Notice;

    internal CpuTuningPanel()
    {
        InitializeConsole(new Views.ConsoleLayout(this));
        BuildConfigRows();
        BuildVoltRows();

        Pl1Slider.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            Pl1Value.Text = CpuPowerLimit.Label((int)Math.Round(e.NewValue));
            // 拖 PL1 也会把 PL2 拖进"低于 PL1"的非法区 ⇒ 提示和应用按钮都要跟着变
            RefreshPlPairState();
        };
        Pl2Slider.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            Pl2Value.Text = CpuPowerLimit.Label((int)Math.Round(e.NewValue));
            RefreshPlPairState();
        };
        SplSlider.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            SplValue.Text = WattsLabel((int)Math.Round(e.NewValue));
            RefreshAmdPairState();
        };
        SpptSlider.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            SpptValue.Text = WattsLabel((int)Math.Round(e.NewValue));
            RefreshAmdPairState();
        };
        FpptSlider.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            FpptValue.Text = WattsLabel((int)Math.Round(e.NewValue));
            RefreshAmdPairState();
        };

        // 每次变成可见（进入这个视图）都重新拉一次真值 —— 外面可能刚切过系统模式 / 配置。
        IsVisibleChanged += (_, _) => { if (IsVisible) Reload(); };

        // ⚠️ 改名时"点输入框外 = 保存"**不能只靠 LostFocus**（2026-11-29 21:26 用户报「点输入框外没保存」）：
        //    只有点到**能拿焦点**的东西（Button / Slider / 另一个 TextBox）焦点才会走；点在卡片空白、
        //    TextBlock、图标上，焦点原地不动 ⇒ LostFocus 根本不触发，输入框就一直挂着。
        //    ⇒ 改成窗口级 PreviewMouseDown 判"点哪儿了"，见 OnAnywhereMouseDown。
        Loaded += (_, _) => HookClickHost();
    }

    /// <summary>把窗口级点击监听挂上（同一窗口只挂一次，宿主换了才重挂）。</summary>
    private void HookClickHost()
    {
        var w = Window.GetWindow(this);
        if (w is null || ReferenceEquals(w, _clickHost)) return;
        if (_clickHost is not null)
        {
            _clickHost.PreviewMouseDown -= OnAnywhereMouseDown;
            _clickHost.Deactivated -= OnHostDeactivated;
        }
        _clickHost = w;
        w.PreviewMouseDown += OnAnywhereMouseDown;
        // 切到别的程序时窗口不会收到鼠标事件，焦点也留在原处 ⇒ 单独按"失活"收尾
        w.Deactivated += OnHostDeactivated;
    }

    private void OnHostDeactivated(object? sender, EventArgs e)
    {
        if (_renaming is { } key) CommitRename(key);
    }

    /// <summary>
    /// 窗口里任何一次按下（冒泡之前，隧道阶段）：正在改名的输入框之外 ⇒ 保存并退出。
    ///
    /// 白名单两处：
    /// ① 输入框自己（点进去改字、拖选）；
    /// ② **本行**的 ✎ —— 那是"改主意了、直接退出"的入口，由它自己的处理负责撤销。
    /// 点别的行的 ✎ 不算白名单：先保存这一行，再进那一行（否则会同时开两个输入框）。
    /// </summary>
    private void OnAnywhereMouseDown(object sender, MouseButtonEventArgs e)
    {
        _swallowRowClick = false;          // 每次按下重算，免得上一拍的"吞点击"漏到这一拍
        if (_renaming is not { } key) return;
        if (!_nameEdits.TryGetValue(key, out var edit)) return;

        var src = e.OriginalSource as DependencyObject;
        if (IsInside(src, edit)) return;
        if (_pencils.TryGetValue(key, out var ownPencil) && IsInside(src, ownPencil)) return;

        // 点在配置行上（可能是另一行）：这一拍只当"关掉输入框"，别顺手把配置切了
        if (_rows.Values.Any(b => IsInside(src, b))) _swallowRowClick = true;

        CommitRename(key);
    }

    /// <summary>node 是不是 host 自己或它的子元素（Visual / 逻辑树都走）。</summary>
    private static bool IsInside(DependencyObject? node, DependencyObject host)
    {
        for (var n = node; n is not null; n = ParentOf(n))
            if (ReferenceEquals(n, host)) return true;
        return false;

        static DependencyObject? ParentOf(DependencyObject d)
            => d is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
    }

    /// <summary>注入后端访问口（构造由 XAML 完成，拿不到构造参数）。</summary>
    public void Attach(LocalApi api)
    {
        _api = api;
        if (IsVisible) Reload();
    }

    /// <summary>托管方主动要求刷新（外面切了套之后）。</summary>
    public void Refresh() => Reload();

    /// <summary>
    /// 只同步 TS 接管带来的**启用态 / 提示行**，不重拉配置、不回填滑块。
    /// ⚠️ 别拿 <see cref="Reload"/> 代替：TS 启停是外面每拍探到的状态翻转，
    ///    用 Reload 会把用户拖了但还没点「应用」的滑块冲回已存值（2026-11-29）。
    /// ⚠️ 真值由托管方传进来（那一拍本来就读过一次）：这里再自己读一回，等于在 UI 线程上
    ///    多跑一次 MSR + 进程快照，而拿到的还是同一份数据。
    /// </summary>
    public void RefreshTsState(LocalApi.CpuPowerInfo p)
    {
        // ⚠️ 作废在途的 Reload（2026-12-11 异步化引入）：这一拍的 TS 状态翻转是刚探到的真值，
        //    而 Reload 已是后台读 —— 它可能早在翻转之前就发出去了。那一帧晚到时若不拦住，
        //    Render 会把翻转前的旧状态再画一遍：TS 明明已接管，滑块/按钮却又被解锁。
        //    这里只让旧帧作废，**不**重拉配置：重拉会冲掉用户拖了但没点「应用」的草稿。
        // ⚠️ AMD 平台没有 TS/XTU 接管这一说，锁状态只由 RenderAmd 维护：这里**不能**碰 _reloadSeq，
        //    否则面板刚打开时外面那一拍 RefreshTsState 会把在途的首次 Reload 作废，
        //    界面就停在 Intel 布局的旧状态上（2026-12-17 截图复核发现）。
        if (_amd || string.Equals(p.Vendor, "amd", StringComparison.OrdinalIgnoreCase))
        {
            if (_amd && _hasRendered && !_busy)
            {
                var liveOk = p.AmdLive?["ok"] is JsonValue liveValue
                    && liveValue.TryGetValue<bool>(out var liveReady) && liveReady;
                // 首次渲染时 SMU 读不到 ⇒ 没有滑块基线（也没法拖出草稿）；通道恢复后要补一次
                // 完整渲染，否则基线一直是 null，滑块与「应用」永久停在等待通道恢复的样子。
                if (liveOk && _baseSpl is null)
                {
                    RenderAmd(p);
                    return;
                }
                RenderConfigRows(p);
                ApplyAmdLockState(p, liveOk);
            }
            return;
        }
        // 首次 Reload 还没回来时也**不能**作废它（面板刚打开、后台读较慢时会被外面每拍一次的
        // RefreshTsState 把首帧冲掉，滑块/配置行永远停在"读取中…"）；把这份更新后的状态留到
        // Render 收尾时用，等首帧把控件填好再按它锁。
        if (!_hasRendered)
        {
            _latestPower = p;
            return;
        }
        _reloadSeq++;
        ApplyLockState(p);
    }

    /// <summary>
    /// 三套配置各一行：与电源计划完全同款的 Button 样式（PlanRow / PlanRowOn），
    /// 行内 [名字] [墙值] [✎改名]。✎ 用 TextBlock + Handled，避免冒泡trigger外层切换。
    /// </summary>
    private void BuildConfigRows()
    {
        foreach (var key in AppState.CpuConfigKeys)
        {
            var row = new DockPanel();

            var pencil = new TextBlock
            {
                Text = "✎",
                FontSize = 13,
                Cursor = Cursors.Hand,
                Margin = new Thickness(12, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = Loc.T("改这套的名字"),
            };
            pencil.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
            // ⚠️ 改名交互**定稿**（2026-11-29 21:25 用户拍板）：
            //    点第 1 次 ✎ = 进改名；点第 2 次 ✎ = **直接退出、一个字都不存**（不是"保存并退出"）。
            //    理由：改了名没法后悔，得给用户一条"我改主意了"的退路。要保存就按 Enter 或点别处。
            //    ⚠️ 别再"优化"成 SaveAndExit —— 11-29 那晚来回改了好几轮，最后又退回这一版。
            // "点别处 = 保存"由窗口级 OnAnywhereMouseDown 保证，**别指望 LostFocus**（见构造函数里的注）。
            // ⚠️ 改名状态用**字段**记，不靠 TextBox 的 Visibility 判：按下鼠标这一拍里输入框可能先丢焦点
            //    （LostFocus → 提交），谁先谁后由 WPF 决定 —— 用 Visibility 判就等于赌顺序。
            //    现在 Preview（隧道，一定早于丢焦点）先记下"这次按在 ✎ 上"，LostFocus 一律不提交。
            pencil.PreviewMouseLeftButtonDown += (_, _) => _pencilDown = true;
            pencil.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                if (_renaming == key) CancelRename(key);   // 再点 ✎ = 只退出，一个字都不存（定稿，别改）
                else BeginRename(key);
                _pencilDown = false;
            };
            pencil.MouseLeftButtonUp += (_, e) => { e.Handled = true; _pencilDown = false; };
            DockPanel.SetDock(pencil, Dock.Right);
            row.Children.Add(pencil);

            var val = new TextBlock
            {
                Text = "—",
                FontSize = 11,
                VerticalAlignment = VerticalAlignment.Center,
            };
            val.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
            DockPanel.SetDock(val, Dock.Right);
            row.Children.Add(val);

            var nameHost = new Grid();
            var label = new TextBlock
            {
                // 档位名是中文原文（配置 1/2/3），英文界面要翻；用户自己改过的名字查不到就原样显示。
                Text = Loc.T(AppState.CpuConfigLabel(key)),
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var edit = new TextBox
            {
                Visibility = Visibility.Collapsed,
                FontSize = 12,
                Padding = new Thickness(2, 0, 2, 0),
                BorderThickness = new Thickness(0, 0, 0, 1),
                VerticalAlignment = VerticalAlignment.Center,
            };
            edit.SetResourceReference(TextBox.TemplateProperty, "FieldTemplate");
            edit.SetResourceReference(TextBox.BackgroundProperty, "Panel2Brush");
            edit.SetResourceReference(TextBox.ForegroundProperty, "TxtBrush");
            edit.MouseLeftButtonDown += (_, e) => e.Handled = true;
            edit.MouseLeftButtonUp += (_, e) => e.Handled = true;
            // 按在 ✎ 上的那次丢焦点**不提交**（那次要的是"退出"，见上面 Preview 的注）
            edit.LostFocus += (_, _) => { if (!_pencilDown) CommitRename(key); };
            edit.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) CommitRename(key);
                if (e.Key == Key.Escape) CancelRename(key);
            };
            nameHost.Children.Add(label);
            nameHost.Children.Add(edit);
            row.Children.Add(nameHost);

            var button = new Button
            {
                Content = row,
                Tag = key,
                Style = (Style)FindResource("PlanRow"),
                Height = 41,   // 与电源计划行同高；定死后 TextBox 进出不会撑高这一行
                ToolTip = Loc.T("点这一行切到这套配置（立即写进 CPU）"),
            };
            button.Click += (_, _) =>
            {
                // 这一拍是"点空白处关掉改名框" → 只保存名字，**不切配置**（切配置要写 MSR）
                if (_swallowRowClick) { _swallowRowClick = false; return; }
                SwitchTo(key);
            };

            {
                val.Visibility = Visibility.Collapsed;
                button.Height = 35;
                button.Padding = new Thickness(5,2,5,2);
                button.Margin = new Thickness(2,0,2,0);
                pencil.Margin = new Thickness(2,0,0,0);
                pencil.Padding = new Thickness(3,5,3,5);
                label.FontSize = 13;
                label.HorizontalAlignment = HorizontalAlignment.Stretch;
                label.SetBinding(ToolTipProperty,new System.Windows.Data.Binding("Text") { Source=label });
                edit.MaxLength = 16;
            }
            _profiles.Children.Add(button);
            _rows[key] = button;
            _nameLabels[key] = label;
            _nameEdits[key] = edit;
            _pencils[key] = pencil;
            _vals[key] = val;
        }
    }

    /// <summary>六路欠压各占一行、各自一条滑块（CPU 视图现在有纵向空间）。</summary>
    private void BuildVoltRows()
    {
        // 行的结构**只有一种**：标题行（名字在左、读数在右）+ 一条滑块；行与行 10px。
        // ⚠️ 别再回到"固定 44 行高 + 行内 7 的补偿边距"（2026-11-29 用户：「间距合理一点，统一一点」）：
        //    44 减掉内容高之后剩下的那点余量说不清属于谁，六行看着就是六种间距。
        //    现在行高由内容决定，间距只写在一处。
        for (var index = 0; index < VoltPlanes.Length; index++)
        {
            var (plane, label, tip) = VoltPlanes[index];
            var row = new StackPanel { ToolTip = tip };
            if (index > 0) row.Margin = new Thickness(0, 10, 0, 0);

            var head = new Grid();
            var name = new TextBlock { Text = label, FontSize = 11 };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TxtBrush");
            var val = new TextBlock { Text = "…", FontSize = 11, HorizontalAlignment = HorizontalAlignment.Right };
            val.SetResourceReference(TextBlock.ForegroundProperty, "TxtBrush");
            head.Children.Add(name);
            head.Children.Add(val);

            var slider = new Slider
            {
                Style = (Style)FindResource("RangeSlider"),
                Minimum = CpuVoltageLimit.Min,
                Maximum = CpuVoltageLimit.Max,
                SmallChange = 5,
                LargeChange = 10,
                TickFrequency = 5,
                IsSnapToTickEnabled = true,
                Margin = new Thickness(0, 6, 0, 0),
            };
            slider.ValueChanged += (_, e) =>
            {
                if (_syncing) return;
                var mv = (int)Math.Round(e.NewValue);
                _voltMv[plane] = mv;
                // 0 的文案是「不偏移」，英文界面要走词典；数值那几路翻不动就原样返回。
                val.Text = Loc.T(CpuVoltageLimit.Label(mv));
            };

            row.Children.Add(head);
            row.Children.Add(slider);
            {
                row.Margin = new Thickness(0,3,0,3);
                row.MinHeight = 44;
                name.FontSize = val.FontSize = 12;
                head.Children.Remove(name);
                head.Children.Remove(val);
                row.Children.Clear();
                row.Children.Add(name);
                val.MinWidth = 48;
                val.Margin = new Thickness(6,0,0,0);
                var line = Views.ConsoleLayout.Pair(slider,val);
                line.MinHeight = 24;
                row.Children.Add(line);
                _voltages.Children.Add(Views.ConsoleLayout.Well(row));
            }
            _voltSliders[plane] = slider;
            _voltValues[plane] = val;
        }
    }

    /// <summary>
    /// 从后端拉一次真值（后台），回来交给 <see cref="Render"/> 刷新三行 + 编辑区。
    ///
    /// ⚠️ **异步**（2026-12-11）：`CpuPower()` 这条链要开 PawnIO 句柄读 MSR、拍一次进程快照
    ///    判 ThrottleStop，通道退避时几百毫秒起 —— 以前整块挂在 UI 线程上，
    ///    进视图、切完配置、点「重读通道」都各冻一下（同 AboutView.xaml.cs 那条规矩）。
    /// ⚠️ 只渲染**最后发起**那次：切套紧挨着轮询时，先发后到的旧快照会把刚写回的值盖掉，
    ///    界面就成了"点了应用没生效"。
    /// </summary>
    private void Reload()
    {
        if (_api is null) return;
        var api = _api;
        var mine = ++_reloadSeq;
        Run(api.CpuPower, p =>
        {
            if (mine != _reloadSeq) return;   // 后面还有一拍在路上 ⇒ 这份作废
            Render(p);
        });
    }

    /// <summary>
    /// 后台跑一趟，回 UI 线程收尾。
    /// 窗口已经关了（Dispatcher 停了）就静默丢弃，不然每次关窗都会在日志里留一条像 bug 的异常；
    /// 后台抛异常走 <paramref name="fail"/>，免得按钮永久停在禁用态、连逃生口都没了。
    /// </summary>
    private void Run<T>(Func<T> work, Action<T> done, Action? fail = null)
    {
        Task.Run(work).ContinueWith(t =>
        {
            var ok = t.Status == TaskStatus.RanToCompletion;
            var value = ok ? t.Result : default!;
            try
            {
                Dispatcher.BeginInvoke(new Action(() => { if (ok) done(value); else fail?.Invoke(); }));
            }
            catch { /* 窗口已关，结果没地方放 */ }
        }, TaskScheduler.Default);
    }

    /// <summary>写这一套配置：期间占住 <c>_busy</c>（挡连点、置灰按钮），回执后解锁并重拉真值。</summary>
    private void Write<T>(Func<T> work, Action<T> done)
    {
        _busy = true;
        void Finish()
        {
            _busy = false;
            Reload();
        }
        Run(work, r => { done(r); Finish(); }, Finish);
    }

    /// <summary>拿到真值后刷新三行 + 编辑区（只在 UI 线程调用）。</summary>
    private void Render(LocalApi.CpuPowerInfo p)
    {
        _active = p.ActiveConfig ?? "c1";
        _displayedEnabled = p.CpuEnabled;

        // 按 CPU 厂商自动切换：AMD 机型（已标定 R16 Pro）显示 SPL/sPPT/fPPT，其余仍是 Intel 的 PL1/PL2+六路欠压。
        var isAmd = string.Equals(p.Vendor, "amd", StringComparison.OrdinalIgnoreCase);
        if (isAmd != _amd)
        {
            _amd = isAmd;
            ApplyPlatformVisibility();
        }
        if (_amd)
        {
            RenderAmd(p);
            return;
        }

        // ⚠️ 这里的滑块编辑的是**这一套配置**，不是"CPU 此刻的读数"（2026-11-29 用户报
        //    「TS 的配置怎么会显示在我们的 CPU 配置里面」）：以前回填的是 MSR 实时值，
        //    ThrottleStop 一开、或者它刚退出把值留在寄存器里，面板上摆的就是**它的**数值，
        //    看着像"我们的配置"。现在一律回填这套自己存的值（后端 `configs[key]`，缺省即
        //    档案初始值，已含六路）；硬件此刻是多少不在这里冒充。
        var tsOn = p.TsRunning;
        var mine = p.Configs?[_active] as JsonObject;

        _pl1 = Int(mine, "pl1_w");
        _pl2 = Int(mine, "pl2_w");

        // 起点顺序：配置 → 固件副本（DPTF / MCHBAR）→ MSR 实读 → 档案给的默认值。
        // 最后那层是给"通道暂时读不到"兜底的：只影响滑块起点，不点应用不写盘；
        // 通道恢复（自动重试 / 唤醒 / 点「重读通道」）后照常按配置生效。
        // ⚠️ 不能拿 MSR 现值当默认：ThrottleStop 只改 MSR，它留下的 80 W 会被摆成
        //    "这套的墙" —— 那正是要避免的。
        var shownPl1 = _pl1 ?? p.DptfPl1 ?? p.Pl1 ?? p.DefaultPl1;
        var shownPl2 = _pl2 ?? p.MmioPl2 ?? p.Pl2 ?? p.DefaultPl2;

        // 仍没有 PL2 ⇒ 用 PL1 保底，保证是一对合法值（别把「应用」锁死）。
        if (shownPl2 is null && shownPl1 is { } onlyPl1) shownPl2 = onlyPl1;

        // 拼出来不合法（PL2 < PL1）⇒ 先退回 MSR；MSR 也不行就抬到 PL1。
        if (shownPl1 is { } w1 && shownPl2 is { } w2 && w2 < w1)
            shownPl2 = p.Pl2 is { } m2 && m2 >= w1 ? m2 : w1;

        // 上限跟着起点放大：别的机型原厂墙可能高于本机默认量程（如 PL2 200 W）。
        Pl1Slider.Maximum = Math.Max(CpuPowerLimit.Pl1Max, shownPl1 ?? 0);
        Pl2Slider.Maximum = Math.Max(CpuPowerLimit.Pl2Max, shownPl2 ?? 0);

        RenderConfigRows(p);

        _syncing = true;
        if (shownPl1 is { } raw1) Pl1Slider.Value = raw1;
        if (shownPl2 is { } raw2) Pl2Slider.Value = raw2;
        // 数值就显示数值，不加「固件」之类的后缀（PL2 上那句尤其多余）。
        Pl1Value.Text = shownPl1 is { } s1 ? CpuPowerLimit.Label(s1) : "—";
        Pl2Value.Text = shownPl2 is { } s2 ? CpuPowerLimit.Label(s2) : "—";

        // 基线 = 滑块这一刻显示的值（配置值优先，没存过就用 MSR 真值）。
        // 「应用」只提交偏离基线的字段，所以"没存过"不会再变成"把默认值写进去"。
        _basePl1 = shownPl1;
        _basePl2 = shownPl2;

        _voltMv["core"] = Int(mine, "core_mv") ?? 0;
        _voltMv["cache"] = Int(mine, "cache_mv") ?? 0;
        _voltMv["e_cache"] = Int(mine, "e_cache_mv") ?? 0;
        _voltMv["gt"] = Int(mine, "gt_mv") ?? 0;
        _voltMv["gt_unslice"] = Int(mine, "gt_unslice_mv") ?? 0;
        _voltMv["sa"] = Int(mine, "sa_mv") ?? 0;
        foreach (var (plane, _, _) in VoltPlanes)
        {
            var mv = _voltMv[plane];
            _voltValues[plane].Text = Loc.T(CpuVoltageLimit.Label(mv));
            _voltSliders[plane].Value = Math.Clamp(mv, CpuVoltageLimit.Min, CpuVoltageLimit.Max);
            _baseMv[plane] = mv;
        }
        _syncing = false;

        _hasRendered = true;
        var lockState = _latestPower ?? p;
        _latestPower = null;
        ApplyLockState(lockState);
    }

    /// <summary>
    /// 「偏移电压」标题下那一行：**固件（BIOS / XTU）已经写进 0x150 的偏移**。
    ///
    /// 为什么必须有这行（2026-12-13）：滑块拉到 0 时界面写「不偏移」，那**不是**
    /// "电压偏移是 0" —— 我们的做法是这一路一个字节都不写，硬件上仍是 BIOS / 其它工具
    /// 设的值。不说清的话，用户会以为软件把他的偏移抹掉了（或者反过来，以为软件在骗人）。
    /// </summary>
    private void SetBiosLine(LocalApi.CpuPowerInfo p)
    {
        var parts = new List<string>(3);
        if (p.BiosOffsets is { } o)
        {
            foreach (var (plane, label, _) in VoltPlanes)
            {
                if (o[plane] is JsonValue v && v.TryGetValue<int>(out var mv) && mv != 0)
                    parts.Add($"{label} {CpuVoltageLimit.Label(mv)}");
            }
        }

        if (parts.Count > 0)
        {
            BiosLine.Text = Loc.T($"固件（BIOS）已写入的电压偏移：{string.Join(" · ", parts)}。")
                            + Loc.T("选择「不偏移」时不写入该项，偏移由固件维持。");
            BiosLine.Visibility = Visibility.Visible;
            return;
        }

        // 没采到基线（同一开机的第二次启动 / 那次 TS 在跑）：不必提，写入行为与它无关
        BiosLine.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// 只刷新「能不能改」和那行说明 —— 滑块 / 基线 / 配置行文字都不动，
    /// 这样 TS 启停不会把没应用的草稿冲掉。
    /// </summary>
    private void ApplyLockState(LocalApi.CpuPowerInfo p)
    {
        DisplayedOwner = (p.TsRunning,p.XtuRunning);
        var tsOn = p.TsRunning;
        var xtuOn = p.XtuRunning;
        var locked = tsOn || xtuOn;      // 两个工具写的是同一批 MSR，任一个在跑都得让路
        foreach (var key in AppState.CpuConfigKeys)
            if (_rows.TryGetValue(key, out var btn))
                btn.IsEnabled = p.CpuEnabled && !_busy && !locked;

        // 通道暂时读不到也**不锁死编辑区**：配置可以先改，通道恢复后再写入
        // （2026-12-03 用户：「不要让用户调不了 PL1/PL2，又没办法手动恢复」）。
        // 只有 TS / XTU 接管、或总开关关着才禁用 —— 那两种是明确的"现在别动"。
        // ⚠️ 先算出来再给下面各处用：原来这句排在滑块赋值之后，Pl1/Pl2 滑块拿到的是
        //    上一拍的 _canEdit —— TS 刚接管时编辑区与按钮都灰了，唯独滑块还是活的。
        _canEdit = p.CpuEnabled && !locked;

        var key2 = AppState.CpuConfigKeys.Contains(_active) ? _active : "c1";
        var name2 = (p.Configs?[key2] is JsonObject co ? Str(co, "name") : null)
                    ?? AppState.CpuConfigLabel(key2);
        // 起点来自基线（这套存的墙，没存过就是这一拍 MSR 的真值）。两条都拿不到才真的没法调。
        var hasWallBase = _basePl1 is not null && _basePl2 is not null;
        var wallSaved = _pl1 is not null && _pl2 is not null;   // 只影响下面那句文案
        Pl1Slider.IsEnabled = _canEdit && hasWallBase;
        Pl2Slider.IsEnabled = _canEdit && hasWallBase;
        foreach (var (plane, _, _) in VoltPlanes)
            if (_voltSliders.TryGetValue(plane, out var slider))
                slider.IsEnabled = _canEdit && !_undervoltBlocked;

        EditBlock.IsEnabled = _canEdit;
        ResetButton.IsEnabled = _canEdit && !_busy;

        // 通道完全可读（MSR 有值 + MCHBAR 的 PL2 也读到）时不显示重试；
        // 欠压被拒时例外：留一个手动入口供解除限制后重新检测。
        var msrOk = p.PlAvailable || p.VoltAvailable;
        var channelReadable = msrOk && p.MmioPl2 is not null;
        RetryButton.Visibility = channelReadable && !_undervoltBlocked ? Visibility.Collapsed : Visibility.Visible;
        RetryButton.IsEnabled = !_busy;

        // 常态不占地方；只有"这条通道现在不按你的安排走"时才占一行说明
        // 配置没存过墙不再占这一行：数值旁已经标了「固件」，那是一句信息、不是故障。
        // 只有"现在这条通道不按你的安排走"（TS 接管 / 总开关关 / 读不到 / 欠压被禁）才露脸。
        // 固件（DPTF）上限低于这套设的 PL1 时，这一行必须露脸：否则界面写着 110 W、
        // CPU 实际只跑 55 W，用户只会得出「PL1 设了不生效」的结论（2026-12-18 反馈）。
        var capped = p.DptfPl1 is { } capNow && _basePl1 is { } setPl1 && setPl1 > capNow;
        StateLine.Visibility = locked || !p.CpuEnabled || !hasWallBase || !msrOk || capped || _undervoltBlocked
            ? Visibility.Visible : Visibility.Collapsed;
        if (tsOn)
            StateLine.Text = Loc.T("ThrottleStop 正在运行：功耗墙与偏移电压由它接管 —— 下面显示的是你这一套配置自己存的值，")
                             + Loc.T("不是它此刻的设定。想在这里调，先退出它。");
        else if (xtuOn)
            StateLine.Text = Loc.T("Intel XTU 正在运行：功耗墙与偏移电压由它接管 —— ")
                             + Loc.T("这里写入的值会被它随后改回，界面显示的是你这一套配置自己存的值。")
                             + Loc.T("想在这里调，先退出 XTU。");
        else if (!p.CpuEnabled)
            StateLine.Text = Loc.T("CPU 配置已关闭：当前按固件值运行。重新打开会套用选中的那套。");
        else if (_undervoltBlocked)
        {
            var head = Loc.T("电压偏移未生效")
                       + (_undervoltEvidence is { Length: > 0 } ev ? $"（{ev}）" : "");
            StateLine.Text = head + (_undervoltBlockSource switch
            {
                "memory_integrity" => Loc.T("：Windows 内存完整性已开启；到「设备安全性 → 核心隔离」关闭后点「重读通道」。"),
                "virtualization" => Loc.T("：Hyper-V / 虚拟化正在运行；关闭后重启并点「重读通道」。"),
                "bios" => Loc.T("：Windows 内存完整性与 Hyper-V 均未开启，需关 BIOS 的 Undervolt Protection（无此项即固件锁定）。"),
                _ => Loc.T("：请检查 BIOS 欠压保护与 Windows 内存完整性 / 虚拟化，解除后点「重读通道」。"),
            });
        }
        else if (!msrOk)
            StateLine.Text = Loc.T($"当前在用「{name2}」。MSR 通道现在不可用")
                             + (p.TuneReason is { Length: > 0 } why ? $"（{why}）" : "")
                             + Loc.T("；下面可以先改配置，点「重读通道」或等它自动恢复后再应用。");
        else if (!hasWallBase)
            StateLine.Text = Loc.T($"当前在用「{name2}」。这套还没有功耗墙记录，也读不到 CPU 当前墙；这里只能调欠压。");
        else if (!wallSaved)
        {
            // 这不是"读取出错"，是这套配置还没存过完整的墙：滑块上摆的是固件那份
            // （DPTF / MCHBAR），点「应用」之前 CPU 实际还是原来的墙 —— 必须说清，
            // 否则界面写 110 / 157、CPU 跑 80 / 80，就成了骗人。
            var what = _pl1 is null && _pl2 is null ? Loc.T("还没设过功耗墙") : Loc.T("的 PL2 还没设");
            StateLine.Text = Loc.T($"当前在用「{name2}」。这套{what}，滑块上是固件默认 ")
                             + Loc.T($"{_basePl1} / {_basePl2} W；点「应用」会成对写入并存进这套")
                             + Loc.T("（在那之前 CPU 仍按原来的墙跑）。");
        }
        else
            StateLine.Text = p.DptfPl1 is { } cap
                ? Loc.T($"当前在用「{name2}」。固件按系统模式给出的上限是 {cap} W —— ")
                  + (_basePl1 is { } minePl && minePl > cap
                        ? Loc.T($"这套设的 {minePl} W 高于它，实际仍只有 {cap} W。")
                        : Loc.T("这套设的值更严，实际按这套跑。"))
                : Loc.T($"当前在用「{name2}」。读不到固件那份上限（实际值以 CPU 里的 MSR 为准）。");

        // ⚠️ ApplyButton 不在这里直给：PL2 低于 PL1 时即使通道可用也不能点「应用」
        SetBiosLine(p);
        RefreshPlPairState();
    }

    /// <summary>
    /// 按**界面上正显示的两个值**判配对（拖动时就要跟着变，不读回包）。
    /// 先过一遍带当前值的钳制，免得滑块还停在 Minimum 时误报。
    /// </summary>
    private (int Pl1, int Pl2) ShownWalls()
        => (CpuPowerLimit.ClampPl1((int)Math.Round(Pl1Slider.Value), _basePl1 ?? _pl1 ?? 0),
            CpuPowerLimit.ClampPl2((int)Math.Round(Pl2Slider.Value), _basePl2 ?? _pl2 ?? 0));

    /// <summary>非法配对：显示 PL2 下方那行警告，并把「应用」置灰（复位仍可用作逃生口）。</summary>
    private void RefreshPlPairState()
    {
        // 这套没存过墙时墙那两行不参与提交，滑块上的 15W 只是控件下限。
        // 拿它去判 PL2 < PL1 会把「应用」永久置灰 —— 连欠压都改不了。
        if (_basePl1 is null || _basePl2 is null)
        {
            Pl2Warn.Text = "";
            Pl2Warn.Visibility = Visibility.Collapsed;
            ApplyButton.IsEnabled = _canEdit && !_busy;
            return;
        }

        var (pl1, pl2) = ShownWalls();
        var error = CpuPowerLimit.PairError(pl1, pl2);
        Pl2Warn.Text = error ?? "";
        Pl2Warn.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        ApplyButton.IsEnabled = _canEdit && !_busy && error is null;
    }

    private static int? Int(JsonObject? o, string key)
        => o?[key] is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;

    private static string? Str(JsonObject? o, string key)
        => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // ---------------- 配置命名：行尾 ✎ 显式入口，就地编辑 ----------------

    private void BeginRename(string key)
    {
        if (_busy || !_nameLabels.TryGetValue(key, out var label)) return;
        var edit = _nameEdits[key];
        if (_renaming == key) { CancelRename(key); return; }
        edit.Text = label.Text;
        label.Visibility = Visibility.Collapsed;
        edit.Visibility = Visibility.Visible;
        _renaming = key;
        edit.Focus();
        edit.SelectAll();
    }

    /// <summary>
    /// 退出改名但**不保存**（再点一次 ✎ 走这里）。
    ///
    /// ⚠️ 这是**定稿行为**（2026-11-29 21:25 用户：「算了，还是直接退出吧，万一用户不想修改了没法回退」）：
    ///    再点 ✎ = 放弃这次改动，不写盘。要保存请按 Enter 或点输入框外。
    ///    别再按旧注释改成「保存并退出」—— 那样用户改名后没有反悔的余地。
    ///    ① 状态字段清空 —— 之后任何一次 LostFocus 提交都会在 `_renaming != key` 处直接返回；
    ///    ② 输入框文字还原成原名 —— 就算有谁在这之前已经触发了提交，也命中"名字没变"不写盘。
    ///    别再靠 TextBox.Visibility 判状态：收起输入框就会丢焦点，而丢焦点与 Visibility 的先后
    ///    由 WPF 决定，赌顺序必然翻车。
    /// </summary>
    private void CancelRename(string key)
    {
        _renaming = null;
        if (_nameLabels.TryGetValue(key, out var label) && _nameEdits.TryGetValue(key, out var edit))
            edit.Text = label.Text;
        if (_nameEdits.TryGetValue(key, out var e2)) e2.Visibility = Visibility.Collapsed;
        if (_nameLabels.TryGetValue(key, out var l2)) l2.Visibility = Visibility.Visible;
    }

    private void CommitRename(string key)
    {
        if (_renaming != key) return;      // 不在改名（或已经取消过）⇒ 一个字都不写
        _renaming = null;
        var edit = _nameEdits[key];
        var label = _nameLabels[key];

        var name = edit.Text.Trim();
        edit.Visibility = Visibility.Collapsed;
        label.Visibility = Visibility.Visible;

        if (name.Length is 0 or > 16)
        {
            Notice?.Invoke(Loc.T("名字要 1~16 个字（改名字只影响显示，不影响配置）"), false);
            return;
        }
        if (name == label.Text || _api is null) return;

        var api = _api;
        // ⚠️ 后台写（同 PerfView.CommitCfgRename）：这个 POST 同步落盘 model.json，
        //    磁盘一慢整窗就冻 —— 而它挂在 LostFocus / 点空白 / 窗口失活三条路上，最容易撞上。
        //    不走 Write<>：改名不动配置数值，重拉一次真值会把用户拖了没应用的滑块冲回已存值。
        Run(() => api.Post("/api/power/cpu-config/name", new JsonObject { ["key"] = key, ["name"] = name }),
            r =>
            {
                if (!r.Ok)
                {
                    Notice?.Invoke(r.Why(Loc.T("改名失败")), false);
                    return;
                }
                label.Text = name;
                Notice?.Invoke(Loc.T($"已改名为「{name}」"), true);
            },
            () => Notice?.Invoke(Loc.T("改名失败：没写进去。"), false));
    }

    /// <summary>后端报告 CPU 拒收电压偏移时，记下锁定状态、实测证据与拦截来源；写入成功则解除锁定。</summary>
    private void RememberUndervoltBlocked(JsonObject? raw)
    {
        if (raw is null) return;
        if (raw["undervolt_blocked"] is JsonValue bv && bv.TryGetValue<bool>(out var blocked) && blocked)
        {
            _undervoltBlocked = true;
            string? S(string k) => raw[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            int? I(string k) => raw[k] is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
            var plane = S("undervolt_failed_plane");
            var want = I("undervolt_wanted_mv");
            var got = I("undervolt_readback_mv");
            _undervoltEvidence = plane is { Length: > 0 } p && want is not null && got is not null
                ? $"{p}：{want} → {got} mV"
                : null;
            _undervoltBlockSource = S("undervolt_block_source");
            return;
        }
        // 限制解除后用户可能直接点「复位」清零（复位按钮不受 _undervoltBlocked 限制）：
        // 电压写成功就同步解锁，别让滑块与状态行继续停在"未生效"。
        if (raw["volt_failed"] is JsonValue fv && fv.TryGetValue<bool>(out var voltFailed) && voltFailed)
            return;
        if (raw["volt_written"] is JsonValue wv && wv.TryGetValue<bool>(out var wrote) && wrote)
        {
            _undervoltBlocked = false;
            _undervoltEvidence = null;
            _undervoltBlockSource = null;
        }
    }

    /// <summary>
    /// 「重读通道」：丢掉 MSR / MCHBAR 的模块缓存，重新打开并读一次。
    /// 用于驱动重装、睡眠唤醒后句柄失效、或 60 秒自动退避还没到点时的强制恢复。
    /// </summary>
    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (_api is null || _busy) return;
        var api = _api;
        _undervoltBlocked = false;      // 手动重读 = 重新检测欠压写入权限
        _undervoltEvidence = null;
        _undervoltBlockSource = null;
        RetryButton.IsEnabled = false;
        if (_amd)
        {
            Write(() => api.RecoverCpuChannel(), p =>
            {
                var live = p.AmdLive;
                var ok = live?["ok"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
                var why = live?["error"] is JsonValue ev && ev.TryGetValue<string>(out var es) ? es : Loc.T("原因未知");
                Notice?.Invoke(ok ? Loc.T("已重新读取 SMU 限值。") : Loc.T("读取仍失败：") + why, ok);
            });
            return;
        }
        Write(() => api.RecoverCpuChannel(), p =>
        {
            var ok = p.PlAvailable || p.VoltAvailable || p.MmioPl2 is not null;
            Notice?.Invoke(ok
                ? Loc.T("通道已重新打开。")
                : Loc.T("通道仍不可用：") + (p.TuneReason ?? Loc.T("原因未知")) + Loc.T("（驱动没装或不是管理员时只能重装 PawnIO）。"), ok);
        });
    }

    /// <summary>点行 = 切到那一套（立即写 MSR）。</summary>
    internal string DisplayedConfig => _active;
    private bool _displayedEnabled;

    internal void SyncConfig(LocalApi.CpuPowerInfo power)
    {
        if (_busy || power.ActiveConfig is not { Length: > 0 } key) return;
        if (_hasRendered && key == _active && _displayedEnabled == power.CpuEnabled) return;
        _reloadSeq++;
        _latestPower = null;
        Render(power);
    }

    private void SwitchTo(string key)
    {
        if (_busy || _api is null || key == _active) return;
        var api = _api;
        Write(() => api.Post("/api/power/cpu-config", new JsonObject { ["active"] = key }),
              r => { if (!r.Ok) Notice?.Invoke(r.Why(Loc.T("切换失败")), false); });
    }

    /// <summary>把滑块写进 CPU，并记进当前这套配置。</summary>
    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _api is null) return;
        if (_amd)
        {
            ApplyAmd_Click();
            return;
        }
        var api = _api;

        // 防线：TS 在跑时按钮已是灰的，这条只为挡住"回车 / 连点"这类绕过路径。
        // ⚠️ 这一读跟着写入一起放后台（见 Write）：CpuPower() 要开句柄读 MSR + 拍进程快照，
        //    同步点在 UI 线程上就是"点一下应用冻一下"。后端写入侧本来就拦着 TS（同一份守卫），
        //    这里只是提前给一句人话，所以取"发起写入那一刻"的值，不取界面上一拍前的旧状态。

        // ⚠️ 只提交**偏离基线**的字段（2026-11-29 用户报「TS 的配置怎么显示在我们的 CPU
        //    配置里」的另一半）：以前是全量提交，用户只动 PL1，滑块上那六路欠压（往往还是
        //    ThrottleStop 留在寄存器里的值）也会被一起写进这套配置 —— 那就成了"我们的配置
        //    里凭空多出一份别人的欠压"。没动过的项一个字节都不发。
        var (pl1, pl2) = ShownWalls();

        // 按钮灰着仍挡不住「回车 / 连点」这类路径，这里再拦一次。只提示、不替用户改数。
        // 这套配置还没存完整墙时，滑块上是固件那份的起点（110/157），点「应用」就把它
        // 成对存进这套 —— 否则用户"什么都不改"就永远补不全，只能一直看着未存完整。
        var wallsSaved = _pl1 is not null && _pl2 is not null;
        var wallsChanged = CpuPowerLimit.WallsChanged(_basePl1, _basePl2, pl1, pl2)
                           || (!wallsSaved && _basePl1 is not null && _basePl2 is not null);
        if (wallsChanged && CpuPowerLimit.PairError(pl1, pl2) is { } pairError)
        {
            Notice?.Invoke(pairError, false);
            RefreshPlPairState();
            return;
        }

        var body = new JsonObject { ["key"] = _active };
        var changed = 0;

        // 功耗墙**成对**提交：写入通道按"只要动了一条就校验这一对"来拦，
        // 只发 pl1_w 会把 PL2 留在旧值上 —— 界面上看到的和真正写进 CPU 的对不上。
        // ⚠️ 这套还没存过墙（新机型没观测到固件墙）时基线是 null，滑块停在 Minimum=15 ——
        //    那不是用户选的 15W。就地改个欠压就把 15/15 发出去，CPU 会被限到几乎跑不动。
        if (wallsChanged)
        {
            body["pl1_w"] = pl1;
            body["pl2_w"] = pl2;
            changed++;
        }

        foreach (var (plane, _, _) in VoltPlanes)
        {
            var mv = _voltMv.TryGetValue(plane, out var v) ? v : 0;
            if (_baseMv.TryGetValue(plane, out var bm) && mv == bm) continue;
            body[plane + "_mv"] = mv;
            changed++;
        }

        if (changed == 0)
        {
            Notice?.Invoke(Loc.T("这套没有改动：滑块上的值和配置里存的一样。"), false);
            return;
        }

        var key = _active;
        var name = _nameLabels.TryGetValue(key, out var l) ? l.Text : key;
        ApplyButton.IsEnabled = false;
        // null = 这一拍发现 ThrottleStop / XTU 在跑 ⇒ 一个字都不写（后端同样会拒，这里给的是人话）
        Write<(ActResult? Res, bool Ts, bool Xtu)>(() =>
            {
                var p = api.CpuPower();
                return p.TsRunning || p.XtuRunning
                    ? (null, p.TsRunning, p.XtuRunning)
                    : (api.Post("/api/power/cpu-config", body), false, false);
            },
            v =>
            {
                if (v.Res is not { } res)
                {
                    Notice?.Invoke(v.Ts
                        ? Loc.T("ThrottleStop 正在运行：请先退出它，再在此调整。")
                        : Loc.T("Intel XTU 正在运行：请先退出，再在此调整。"), false);
                    return;
                }
                // ⚠️ 别写进 StateLine：那一行常态是收起的（只在接管 / 总开关关着时露脸），
                //    写进去等于"点了没反应"。操作回执一律走 Notice（托管方弹提示条）。
                // ⚠️ 后端可能同时带回固件侧上限告警（MSR 写了但 DPTF 更严）：必须原样说出来，
                //    不能只写"已生效"——那正是用户报「PL1 设了没用」时最误导的一句。
                RememberUndervoltBlocked(res.Raw);   // Finish() 随后 Reload() → Render() 按这个状态锁住六路偏移
                var warn = res.Raw?["warning"] is JsonValue wv && wv.TryGetValue<string>(out var ws) ? ws : null;
                Notice?.Invoke(res.Ok ? Loc.T($"已写进「{name}」。") + (warn ?? "") : res.Why(Loc.T("应用失败")),
                               res.Ok && warn is null);
            });
    }

    /// <summary>这一套回到初始值（c1/c2/c3 = 档案里的 110/55/35 W），六路偏移电压写回 0 mV；没有初始墙值就只复位电压那一栏。</summary>
    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _api is null) return;
        if (_amd)
        {
            ResetAmd_Click();
            return;
        }
        var api = _api;
        var key = _active;
        var name = _nameLabels.TryGetValue(key, out var l) ? l.Text : key;

        ResetButton.IsEnabled = false;
        Write(() =>
        {
            var p = api.CpuPower();
            int? d1 = p.DefaultPl1, d2 = p.DefaultPl2;
            var hasDefaults = d1 is not null && d2 is not null;
            // 初始值本身若是一对非法墙（档案写坏 / 别的机型实测值写反了），也不能照着写进去。
            var defaultPairError = hasDefaults ? CpuPowerLimit.PairError(d1!.Value, d2!.Value) : null;
            var writeWalls = hasDefaults && defaultPairError is null;

            // ⚠️ 没配过初始墙的机型（档案没实测值、也没开机观测到固件墙）不是"不能复位"：
            //    项目口径是「恢复默认/恢复出厂只归零欠压、不动墙」—— 这里也一样。
            //    没墙值就只发六路 0，别把复位按钮整块废掉（2026-11-29）。
            // action:"reset" 告诉后端：0 mV 是真的写回 0，不是普通「不偏移」的一字节不发。
            var body = new JsonObject { ["key"] = key, ["action"] = "reset" };
            if (writeWalls)
            {
                body["pl1_w"] = d1;
                body["pl2_w"] = d2;
            }
            body["core_mv"] = 0;
            body["cache_mv"] = 0;
            body["e_cache_mv"] = 0;
            body["gt_mv"] = 0;
            body["gt_unslice_mv"] = 0;
            body["sa_mv"] = 0;

            var r = api.Post("/api/power/cpu-config", body);
            RememberUndervoltBlocked(r.Raw);
            var voltFailed = r.Raw?["volt_failed"] is JsonValue fv && fv.TryGetValue<bool>(out var vf) && vf;
            var okNote = writeWalls
                ? voltFailed
                    ? Loc.T($"「{name}」已恢复初始值 {d1} / {d2} W")
                    : Loc.T($"「{name}」已恢复初始值 {d1} / {d2} W；六路偏移电压已写回 0 mV。")
                : defaultPairError is not null
                    ? Loc.T($"「{name}」六路偏移电压已写回 0 mV（初始值 PL2 低于 PL1，功耗墙维持当前值）。")
                    : Loc.T($"「{name}」六路偏移电压已写回 0 mV（本机无初始功耗墙记录，功耗墙维持当前值）。");
            var warn = r.Raw?["warning"] is JsonValue wv && wv.TryGetValue<string>(out var ws) ? ws : null;
            return (ok: r.Ok && warn is null,
                    note: r.Ok ? okNote + (warn is null ? "" : "；" + warn) : r.Why(Loc.T("复位失败")));
        }, v => Notice?.Invoke(v.note, v.ok));
    }

    // 总开关**不在这里**（2026-11-29 用户要求从详情里去掉）：它只在外面「系统模式」卡上，
    // 关着的时候进不来这个视图（外面那颗「详细 ›」置灰且不可点）。

    // ================================================================ AMD 平台（SPL / sPPT / fPPT）

    private static string WattsLabel(int w) => $"{w} W";

    private static double? Num(JsonObject? o, string key)
    {
        if (o?[key] is not JsonValue v) return null;
        if (v.TryGetValue<double>(out var d)) return d;
        return v.TryGetValue<int>(out var i) ? i : null;
    }

    private void ApplyPlatformVisibility()
    {
        Pl1Panel.Visibility = _amd ? Visibility.Collapsed : Visibility.Visible;
        Pl2Panel.Visibility = _amd ? Visibility.Collapsed : Visibility.Visible;
        // Intel 滑块行的外层 Well 容器：内容收起后它会以空底色块的形式残留，一并收起。
        IntelLimitsRow.Visibility = _amd ? Visibility.Collapsed : Visibility.Visible;
        VoltSection.Visibility = _amd ? Visibility.Collapsed : Visibility.Visible;
        AmdBlock.Visibility = _amd ? Visibility.Visible : Visibility.Collapsed;

        ApplyButton.ToolTip = _amd
            ? Loc.T("把滑块上的 SPL / sPPT / fPPT 写进 EC（SMU 回读确认），并记进当前这套配置")
            : Loc.T("把滑块上的改动写进 CPU（MSR 0x610 / 0x150），并记进当前这套配置");
        ResetButton.ToolTip = _amd
            ? Loc.T("恢复本套为固件默认：释放 EC 覆盖（写回 0/0/0）并清掉这一套的保存值")
            : Loc.T("恢复本套的初始值（配置 1 / 2 / 3 分别为 110 / 55 / 35 W），并把六路偏移电压清零；没有初始功耗墙记录时只清零电压。");
        RetryButton.ToolTip = _amd
            ? Loc.T("重新读取 SMU 当前限值")
            : Loc.T("重新打开 MSR / MCHBAR 通道，并重新检测欠压写入权限");
    }

    private void RenderConfigRows(LocalApi.CpuPowerInfo p)
    {
        var tsOn = p.TsRunning;
        var xtuOn = p.XtuRunning;
        foreach (var key in AppState.CpuConfigKeys)
        {
            if (!_rows.TryGetValue(key, out var btn)) continue;
            if (p.Configs?[key] is JsonObject cfg)
            {
                var name = Str(cfg, "name") ?? AppState.CpuConfigLabel(key);
                _nameLabels[key].Text = Loc.T(name);
                if (_nameEdits[key].Visibility != Visibility.Visible) _nameEdits[key].Text = name;
                if (_amd)
                {
                    var s1 = Int(cfg, "spl_w");
                    var s2 = Int(cfg, "sppt_w");
                    var s3 = Int(cfg, "fppt_w");
                    _vals[key].Text = s1 is { } a
                        ? $"{a}" + (s2 is { } b ? $" / {b}" : "") + (s3 is { } c ? $" / {c}" : "") + " W"
                        : Loc.T("固件默认");
                }
                else
                {
                    var v1 = Int(cfg, "pl1_w");
                    var v2 = Int(cfg, "pl2_w");
                    _vals[key].Text = v1 is { } a
                        ? $"{a}" + (v2 is { } c ? $" / {c}" : "") + " W"
                        : "—";
                }
            }

            // 和电源计划同一套选中态（描边 + 淡底），不用额外的"当前"字样
            btn.Style = (Style)FindResource(key == _active ? "PlanRowOn" : "PlanRow");
            {
                btn.BorderThickness = new Thickness(1,1,1,key == _active ? 3 : 1);
                _nameLabels[key].SetResourceReference(TextBlock.ForegroundProperty,
                    key == _active ? "AccBrush" : "TxtBrush");
            }
            // Intel：TS / XTU 在跑都不能切（切套要写同一批 MSR，会被它改回）；AMD：只有已适配机型可切。
            btn.IsEnabled = (p.CpuEnabled || (_amd && p.CpuCanEdit)) && !_busy
                            && (_amd ? p.AmdSupported : !tsOn && !xtuOn);
        }
    }

    private void RenderAmd(LocalApi.CpuPowerInfo p)
    {
        var mine = p.Configs?[_active] as JsonObject;
        _amdSaved = mine?["saved"] is JsonValue sv && sv.TryGetValue<bool>(out var sb) && sb;
        _spl = Int(mine, "spl_w");
        _sppt = Int(mine, "sppt_w");
        _fppt = Int(mine, "fppt_w");

        // 起点顺序（与 Intel 同一条规矩）：这套自己存的配置 → SMU 当前读回值（固件默认）。
        var live = p.AmdLive;
        var liveOk = live?["ok"] is JsonValue lv && lv.TryGetValue<bool>(out var lb) && lb;
        int? liveSpl = liveOk && Num(live, "stapm_w") is { } ls ? (int)Math.Round(ls) : null;
        int? liveSppt = liveOk && Num(live, "slow_w") is { } lsp ? (int)Math.Round(lsp) : null;
        int? liveFppt = liveOk && Num(live, "fast_w") is { } lf ? (int)Math.Round(lf) : null;

        var shownSpl = _spl ?? liveSpl;
        var shownSppt = _sppt ?? liveSppt;
        var shownFppt = _fppt ?? liveFppt;
        // 固件默认可能高于滑块的常规上限：只放大上限，不把值改小。
        if (shownSpl is { } a0) SplSlider.Maximum = Math.Max(95, a0);
        if (shownSppt is { } b0) SpptSlider.Maximum = Math.Max(95, b0);
        if (shownFppt is { } c0) FpptSlider.Maximum = Math.Max(120, c0);

        RenderConfigRows(p);

        _syncing = true;
        if (shownSpl is { } a1) SplSlider.Value = a1;
        if (shownSppt is { } b1) SpptSlider.Value = b1;
        if (shownFppt is { } c1) FpptSlider.Value = c1;
        SplValue.Text = shownSpl is { } a2 ? WattsLabel(a2) : "—";
        SpptValue.Text = shownSppt is { } b2 ? WattsLabel(b2) : "—";
        FpptValue.Text = shownFppt is { } c2 ? WattsLabel(c2) : "—";
        _baseSpl = shownSpl;
        _baseSppt = shownSppt;
        _baseFppt = shownFppt;
        _syncing = false;

        _hasRendered = true;
        _latestPower = null;
        ApplyAmdLockState(p, liveOk);
    }

    private void ApplyAmdLockState(LocalApi.CpuPowerInfo p, bool liveOk)
    {
        var key2 = AppState.CpuConfigKeys.Contains(_active) ? _active : "c1";
        var name2 = (p.Configs?[key2] is JsonObject co ? Str(co, "name") : null)
                    ?? AppState.CpuConfigLabel(key2);
        var hasBase = _baseSpl is not null && _baseSppt is not null && _baseFppt is not null;
        _canEdit = (p.CpuEnabled || p.CpuCanEdit) && p.AmdSupported && !_busy;
        // 未适配机型没有供电暂停策略：电池供电的 BlockReason 不能盖住"机型未适配"的说明。
        var powerReason = p.AmdSupported ? p.CpuPowerReason : null;
        _amdSaveOnly = powerReason is not null;
        ApplyButton.Content = _amdSaveOnly ? Loc.T("保存") : Loc.T("应用");
        ApplyButton.ToolTip = _amdSaveOnly
            ? Loc.T("保存到当前配置，不改变电池供电时的功耗；接入交流电后自动应用当前选中的配置")
            : Loc.T("把滑块上的 SPL / sPPT / fPPT 应用到当前配置并保存");
        ResetButton.ToolTip = _amdSaveOnly
            ? Loc.T("删除本套自定义参数，当前不改变功耗；接入交流电并使用该配置时跟随固件默认")
            : Loc.T("恢复本套为固件默认并清掉自定义参数");

        EditBlock.IsEnabled = _canEdit;
        ResetButton.IsEnabled = _canEdit && !_busy;
        SplSlider.IsEnabled = _canEdit && _baseSpl is not null;
        SpptSlider.IsEnabled = _canEdit && _baseSppt is not null;
        FpptSlider.IsEnabled = _canEdit && _baseFppt is not null;

        RetryButton.Visibility = liveOk && hasBase ? Visibility.Collapsed : Visibility.Visible;
        RetryButton.IsEnabled = !_busy;

        StateLine.Visibility = !p.CpuEnabled || !p.AmdSupported || !liveOk || !hasBase || !_amdSaved
            ? Visibility.Visible : Visibility.Collapsed;
        if (powerReason is not null)
            StateLine.Text = powerReason;
        else if (!p.AmdSupported)
        {
            var unsupportedWhy = p.AmdLive?["error"] is JsonValue uv && uv.TryGetValue<string>(out var us)
                ? us.TrimEnd('。') : null;
            StateLine.Text = Loc.T("当前 AMD 机型尚未完成适配：CPU 功耗配置只对已标定的机型开放（本机不写入）")
                             + (unsupportedWhy is { Length: > 0 } ? $"（{unsupportedWhy}）" : "") + "。";
        }
        else if (!p.CpuEnabled)
            StateLine.Text = Loc.T("CPU 配置已关闭：当前按固件值运行。重新打开会套用选中的那套。");
        else if (!liveOk)
        {
            var why = p.AmdLive?["error"] is JsonValue ev && ev.TryGetValue<string>(out var es) ? es : null;
            StateLine.Text = Loc.T($"当前在用「{name2}」。SMU 限值现在读不到")
                             + (why is { Length: > 0 } ? $"（{why}）" : "")
                             + Loc.T("；下面可以先改配置，点「重读通道」或等它自动恢复后再应用。");
        }
        else if (!hasBase)
            StateLine.Text = Loc.T($"当前在用「{name2}」。这套还没有配置记录，也读不到固件当前限值；等 SMU 通道恢复后再调。");
        else if (!_amdSaved)
        {
            var ls = liveOk ? RoundNum(p.AmdLive, "stapm_w") : null;
            var lsp = liveOk ? RoundNum(p.AmdLive, "slow_w") : null;
            var lf = liveOk ? RoundNum(p.AmdLive, "fast_w") : null;
            var liveText = ls is { } a && lsp is { } b && lf is { } c
                ? Loc.T($"当前按固件默认运行（SPL {a} / sPPT {b} / fPPT {c} W）。")
                : Loc.T("当前按固件默认运行。");
            StateLine.Text = Loc.T($"当前在用「{name2}」。这套还没配过，滑块上是初始值 SPL {_baseSpl} / sPPT {_baseSppt} / fPPT {_baseFppt} W；")
                             + liveText + Loc.T("点「应用」会写入 EC 并保存。");
        }
        else
        {
            var ls = liveOk ? RoundNum(p.AmdLive, "stapm_w") : null;
            var lsp = liveOk ? RoundNum(p.AmdLive, "slow_w") : null;
            var lf = liveOk ? RoundNum(p.AmdLive, "fast_w") : null;
            var differs = ls is { } a && lsp is { } b && lf is { } c
                          && (Math.Abs(a - _baseSpl!.Value) > 0.5 || Math.Abs(b - _baseSppt!.Value) > 0.5
                              || Math.Abs(c - _baseFppt!.Value) > 0.5);
            StateLine.Text = differs
                ? Loc.T($"当前在用「{name2}」。这套存的是 SPL {_baseSpl} / sPPT {_baseSppt} / fPPT {_baseFppt} W，")
                  + Loc.T($"但 SMU 当前读回 SPL {ls} / sPPT {lsp} / fPPT {lf} W —— 可能写入未生效或有其他控制源覆盖。")
                : Loc.T($"当前在用「{name2}」。这套已写入 EC：SPL {_baseSpl} / sPPT {_baseSppt} / fPPT {_baseFppt} W。");
        }

        RefreshAmdPairState();
    }

    private static int? RoundNum(JsonObject? o, string key)
        => Num(o, key) is { } d ? (int)Math.Round(d) : null;

    private (int Spl, int Sppt, int Fppt) ShownAmd()
        => ((int)Math.Round(SplSlider.Value), (int)Math.Round(SpptSlider.Value), (int)Math.Round(FpptSlider.Value));

    private void RefreshAmdPairState()
    {
        if (!_amd) return;
        if (_baseSpl is null || _baseSppt is null || _baseFppt is null)
        {
            AmdWarn.Text = "";
            AmdWarn.Visibility = Visibility.Collapsed;
            // 没有基线时 ApplyAmd_Click 会直接返回：按钮保持禁用，不留一个点了没反应的控件。
            ApplyButton.IsEnabled = false;
            return;
        }
        var (spl, sppt, fppt) = ShownAmd();
        string? error = null;
        if (spl is < AmdCpuProfile.MinW or > AmdCpuProfile.SplMaxW)
            error = Loc.T($"SPL 需在 {AmdCpuProfile.MinW}–{AmdCpuProfile.SplMaxW} W 之间。");
        else if (sppt is < AmdCpuProfile.MinW or > AmdCpuProfile.SpptMaxW)
            error = Loc.T($"sPPT 需在 {AmdCpuProfile.MinW}–{AmdCpuProfile.SpptMaxW} W 之间。");
        else if (fppt is < AmdCpuProfile.MinW or > AmdCpuProfile.HardFpptMaxW)
            error = Loc.T($"fPPT 需在 {AmdCpuProfile.MinW}–{AmdCpuProfile.HardFpptMaxW} W 之间。");
        else if (sppt > fppt)
            error = Loc.T("sPPT 不能高于 fPPT：高于时 EC 会按 fPPT 跑，这一项不会生效。");
        var warn = error ?? (fppt > AmdCpuProfile.NormalFpptMaxW
            ? Loc.T($"fPPT {fppt} W 高于常规上限 {AmdCpuProfile.NormalFpptMaxW} W：应用前需要二次确认。")
            : null);
        AmdWarn.Text = warn ?? "";
        AmdWarn.Visibility = warn is null ? Visibility.Collapsed : Visibility.Visible;
        var changed = !_amdSaved || spl != _baseSpl || sppt != _baseSppt || fppt != _baseFppt;
        ApplyButton.IsEnabled = _canEdit && !_busy && error is null && changed;
    }

    private async void ApplyAmd_Click()
    {
        if (_busy || _api is null) return;
        if (_baseSpl is null || _baseSppt is null || _baseFppt is null)
        {
            Notice?.Invoke(Loc.T("SMU 限值尚未读到，暂时不能应用；请先点「重读通道」或等通道恢复。"), false);
            return;
        }
        var (spl, sppt, fppt) = ShownAmd();
        if (!AmdCpuProfile.Valid(spl, sppt, fppt))
        {
            RefreshAmdPairState();
            return;
        }
        var changed = !_amdSaved || spl != _baseSpl || sppt != _baseSppt || fppt != _baseFppt;
        if (!changed)
        {
            Notice?.Invoke(Loc.T("这套没有改动：滑块上的值和配置里存的一样。"), false);
            return;
        }
        if (fppt > AmdCpuProfile.NormalFpptMaxW)
        {
            var ok = await UiDialog.ConfirmAsync(this, Loc.T("fPPT 高于常规上限"),
                Loc.T($"fPPT 设为 {fppt} W，高于常规上限 {AmdCpuProfile.NormalFpptMaxW} W（硬上限 {AmdCpuProfile.HardFpptMaxW} W）。\n")
                + (_amdSaveOnly
                    ? Loc.T("此参数将在接入交流电后生效，更高的峰值功耗意味着更高的温度与供电压力，确认要保存吗？")
                    : Loc.T("更高的峰值功耗意味着更高的温度与供电压力，确认要继续写入吗？")),
                _amdSaveOnly ? Loc.T("保存") : Loc.T("写入"), Loc.T("取消"), danger: true);
            if (!ok) return;
        }

        var api = _api;
        var key = _active;
        var name = _nameLabels.TryGetValue(key, out var l) ? l.Text : key;
        var body = new JsonObject
        {
            ["key"] = key, ["spl_w"] = spl, ["sppt_w"] = sppt, ["fppt_w"] = fppt,
            ["ack_over_108"] = fppt > AmdCpuProfile.NormalFpptMaxW,
        };
        ApplyButton.IsEnabled = false;
        Write(() => api.Post("/api/power/cpu-config", body), r =>
        {
            var msg = r.Raw?["message"] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : null;
            Notice?.Invoke(r.Ok ? (msg ?? Loc.T($"已写进「{name}」并生效。")) : r.Why(Loc.T("应用失败")), r.Ok);
        });
    }

    private void ResetAmd_Click()
    {
        if (_busy || _api is null) return;
        var api = _api;
        var key = _active;
        var name = _nameLabels.TryGetValue(key, out var l) ? l.Text : key;
        ResetButton.IsEnabled = false;
        Write(() => api.Post("/api/power/cpu-config", new JsonObject { ["key"] = key, ["action"] = "reset" }), r =>
        {
            var msg = r.Raw?["message"] is JsonValue mv && mv.TryGetValue<string>(out var ms) ? ms : null;
            Notice?.Invoke(r.Ok ? (msg ?? Loc.T($"「{name}」已恢复固件默认。")) : r.Why(Loc.T("复位失败")), r.Ok);
        });
    }

}
