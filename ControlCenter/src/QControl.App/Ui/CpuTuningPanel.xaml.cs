using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using QControl.Core.Power;

namespace QControl.App.Ui;

/// <summary>
/// CPU 调校面板：三套配置（c1/c2/c3）各自独立，点卡片即切换（2026-11-29）。
///
/// 嵌在性能页左卡里 —— 进入时整张卡替换掉"系统模式"视图，返回时换回去。
/// 与系统模式**无关**：这里选的是"用哪套 CPU 配置"，切办公/游戏/狂暴不会改动它。
/// 数值一律以**读回来的真值**为准（切套后、应用后都重新读），不拿滑块上的值冒充。
/// </summary>
internal partial class CpuTuningPanel : UserControl
{
    private LocalApi? _api;

    private readonly Dictionary<string, Border> _cards = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _vals = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TextBlock> _subs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _voltTabs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _voltMv = new(StringComparer.Ordinal);

    private static readonly (string Plane, string Label)[] VoltPlanes =
    [
        ("core", "Core"), ("cache", "P Cache"), ("e_cache", "E Cache"),
        ("gt", "GT"), ("gt_unslice", "GT Unslice"), ("sa", "SA"),
    ];

    private string _active = "c1";
    private string _plane = "core";
    private int? _pl1, _pl2;
    private bool _syncing;
    private bool _busy;

    /// <summary>点「返回」：托管方（性能页）负责把"系统模式"视图换回来。</summary>
    public event EventHandler? BackRequested;

    public CpuTuningPanel()
    {
        InitializeComponent();

        _cards["c1"] = Card1; _cards["c2"] = Card2; _cards["c3"] = Card3;
        _vals["c1"] = Val1; _vals["c2"] = Val2; _vals["c3"] = Val3;
        _subs["c1"] = Sub1; _subs["c2"] = Sub2; _subs["c3"] = Sub3;

        BuildVoltTabs();

        VoltSlider.Minimum = CpuVoltageLimit.Min;
        VoltSlider.Maximum = CpuVoltageLimit.Max;
        VoltSlider.ValueChanged += (_, e) =>
        {
            if (_syncing) return;
            _voltMv[_plane] = (int)Math.Round(e.NewValue);
            RenderVolt();
        };
        Pl1Slider.ValueChanged += (_, e) =>
        {
            if (!_syncing) Pl1Value.Text = CpuPowerLimit.Label((int)Math.Round(e.NewValue));
        };
        Pl2Slider.ValueChanged += (_, e) =>
        {
            if (!_syncing) Pl2Value.Text = CpuPowerLimit.Label((int)Math.Round(e.NewValue));
        };

        // 每次变成可见（进入这个视图）都重新拉一次真值 —— 外面可能刚切过系统模式。
        IsVisibleChanged += (_, _) => { if (IsVisible) Reload(); };
    }

    /// <summary>注入后端访问口（构造由 XAML 完成，拿不到构造参数）。</summary>
    public void Attach(LocalApi api)
    {
        _api = api;
        if (IsVisible) Reload();
    }

    /// <summary>托管方主动要求刷新（例如返回后再进来）。</summary>
    public void Refresh() => Reload();

    private void BuildVoltTabs()
    {
        foreach (var (plane, label) in VoltPlanes)
        {
            var b = new Button
            {
                Content = label,
                Tag = plane,
                Margin = new Thickness(0, 0, 4, 0),
                Padding = new Thickness(6, 3, 6, 3),
                FontSize = 11,
                Style = (Style)FindResource("MiniButton"),
            };
            b.Click += VoltTab_Click;
            _voltTabs[plane] = b;
            VoltTabs.Children.Add(b);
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
                var saved = cfg["saved"] is JsonValue sv && sv.TryGetValue<bool>(out var b) && b;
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
        _syncing = false;
        RenderVolt();

        var key2 = AppState.CpuConfigKeys.Contains(_active) ? _active : "c1";
        var name = AppState.CpuConfigLabel(key2);
        StateLine.Text = p.DptfPl1 is { } cap
            ? $"当前在用「{name}」。固件按系统模式给出的上限是 {cap} W —— "
              + (p.Pl1 is { } mine && mine > cap
                    ? $"这套设的 {mine} W 高于它，实际仍只有 {cap} W。"
                    : "这套设的值更严，实际按这套跑。")
            : $"当前在用「{name}」。读不到固件那份上限（实际值以 CPU 里的 MSR 为准）。";

        var hasPl = p.PlAvailable && p.Pl1 is not null && p.Pl2 is not null;
        EditBlock.IsEnabled = hasPl || p.VoltAvailable;
        ApplyButton.IsEnabled = EditBlock.IsEnabled && !_busy;
        ResetButton.IsEnabled = EditBlock.IsEnabled && !_busy;
    }

    private static int? Int(JsonObject o, string key)
        => o[key] is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;

    private void RenderVolt()
    {
        var mv = _voltMv.TryGetValue(_plane, out var v) ? v : 0;
        VoltHint.Text = "电压偏移（" + (VoltPlanes.FirstOrDefault(x => x.Plane == _plane).Label ?? _plane) + "）";
        VoltValue.Text = CpuVoltageLimit.Label(mv);

        foreach (var (plane, button) in _voltTabs)
        {
            var on = plane == _plane;
            button.FontWeight = on ? FontWeights.SemiBold : FontWeights.Normal;
            button.Opacity = on ? 1.0 : 0.6;
        }

        _syncing = true;
        VoltSlider.Value = Math.Clamp(mv, (int)VoltSlider.Minimum, (int)VoltSlider.Maximum);
        _syncing = false;
    }

    private void VoltTab_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string plane) return;
        _plane = plane;
        RenderVolt();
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
            StateLine.Text = r.Ok
                ? $"已写进「{AppState.CpuConfigLabel(_active)}」并生效。"
                : r.Why("应用失败");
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
            StateLine.Text = r.Ok
                ? $"「{AppState.CpuConfigLabel(_active)}」已回到初始值 {d1} / {d2} W，欠压归零。"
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
