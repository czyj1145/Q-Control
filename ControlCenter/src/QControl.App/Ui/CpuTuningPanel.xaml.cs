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
    private readonly Dictionary<string, TextBlock> _vals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Slider> _voltSliders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _voltValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _voltMv = new(StringComparer.Ordinal);

    private static readonly (string Plane, string Label, string Tip)[] VoltPlanes =
    [
        ("core", "Core", "Core 平面：CPU 核心。主力欠压项，掉压先表现为算错 / 蓝屏"),
        ("cache", "P Cache", "P Cache 平面：P 核缓存 / Ring（MSR 0x150 的 Cache 域）。掉压往往先从这里崩"),
        ("e_cache", "E Cache", "E Cache 平面：E 核 L2 缓存（Atom L2 平面）"),
        ("gt", "GT", "GT 平面：核显 slice，独显直连下基本不影响"),
        ("gt_unslice", "GT Unslice", "GT Unslice 平面：核显未切片域 / 媒体引擎，编解码与显示用"),
        ("sa", "SA", "SA 平面：System Agent（内存控制器 / PCIe），压太狠先表现为内存不稳"),
    ];

    private string _active = "c1";
    private int? _pl1, _pl2;
    private bool _syncing;
    private bool _busy;

    /// <summary>正在改名的那一套（null = 不在改名）。**唯一**的改名状态源，别再拿 TextBox.Visibility 判。</summary>
    private string? _renaming;

    /// <summary>这一拍鼠标按在 ✎ 上（隧道事件先置位，LostFocus 据此拒绝提交）。</summary>
    private bool _pencilDown;

    /// <summary>三行当前的实际排布顺序（按功耗从高到低，见 <see cref="ApplyConfigOrder"/>）。</summary>
    private string[] _rowOrder = AppState.CpuConfigKeys;

    /// <summary>点「返回」：托管方（性能页）负责把"系统模式"视图换回来。</summary>
    public event EventHandler? BackRequested;

    /// <summary>
    /// 改装配置名成功（key, 新名字）：托管方（性能页）那三行是**另一份显示**，
    /// 得立刻一起改 —— 不然退出详情后看到的还是旧名字（2026-11-29 用户报"改完看不到"）。
    /// </summary>
    public event Action<string, string>? ConfigRenamed;

    /// <summary>一条要给用户看见的短消息（改名成功 / 失败）：面板自己没有提示条，交给托管方弹。</summary>
    public event Action<string, bool>? Notice;

    public CpuTuningPanel()
    {
        InitializeComponent();
        BuildConfigRows();
        BuildVoltRows();

        Pl1Slider.ValueChanged += (_, e) =>
        {
            if (!_syncing) Pl1Value.Text = CpuPowerLimit.Label((int)Math.Round(e.NewValue));
        };
        Pl2Slider.ValueChanged += (_, e) =>
        {
            if (!_syncing) Pl2Value.Text = CpuPowerLimit.Label((int)Math.Round(e.NewValue));
        };

        // 每次变成可见（进入这个视图）都重新拉一次真值 —— 外面可能刚切过系统模式 / 配置。
        IsVisibleChanged += (_, _) => { if (IsVisible) Reload(); };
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
                ToolTip = "改这套的名字",
            };
            pencil.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
            // ⚠️ 改名状态用**字段**记，不靠 TextBox 的 Visibility 判（2026-11-29 用户两次报同一个病：
            //    「点第二次 ✎ 变成保存并退出」）。原因：按下鼠标这一拍里，输入框可能先丢焦点
            //    （LostFocus → 保存），谁先谁后由 WPF 决定 —— 用 Visibility 判就等于赌顺序。
            //    现在 Preview（隧道，一定早于丢焦点）先记下"这次按在 ✎ 上"，LostFocus 一律不提交。
            pencil.PreviewMouseLeftButtonDown += (_, _) => _pencilDown = true;
            pencil.MouseLeftButtonDown += (_, e) =>
            {
                e.Handled = true;
                if (_renaming == key) CancelRename(key);   // 再点 ✎ = 只退出，一个字都不存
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
                Text = AppState.CpuConfigLabel(key),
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
                ToolTip = "点这一行切到这套配置（立即写进 CPU）",
            };
            button.Click += (_, _) => SwitchTo(key);

            ConfigRows.Children.Add(button);
            _rows[key] = button;
            _nameLabels[key] = label;
            _nameEdits[key] = edit;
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
                val.Text = CpuVoltageLimit.Label(mv);
            };

            row.Children.Add(head);
            row.Children.Add(slider);
            VoltRows.Children.Add(row);
            _voltSliders[plane] = slider;
            _voltValues[plane] = val;
        }
    }

    /// <summary>从后端拉一次真值，刷新三行 + 编辑区。</summary>
    private void Reload()
    {
        if (_api is null) return;
        var p = _api.CpuPower();
        _active = p.ActiveConfig ?? "c1";
        _pl1 = p.Pl1;
        _pl2 = p.Pl2;

        foreach (var key in AppState.CpuConfigKeys)
        {
            if (!_rows.TryGetValue(key, out var btn)) continue;
            if (p.Configs?[key] is JsonObject cfg)
            {
                var v1 = Int(cfg, "pl1_w");
                var v2 = Int(cfg, "pl2_w");
                var name = Str(cfg, "name") ?? AppState.CpuConfigLabel(key);
                _nameLabels[key].Text = name;
                if (_nameEdits[key].Visibility != Visibility.Visible) _nameEdits[key].Text = name;
                _vals[key].Text = v1 is { } a
                    ? $"{a}" + (v2 is { } c ? $" / {c}" : "") + " W"
                    : "—";
            }

            // 和电源计划同一套选中态（描边 + 淡底），不用额外的"当前"字样
            btn.Style = (Style)FindResource(key == _active ? "PlanRowOn" : "PlanRow");
            // ⚠️ 只有总开关关掉才不能切（2026-11-29 晚用户纠正）：TS 在跑不是"这块不能用"，
            //    它只是"写了会被改回"—— 切过去的写入若被拒，后端会照实回原因。
            btn.IsEnabled = p.CpuEnabled && !_busy;
        }

        ApplyConfigOrder(p.Configs);

        _syncing = true;
        if (p.Pl1 is { } raw1) Pl1Slider.Value = raw1;
        if (p.Pl2 is { } raw2) Pl2Slider.Value = raw2;
        Pl1Value.Text = p.Pl1 is { } s1 ? CpuPowerLimit.Label(s1) : "—";
        Pl2Value.Text = p.Pl2 is { } s2 ? CpuPowerLimit.Label(s2) : "—";

        _voltMv["core"] = p.CoreMv ?? 0;
        _voltMv["cache"] = p.CacheMv ?? 0;
        _voltMv["e_cache"] = p.ECacheMv ?? 0;
        _voltMv["gt"] = p.GtMv ?? 0;
        _voltMv["gt_unslice"] = p.GtUnsliceMv ?? 0;
        _voltMv["sa"] = p.SaMv ?? 0;
        foreach (var (plane, _, _) in VoltPlanes)
        {
            var mv = _voltMv[plane];
            _voltValues[plane].Text = CpuVoltageLimit.Label(mv);
            _voltSliders[plane].Value = Math.Clamp(mv, CpuVoltageLimit.Min, CpuVoltageLimit.Max);
        }
        _syncing = false;

        var key2 = AppState.CpuConfigKeys.Contains(_active) ? _active : "c1";
        var name2 = (p.Configs?[key2] is JsonObject co ? Str(co, "name") : null)
                    ?? AppState.CpuConfigLabel(key2);
        StateLine.Text = p.DptfPl1 is { } cap
            ? $"当前在用「{name2}」。固件按系统模式给出的上限是 {cap} W —— "
              + (p.Pl1 is { } mine && mine > cap
                    ? $"这套设的 {mine} W 高于它，实际仍只有 {cap} W。"
                    : "这套设的值更严，实际按这套跑。")
            : $"当前在用「{name2}」。读不到固件那份上限（实际值以 CPU 里的 MSR 为准）。";

        var hasPl = p.PlAvailable && p.Pl1 is not null && p.Pl2 is not null;
        // ⚠️ TS 在跑**不置灰**（2026-11-29 晚用户纠正：整块压暗 + 连开关一起变灰，看着像废了）。
        //    控件照常能拖，写入时后端会回"ThrottleStop 在跑，先退出"—— 那句话比一片灰更有用。
        var canEdit = p.CpuEnabled && (hasPl || p.VoltAvailable);
        EditBlock.IsEnabled = canEdit;
        ApplyButton.IsEnabled = canEdit && !_busy;
        ResetButton.IsEnabled = canEdit && !_busy;

        // 常态不占地方；只有"这条通道现在不按你的按排走"时才占一行说明
        StateLine.Visibility = p.TsRunning || !p.CpuEnabled ? Visibility.Visible : Visibility.Collapsed;
        if (p.TsRunning)
            StateLine.Text = "ThrottleStop 正在运行：它按自己的设定守着同一批 MSR，这里的改动写进去会被它改回 —— 想让它生效就先退出它。";
        else if (!p.CpuEnabled)
            StateLine.Text = "CPU 配置已关闭：当前按固件值运行。重新打开会套用选中的那套。";
    }

    private static int? Int(JsonObject? o, string key)
        => o?[key] is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;

    /// <summary>
    /// 三行按**功耗从高到低**排（2026-11-29 用户：「高功耗的放上面，低功耗的放下面」）。
    ///
    /// 每次都按当前值重算，不是写死 c3/c2/c1：谁被调高了谁往上走，省得"配置 1 改成 120 W
    /// 还排在最后"那种反直觉的排法。做成"搬子元素"而不是重建行 —— 重建会丢选中态、打断输入。
    /// ⚠️ 正在改名时一律不动（搬动元素会把输入框的焦点打断）；等这一轮结束下一拍自然会归位。
    /// </summary>
    private void ApplyConfigOrder(JsonObject? configs)
    {
        if (configs is null || _renaming is not null) return;

        var order = AppState.CpuConfigKeys
            .OrderByDescending(k => Int(configs[k] as JsonObject, "pl1_w") ?? int.MinValue)
            .ThenBy(k => Array.IndexOf(AppState.CpuConfigKeys, k))
            .ToArray();
        if (order.SequenceEqual(_rowOrder)) return;

        for (var i = 0; i < order.Length; i++)
        {
            if (!_rows.TryGetValue(order[i], out var btn)) continue;
            var at = ConfigRows.Children.IndexOf(btn);
            if (at < 0 || at == i) continue;
            ConfigRows.Children.RemoveAt(at);
            ConfigRows.Children.Insert(i, btn);
        }
        _rowOrder = order;
    }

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
    /// ⚠️ 两件事一起做（2026-11-29 用户：「点第二次重命名按钮是保存并退出，不是单独退出」）：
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
            Notice?.Invoke("名字要 1~16 个字（改名字只影响显示，不影响配置）", false);
            return;
        }
        if (name == label.Text || _api is null) return;

        var r = _api.Post("/api/power/cpu-config/name", new JsonObject { ["key"] = key, ["name"] = name });
        if (!r.Ok)
        {
            Notice?.Invoke(r.Why("改名失败"), false);
            return;
        }

        label.Text = name;
        ConfigRenamed?.Invoke(key, name);
        Notice?.Invoke($"已改名为「{name}」", true);
    }

    /// <summary>点行 = 切到那一套（立即写 MSR）。</summary>
    private void SwitchTo(string key)
    {
        if (_busy || _api is null || key == _active) return;
        _busy = true;
        try
        {
            var r = _api.Post("/api/power/cpu-config", new JsonObject { ["active"] = key });
            if (!r.Ok) Notice?.Invoke(r.Why("切换失败"), false);
        }
        finally
        {
            _busy = false;
            Reload();
        }
    }

    /// <summary>把滑块写进 CPU，并记进当前这套配置。</summary>
    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _api is null) return;

        var body = new JsonObject { ["key"] = _active };
        body["pl1_w"] = CpuPowerLimit.ClampPl1((int)Math.Round(Pl1Slider.Value), _pl1 ?? 0);
        body["pl2_w"] = CpuPowerLimit.ClampPl2((int)Math.Round(Pl2Slider.Value), _pl2 ?? 0);
        foreach (var (plane, _, _) in VoltPlanes)
            body[plane + "_mv"] = _voltMv.TryGetValue(plane, out var mv) ? mv : 0;

        _busy = true;
        ApplyButton.IsEnabled = false;
        try
        {
            var r = _api.Post("/api/power/cpu-config", body);
            var name = _nameLabels.TryGetValue(_active, out var l) ? l.Text : _active;
            // ⚠️ 别写进 StateLine：那一行常态是收起的（只在 TS 接管 / 总开关关着时露脸），
            //    写进去等于"点了没反应"。操作回执一律走 Notice（托管方弹提示条）。
            Notice?.Invoke(r.Ok ? $"已写进「{name}」并生效。" : r.Why("应用失败"), r.Ok);
        }
        finally
        {
            _busy = false;
            Reload();
        }
    }

    /// <summary>这一套回到初始值（档案里的 35/55/110 W），欠压归零。</summary>
    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _api is null) return;

        var p = _api.CpuPower();
        if (p.DefaultPl1 is not { } d1 || p.DefaultPl2 is not { } d2)
        {
            Notice?.Invoke("本机没有这套配置的初始值（档案里没有实测功耗），不能复位。", false);
            return;
        }

        var body = new JsonObject
        {
            ["key"] = _active,
            ["pl1_w"] = d1,
            ["pl2_w"] = d2,
            ["core_mv"] = 0,
            ["cache_mv"] = 0,
            ["e_cache_mv"] = 0,
            ["gt_mv"] = 0,
            ["gt_unslice_mv"] = 0,
            ["sa_mv"] = 0,
        };

        _busy = true;
        ResetButton.IsEnabled = false;
        try
        {
            var r = _api.Post("/api/power/cpu-config", body);
            var name = _nameLabels.TryGetValue(_active, out var l) ? l.Text : _active;
            Notice?.Invoke(r.Ok
                ? $"「{name}」已回到初始值 {d1} / {d2} W，欠压归零。"
                : r.Why("复位失败"), r.Ok);
        }
        finally
        {
            _busy = false;
            Reload();
        }
    }

    // 总开关**不在这里**（2026-11-29 用户要求从详情里去掉）：它只在外面「系统模式」卡上，
    // 关着的时候进不来这个视图（外面那颗「详细 ›」置灰且不可点）。

    private void Back_Click(object sender, MouseButtonEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);
}
