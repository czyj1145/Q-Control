using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QControl.Core.Power;

namespace QControl.App.Ui;

/// <summary>
/// CPU 调校面板：三套配置（c1/c2/c3）各自独立，点卡片即切换（2026-11-29）。
///
/// 嵌在性能页左卡里 —— 进入时整张卡替换掉"系统模式"视图，点「‹ 返回」换回去。
/// 与系统模式**无关**：这里选的是"用哪套 CPU 配置"，切办公/游戏/狂暴不会改动它。
/// 配置名可改（双击卡片就地编辑，存 `presets.cpu.names[key]`），只影响显示。
/// 数值一律以**读回来的真值**为准（切套后、应用后都重新读），不拿滑块上的值冒充。
/// </summary>
internal partial class CpuTuningPanel : UserControl
{
    private LocalApi? _api;

    private readonly Dictionary<string, Border> _cards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _nameLabels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBox> _nameEdits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _vals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _subs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Slider> _voltSliders = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _voltValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _voltMv = new(StringComparer.Ordinal);

    private static readonly (string Plane, string Label)[] VoltPlanes =
    [
        ("core", "Core"), ("cache", "P Cache"), ("e_cache", "E Cache"),
        ("gt", "GT"), ("gt_unslice", "GT Unslice"), ("sa", "SA"),
    ];

    private string _active = "c1";
    private int? _pl1, _pl2;
    private bool _syncing;
    private bool _busy;

    /// <summary>点「返回」：托管方（性能页）负责把"系统模式"视图换回来。</summary>
    public event EventHandler? BackRequested;

    public CpuTuningPanel()
    {
        InitializeComponent();

        for (var i = 1; i <= 3; i++)
        {
            var key = "c" + i;
            _cards[key] = (Border)FindName("Card" + i)!;
            _nameLabels[key] = (TextBlock)FindName("Name" + i)!;
            _nameEdits[key] = (TextBox)FindName("NameEdit" + i)!;
            _vals[key] = (TextBlock)FindName("Val" + i)!;
            _subs[key] = (TextBlock)FindName("Sub" + i)!;

            // 双击只改名，不切套（单击切换由 MouseLeftButtonUp 处理）
            _cards[key].MouseLeftButtonDown += (_, e) =>
            {
                if (e.ClickCount == 2) BeginRename(key);
            };
            _nameEdits[key].LostFocus += (_, _) => CommitRename(key);
            _nameEdits[key].KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter) CommitRename(key);
                if (e.Key == Key.Escape) CancelRename(key);
            };
        }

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
    /// 六路欠压各占一行、各自一条滑块（2026-11-29 改）。
    /// 原来"六段胶囊 + 一条滑块"是为了在拥挤的性能页里省高度；现在 CPU 调校独占整张卡，
    /// 有纵向空间，六行一眼看完，不用切平面。
    /// </summary>
    private void BuildVoltRows()
    {
        foreach (var (plane, label) in VoltPlanes)
        {
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 7) };

            var head = new Grid();
            var name = new TextBlock { Text = label, FontSize = 11 };
            name.SetResourceReference(TextBlock.ForegroundProperty, "TxtBrush");
            var val = new TextBlock
            {
                Text = "…",
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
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

    /// <summary>从后端拉一次真值，刷新三张卡 + 编辑区。</summary>
    private void Reload()
    {
        if (_api is null) return;
        var p = _api.CpuPower();
        _active = p.ActiveConfig ?? "c1";
        _pl1 = p.Pl1;
        _pl2 = p.Pl2;

        foreach (var key in AppState.CpuConfigKeys)
        {
            if (!_cards.TryGetValue(key, out var card)) continue;

            if (p.Configs?[key] is JsonObject cfg)
            {
                var v1 = Int(cfg, "pl1_w");
                var v2 = Int(cfg, "pl2_w");
                var name = Str(cfg, "name") ?? AppState.CpuConfigLabel(key);
                var saved = cfg["saved"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;

                _nameLabels[key].Text = name;
                if (_nameEdits[key].Visibility != Visibility.Visible) _nameEdits[key].Text = name;
                _vals[key].Text = v1 is { } a
                    ? $"{a}" + (v2 is { } c ? $" / {c}" : "") + " W"
                    : "—";
                _subs[key].Text = saved ? "已保存" : "初始值";
            }
            else
            {
                _vals[key].Text = "—";
                _subs[key].Text = "";
            }

            card.Opacity = key == _active ? 1.0 : 0.55;
            card.Cursor = key == _active ? Cursors.Arrow : Cursors.Hand;
        }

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
        foreach (var (plane, _) in VoltPlanes)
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
        EditBlock.IsEnabled = hasPl || p.VoltAvailable;
        ApplyButton.IsEnabled = EditBlock.IsEnabled && !_busy;
        ResetButton.IsEnabled = EditBlock.IsEnabled && !_busy;
    }

    private static int? Int(JsonObject? o, string key)
        => o?[key] is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;

    private static string? Str(JsonObject? o, string key)
        => o?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // ---------------- 配置命名：双击卡片就地改，只影响显示 ----------------

    private void BeginRename(string key)
    {
        if (_busy || !_nameLabels.TryGetValue(key, out var label)) return;
        var edit = _nameEdits[key];
        edit.Text = label.Text;
        label.Visibility = Visibility.Collapsed;
        edit.Visibility = Visibility.Visible;
        edit.Focus();
        edit.SelectAll();
    }

    private void CancelRename(string key)
    {
        _nameEdits[key].Visibility = Visibility.Collapsed;
        _nameLabels[key].Visibility = Visibility.Visible;
    }

    private void CommitRename(string key)
    {
        var edit = _nameEdits[key];
        var label = _nameLabels[key];
        if (edit.Visibility != Visibility.Visible) return;

        var name = edit.Text.Trim();
        edit.Visibility = Visibility.Collapsed;
        label.Visibility = Visibility.Visible;

        if (name.Length is 0 or > 16)
        {
            StateLine.Text = "名字要 1~16 个字（改名字只影响显示，不影响配置）";
            return;
        }
        if (name == label.Text || _api is null) return;

        // /api/model/preset 的 path 有节白名单（不含 cpu）⇒ 走专用口
        var r = _api.Post("/api/power/cpu-config/name", new JsonObject
        {
            ["key"] = key,
            ["name"] = name,
        });
        StateLine.Text = r.Ok
            ? $"已把「{label.Text}」改名为「{name}」"
            : r.Why("改名失败");
        if (r.Ok) label.Text = name;
    }

    /// <summary>点卡片 = 切到那一套（立即写 MSR）。</summary>
    private void Config_Click(object sender, MouseButtonEventArgs e)
    {
        if (_busy || _api is null) return;
        if ((sender as FrameworkElement)?.Tag is not string key || key == _active) return;

        _busy = true;
        try
        {
            var r = _api.Post("/api/power/cpu-config", new JsonObject { ["active"] = key });
            if (!r.Ok) StateLine.Text = r.Why("切换失败");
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
        foreach (var (plane, _) in VoltPlanes)
            body[plane + "_mv"] = _voltMv.TryGetValue(plane, out var mv) ? mv : 0;

        _busy = true;
        ApplyButton.IsEnabled = false;
        try
        {
            var r = _api.Post("/api/power/cpu-config", body);
            var name = _nameLabels.TryGetValue(_active, out var l) ? l.Text : _active;
            StateLine.Text = r.Ok ? $"已写进「{name}」并生效。" : r.Why("应用失败");
        }
        finally
        {
            _busy = false;
            Reload();
        }
    }

    /// <summary>这一套回到初始值（配置 1/2/3 = 档案里的 35/55/110 W），欠压归零。</summary>
    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _api is null) return;

        var p = _api.CpuPower();
        if (p.DefaultPl1 is not { } d1 || p.DefaultPl2 is not { } d2)
        {
            StateLine.Text = "本机没有这套配置的初始值（档案里没有实测功耗），不能复位。";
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
            StateLine.Text = r.Ok
                ? $"「{name}」已回到初始值 {d1} / {d2} W，欠压归零。"
                : r.Why("复位失败");
        }
        finally
        {
            _busy = false;
            Reload();
        }
    }

    private void Back_Click(object sender, MouseButtonEventArgs e) => BackRequested?.Invoke(this, EventArgs.Empty);
}
