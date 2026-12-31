using System.Globalization;
using System.Text.Json.Nodes;
using QControl.Core.Text;
using QControl.Core.History;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QControl.App.Http.Contract;
using QControl.App.Osd;
using QControl.App.Ui.Controls;
using static QControl.App.Ui.Views.ConsoleLayout;

namespace QControl.App.Ui.Views;

internal sealed class ConsoleOverview : UserControl
{
    private readonly DashboardPanel _modernDashboard;
    private readonly LocalApi _api;
    private StatusDto? _lastDashboardStatus;
    internal ConsoleOverview(LocalApi api)
    {
        _api = api;
        _modernDashboard = new DashboardPanel(this,new ConsoleLayout(this),api.MachineTrusted);
    }

    internal void ApplyTheme()
    {
        // 自绘仪表和曲线通过 FindResource 取色，换主题时需要显式重画。
        static void Redraw(DependencyObject node)
        {
            if (node is TrendSurface trend) trend.ResetPlot();
            else if (node is FrameworkElement element && node.GetType().Assembly == typeof(ConsoleOverview).Assembly)
                element.InvalidateVisual();
            foreach (var child in LogicalTreeHelper.GetChildren(node).OfType<DependencyObject>()) Redraw(child);
        }
        _modernDashboard.UpdateHeaderClip();
        Redraw(this);
    }

    internal void Update(StatusDto? status,HistoryDto? history,FanCurveStateDto? fans)
    {
        _lastDashboardStatus = status;
        _modernDashboard.Trends.Update(history);
        _modernDashboard.Render(status,fans);
    }

    internal static int? NextBacklight(long? level) => level switch { 0 => 1, 1 => 2, 2 => 0, _ => null };

    internal static bool ManualMax(FanCurveStateDto? state) =>
        state is { Enabled: true, Mode: "manual", AppliedDutyCpu: 100, AppliedDutyGpu: 100, AppliedDutySys: null or 100 };

    private static async void ExportCsv(LocalApi api, Button button)
    {
        if (!button.IsEnabled) return;
        void Toast(string text,bool ok) => (Window.GetWindow(button) as MainWindow)?.Toast(text,ok);

        if (!api.HasState)
        {
            Toast(Loc.T("后端没有初始化（没找到 model.json），导不出历史"), false);
            return;
        }

        var dlg = new Microsoft.Win32.SaveFileDialog
        {
            Title = Loc.T("导出历史数据"),
            FileName = "qcontrol-history-" + DateTime.Now.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + ".csv",
            DefaultExt = ".csv",
            Filter = Loc.T("CSV 文件 (*.csv)|*.csv"),
            AddExtension = true,
            OverwritePrompt = true,
        };

        // 传窗口做 owner：否则对话框可能跑到主窗口后面去（用户以为点了没反应）
        if (dlg.ShowDialog(Window.GetWindow(button)) != true) return;

        button.IsEnabled = false;
        try
        {
            var result = await Task.Run(() =>
                api.Post("/api/history/export", new JsonObject { ["path"] = dlg.FileName }));

            if (!result.Ok)
            {
                Toast(result.Why(Loc.T("导出失败")), false);
                return;
            }

            var rows = result.Raw?["rows"]?.GetValue<int>() ?? 0;
            Toast(Loc.T($"已导出 {rows} 行 → {System.IO.Path.GetFileName(dlg.FileName)}"), true);
            Console.WriteLine(Loc.T($"[history] 界面导出 {rows} 行 → {dlg.FileName}"));
        }
        catch (Exception ex)
        {
            Toast(Loc.T("导出失败：") + ex.Message, false);
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private sealed class DashboardPanel
    {
        private readonly ConsoleOverview _owner;
        internal readonly TrendSurface Trends;
        private readonly LocalApi _api;
        private readonly TextBlock _mode = Note("");
        private readonly TextBlock _profileName = Note("");
        private readonly TextBlock _plan = Note("");
        private readonly TextBlock _uptime = Note(""), _pch = Value(), _charge = Value(), _source = Note("");
        private readonly BatteryGauge _battery = new(false);
        private FanCurveStateDto? _fans;
        private readonly Dictionary<Button,TextBlock> _captions = new();
        private readonly Dictionary<Button,string> _keys = new();
        private readonly Grid _header;

        internal void UpdateHeaderClip()
        {
            var w = _header.ActualWidth;
            var h = _header.ActualHeight;
            _header.Clip = UiTheme.Rounded
                ? new RectangleGeometry(new Rect(_header.RenderSize),16,16)
                : new PathGeometry([new PathFigure(new Point(),[new PolyLineSegment(
                    [new Point(w-18,0),new Point(w,18),new Point(w,h),new Point(0,h)],false)],true)]);
        }

        private readonly SignalBackdrop _wave = new();
        private readonly TextBlock _fanSource = Note("");
        private readonly TextBlock _state = Note("");
        private readonly UniformGrid _modes = new() { Columns = 3 };
        private readonly Grid _switches = new();
        private readonly Slider _brightness = new();
        private readonly Slider _volume = new();
        private readonly Button _camera, _fan, _lock, _backlight, _pad, _fn;
        private readonly Meter _cpu, _gpu;
        private readonly HashSet<Button> _pending = [];
        private int _pollGeneration;
        private bool _readingKeys, _readingCamera, _readingPlan;
        private long _nextCameraRead, _nextPlanRead;
        private int _cameraRevision = -1, _cameraGeneration;
        private bool? _cameraOn;
        private int? _backlightTarget;
        private long _backlightDeadline;
        private readonly bool _backlightWritable;
        private readonly Readout[] _metrics = Enumerable.Range(0,9).Select(i =>
            new Readout(i,new[]{"CpuFanBarBrush","GpuMeterBrush","WarnBrush","ConsoleViolet","ConsoleSky","WarnBrush","OkBrush","AccBrush","ConsoleViolet"}[i])).ToArray();

        private sealed class Readout : Grid
        {
            private readonly TextBlock _value = Value(), _label = Note(""), _duty = Value();
            private readonly SegmentBar _bar = new() { Height = 7, VerticalAlignment = VerticalAlignment.Center };
            internal Readout(int slot,string accent)
            {
                Height = slot < 6 ? 43 : 30;
                _bar.ColorKey = accent;
                _value.HorizontalAlignment = HorizontalAlignment.Right;
                _label.VerticalAlignment = _value.VerticalAlignment = _duty.VerticalAlignment = VerticalAlignment.Center;
                _label.Margin = _value.Margin = _duty.Margin = new Thickness(0);
                _value.TextWrapping = TextWrapping.NoWrap;
                _value.TextTrimming = TextTrimming.CharacterEllipsis;
                if (slot >= 6)
                {
                    SizeChanged += (_,e) =>
                    {
                        if (e.WidthChanged) _label.FontSize = _value.FontSize = e.NewSize.Width < 285 ? 12 : 13;
                    };
                    var line = new Border { Child = Pair(_label,_value),BorderThickness = new Thickness(0,0,0,slot == 8 ? 0 : 1) };
                    line.SetResourceReference(Border.BorderBrushProperty,"LineBrush");
                    Children.Add(line);
                    return;
                }
                _label.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
                _value.FontWeight = FontWeights.Bold;
                _bar.Margin = new Thickness(8,0,8,0);
                if (slot < 3)
                {
                    if (slot < 2)
                        _value.SetResourceReference(TextBlock.ForegroundProperty, slot == 0 ? "CpuFanTextBrush" : "GpuFanTextBrush");
                    _value.FontSize = 17;
                    _value.FontWeight = _label.FontWeight = FontWeights.Bold;
                    _duty.SetResourceReference(TextBlock.ForegroundProperty,accent);
                    _duty.MinWidth = 34;
                    _duty.TextAlignment = TextAlignment.Right;
                    var unit = Note("RPM");
                    unit.Margin = new Thickness(10,0,0,0);
                    Children.Add(Pair(Inline(_label,new Border { Child=_value, MinWidth=49 },unit),_duty));
                    _label.MinWidth = 33;
                    SizeChanged += (_,e) =>
                    {
                        if (!e.WidthChanged) return;
                        var compact=e.NewSize.Width<285;
                        _bar.Margin = new Thickness(compact ? 122 : 142,0,42,0);
                        unit.Margin = new Thickness(compact ? 4 : 10,0,0,0);
                        _value.FontSize = compact ? 15 : 17;
                    };
                    Children.Add(_bar);
                }
                else
                {
                    var line = new DockPanel();
                    DockPanel.SetDock(_value,Dock.Right);
                    line.Children.Add(_label);
                    _duty.SetResourceReference(TextBlock.ForegroundProperty,accent);
                    _duty.TextAlignment = TextAlignment.Right;
                    _duty.MinWidth = 44;
                    _duty.Margin = new Thickness(4,0,0,0);
                    DockPanel.SetDock(_duty,Dock.Right);
                    line.Children.Add(_duty);
                    line.Children.Add(_value);
                    line.Children.Add(_bar);
                    SizeChanged += (_,e) =>
                    {
                        if (!e.WidthChanged) return;
                        var compact = e.NewSize.Width < 285;
                        _label.FontSize = _value.FontSize = _duty.FontSize = compact ? 12 : 13;
                        _bar.Margin = new Thickness(compact ? 5 : 8,0,compact ? 5 : 8,0);
                        _duty.MinWidth = compact ? 37 : 44;
                    };
                    Children.Add(line);
                }
            }
            internal void Show(string label,string? value,double? percent = null,string? hint = null)
            {
                Visibility = value is null ? Visibility.Collapsed : Visibility.Visible;
                _label.Text = label;
                _value.Text = value;
                _value.ToolTip = value;
                _duty.Text = percent.HasValue && value?.EndsWith('%') != true ? $"{percent:0.#}%" : "";
                _duty.ToolTip = _bar.ToolTip = hint;
                _bar.Visibility = percent.HasValue ? Visibility.Visible : Visibility.Hidden;
                _bar.Value = percent ?? 0;
            }
        }

        private void RenderSummary(StatusDto? status)
        {
            var ec = status?.Device is { MachineTrusted:true, Caps.EcRead:true } ? status.Ec : null;
            var fans = ec == null ? null : _fans;
            void Fan(int slot,string name,long? rpm,long? duty)
            {
                var applied = duty is >= 0 and <= 100;
                double? relative = status?.FanRpmScale is > 0 && rpm.HasValue
                    ? Math.Clamp(rpm.Value * 100d / status.FanRpmScale.Value,0,100) : null;
                _metrics[slot].Show(name,rpm?.ToString(),applied ? duty : relative,
                    Loc.T("转速比"));
            }
            var duties = CoolView.AppliedDuties(fans);
            Fan(0,"CPU",ec?.Fan1Rpm,duties.Cpu);
            Fan(1,"GPU",ec?.Fan2Rpm,duties.Gpu);
            Fan(2,"SYS",status?.Device?.Caps?.FanCount == 3 &&
                ec?.Fan3Rpm is { ValueKind:System.Text.Json.JsonValueKind.Number } fan &&
                fan.TryGetInt32(out var third) ? third : null,duties.Sys);
            _fanSource.Text = fans?.Enabled switch
                { true => Loc.T("自定义风扇"), false => Loc.T("固件控制"), _ => "" };
            var mem = status?.Memory;
            var vmem = status?.Hwmon?.Vmem;
            _fanSource.ToolTip = ec != null && duties.Cpu == null && duties.Gpu == null && status?.FanRpmScale is > 0
                ? Loc.T("转速占比") : null;
            var ram = mem?.Percent ?? (mem?.Total > 0 ? mem.Used * 100d / mem.Total : null);
            var vm = vmem?.Percent ?? (vmem?.LimitGb > 0 ? vmem.UsedGb * 100 / vmem.LimitGb : null);
            _metrics[3].Show(Loc.T("物理内存"),mem is { Used:{} used, Total:>0 }
                ? $"{used/1073741824d:F1} / {mem.Total/1073741824d:0.#} GB"
                : ram.HasValue ? $"{ram:F1}%" : null,ram);
            _metrics[4].Show(Loc.T("虚拟内存"),vmem is { UsedGb:{} v,LimitGb:>0 }
                ? $"{v:F1} / {vmem.LimitGb:0.#} GB" : vmem?.UsedGb is {} amount ? $"{amount:F1} GB"
                : vm.HasValue ? $"{vm:F1}%" : null,vm);
            var disks = status?.DiskInfo?.Where(d => d is { UsedBytes:>=0,VolumeBytes:>0 });
            var capacity = disks?.Sum(d => d.VolumeBytes) ?? 0;
            var occupied = disks?.Sum(d => d.UsedBytes) ?? 0;
            _metrics[5].Show(Loc.T("总存储占用"),capacity > 0 ? $"{occupied/1073741824d:0} / {capacity/1073741824d:0} GB" : null,
                capacity > 0 ? occupied * 100d / capacity : null);
            _pch.Text = status?.Pch is {} p ? $"{p:0.#} °C" : "";
            _pch.Visibility = _pch.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            for (var i = 0; i < 3; i++) _metrics[i].Height = _metrics[2].Visibility == Visibility.Visible ? 29 : 44;
            var battery = status?.Battery is { Present:true } b ? b : null;
            _battery.Display(battery?.Percent);
            _charge.Text = battery?.Percent is {} pct ? $"{pct}%" : "";
            _source.Text = battery?.Plugged switch { true => Loc.T("交流供电"),false => Loc.T("电池供电"),_ => "" };
            var net = status?.Network;
            if (net is { RecvRate:{} rxRate, SentRate:{} txRate })
                _metrics[6].Show(Loc.T("下行 / 上行"),"↓ " + Humanize.Rate((long)rxRate) + "   ↑ " + Humanize.Rate((long)txRate));
            else _metrics[6].Show(Loc.T("网络速率"),net?.Rate is {} rate ? Humanize.RateInteger(rate) : null);
            _metrics[7].Show(Loc.T("接收 / 发送"),net is { RecvMb:{} rx,SentMb:{} tx } ?
                Humanize.TrafficMb(rx) + " / " + Humanize.TrafficMb(tx) : null);
            var health = battery?.HealthPct is {} h ? $"{h:0.#}%" : null;
            _metrics[8].Show(Loc.T("电池健康度"),health);
        }

        private void Caption(Button button,string? text,bool active)
        {
            var caption = _captions[button];
            if (caption.Text == (text ?? "") && (button.Tag is "active") == active && caption.Visibility == (string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible)) return;
            caption.Text = text;
            caption.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
            button.Tag = active ? "active" : null;
            caption.SetResourceReference(TextBlock.ForegroundProperty,active ? _keys[button] : "DimBrush");
        }

        internal DashboardPanel(ConsoleOverview owner, ConsoleLayout layout, bool trusted)
        {
            _owner = owner;
            _api = owner._api;
            _backlightWritable = _api.BacklightWritable;
            _cpu = new Meter(owner, "CPU", "CpuMeterBrush");
            _gpu = new Meter(owner, "GPU", "GpuMeterBrush");
            _mode.FontSize = 33;
            _mode.RenderTransformOrigin = new Point(.5,.5);
            _mode.SetResourceReference(UIElement.RenderTransformProperty,"ModeSlant");
            _mode.FontWeight = FontWeights.Black;
            _mode.HorizontalAlignment = _plan.HorizontalAlignment = HorizontalAlignment.Center;
            _mode.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
            foreach (var name in new[] { Loc.T("办公"), Loc.T("游戏"), Loc.T("狂暴") })
            {
                var index = _modes.Children.Count;
                var button = ActionButton(name, () => PerfView.SelectProfile(_api,index));
                var symbol = UiKit.Icon(new[]{Icons.ModeOffice,Icons.ModeGame,Icons.ModeBeast}[index],15);
                button.Content = Inline(symbol,new TextBlock { Text=name,Margin = new Thickness(4,0,0,0) });
                button.Margin = new Thickness(1);
                button.Height = 34;
                button.Padding = new Thickness(2,0,2,0);
                button.FontSize = 13;
                button.FontWeight = FontWeights.SemiBold;
                _modes.Children.Add(button);
            }
            var bezel = new Border { Child=_modes, Padding=new Thickness(4), BorderThickness=new Thickness(1),
                MaxWidth=224, Margin=new Thickness(4,12,4,3) };
            bezel.SetResourceReference(Border.BorderBrushProperty,"LineBrush");
            bezel.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
            bezel.SetResourceReference(Border.BackgroundProperty,"BgBrush");
            EcBlockUi.ShadeCard(bezel,_modes);
            _mode.Margin = new Thickness(0,3,0,0);
            _profileName.SetResourceReference(UIElement.VisibilityProperty,"Decoration");
            _profileName.Margin = new Thickness(0);
            _profileName.FontSize = 12;
            _profileName.FontWeight = FontWeights.Bold;
            _plan.MinHeight = 15;
            _plan.Margin = new Thickness(0,5,0,0);
            _plan.TextWrapping = TextWrapping.NoWrap;
            _plan.TextTrimming = TextTrimming.CharacterEllipsis;
            _plan.FontSize = 12;
            var profile = Column(_profileName,_mode,bezel,_plan);
            _profileName.HorizontalAlignment = HorizontalAlignment.Center;
            _profileName.SetResourceReference(TextBlock.ForegroundProperty,"AccBrush");
            profile.VerticalAlignment = VerticalAlignment.Center;
            var top = _header = Row((1,_cpu),(.90,Ec(profile,trusted)),(1,_gpu));
            top.SizeChanged += (_,e) =>
            {
                if (e.WidthChanged) _mode.FontSize = Math.Clamp(Math.Round(e.NewSize.Width * .0295),26,38);
            };
            top.SetResourceReference(Panel.BackgroundProperty,"PanelBrush");
            top.Margin = CardMargin;
            Grid.SetColumnSpan(_wave,3);
            top.Children.Insert(0,_wave);
            top.SizeChanged += (_,_) => UpdateHeaderClip();
            _fan = ActionButton(Loc.T("最大转速"),ToggleFan);
            _backlight = ActionButton(Loc.T("键盘背光"),null);
            _backlight.Click += (_,_) =>
            {
                var current = _backlightTarget ?? _owner._lastDashboardStatus?.Ec?.BacklightLevel;
                if (NextBacklight(current) is not int next) return;
                Execute(_backlight,() => _api.Post("/api/ec/backlight",new JsonObject { ["enabled"] = next > 0, ["level"] = next }),
                    _ =>
                    {
                        // 快速连点时，EC 的下一帧可能还是上一档。仅在写入成功后暂存目标档。
                        _backlightTarget = next;
                        _backlightDeadline = Environment.TickCount64 + 3000;
                    });
            };
            _lock = ActionButton(Loc.T("Win 键"), () =>
                _api.Post("/api/keyboard/win-lock",new JsonObject { ["locked"] = !_api.WinKeyLocked }));
            _fn = ActionButton("Fn Lock",null);
            _pad = ActionButton(Loc.T("触控板"),ToggleTouchpad);
            _camera = ActionButton(Loc.T("摄像头"),null);
            foreach (var indicator in new[] { _camera, _fn })
            {
                indicator.Focusable = false;
                indicator.IsHitTestVisible = false;
                indicator.IsTabStop = false;
            }
            Geometry[] icons = [Icons.Fan, Icons.Keyboard, Icons.Window,
                Geometry.Parse("M2,5H22V19H2Z M2,15H22 M12,15V19"),
                Geometry.Parse("M7,10V7A5,5 0 0 1 17,7V10 M6,10H18Q20,10 20,12V19Q20,21 18,21H6Q4,21 4,19V12Q4,10 6,10Z M8,18V13H11 M8,15.5H10 M13,18V14.5M13,15.5Q16.5,13 16.5,16V18"),
                Geometry.Parse("M2,6H16V18H2Z M16,10L22,7V17L16,14Z")];
            string[] accents = ["Ok2Brush","ConsoleViolet","WarnBrush","ConsoleSky","AccBrush","Ok2Brush"];
            var controls = new UniformGrid { Columns=2 };
            var indicators = new UniformGrid { Columns=2 };
            var preview = Note(Loc.T("状态预览"));
            preview.FontSize = 11;
            preview.Margin = new Thickness(4,2,4,1);
            _switches.RowDefinitions.Add(new RowDefinition { Height=new GridLength(2,GridUnitType.Star) });
            _switches.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto });
            _switches.RowDefinitions.Add(new RowDefinition());
            Grid.SetRow(preview,1);
            Grid.SetRow(indicators,2);
            _switches.Children.Add(controls);
            _switches.Children.Add(preview);
            _switches.Children.Add(indicators);
            foreach (var button in new[] { _fan,_backlight,_lock,_pad,_fn,_camera })
            {
                var slot = controls.Children.Count + indicators.Children.Count;
                var symbol = UiKit.Icon(icons[slot],22);
                symbol.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,accents[slot]);
                symbol.Margin = new Thickness(0,0,10,0);
                var caption = Note("");
                caption.Margin = new Thickness(0,3,0,0);
                caption.FontSize = 12;
                caption.SetResourceReference(TextBlock.ForegroundProperty,accents[slot]);
                _captions.Add(button,caption);
                _keys.Add(button,accents[slot]);
                button.Template = (ControlTemplate)owner.FindResource("ConsoleShortcut");
                button.FontSize = 13;
                button.SetResourceReference(Control.ForegroundProperty,"TxtBrush");
                var title = new TextBlock { Text=button.Content.ToString(),FontWeight=FontWeights.SemiBold };
                var readOnly = button == _fn || button == _camera;
                if (readOnly)
                {
                    caption.Margin = new Thickness(0);
                    button.Template = (ControlTemplate)owner.FindResource("ConsoleStatusPreview");
                }
                button.Content = Inline(symbol,Column(title,caption));
                button.SizeChanged += (_,e) =>
                {
                    if (!e.WidthChanged) return;
                    bool narrow = e.NewSize.Width < 139;
                    button.Padding = narrow ? new Thickness(8,0,9,0) : new Thickness(12,0,12,0);
                    symbol.Margin = new Thickness(0,0,narrow ? 6 : 10,0);
                    symbol.Width = symbol.Height = narrow ? 18 : 22;
                    title.FontSize = narrow ? 12 : 13;
                    caption.FontSize = narrow ? 11 : 12;
                };
                button.SetResourceReference(Control.BorderBrushProperty, accents[slot]);
                button.MinHeight = 38;
                button.BorderThickness = new Thickness(0);
                button.Margin = new Thickness(3.5);
                (readOnly ? indicators : controls).Children.Add(button);
            }
            Caption(_fn,"Fn + Esc",false);
            Caption(_pad,Loc.T("触控板设置"),false);
            Caption(_lock,_api.HasState ? Loc.T("读取中…") : null,false);
            Caption(_camera,_api.HasState ? Loc.T("读取中…") : null,false);
            _lock.IsEnabled = false;
            var lightLevel = Level(Loc.T("屏幕亮度"),_brightness);
            var volumeLevel = Level(Loc.T("系统音量"),_volume);
            var quick = layout.Section(Loc.T("快捷控制"),Icons.Sliders,null,_switches,
                EcBlockUi.Shade(lightLevel,_brightness),EcBlockUi.Shade(volumeLevel,_volume));
            Trends = new TrendSurface();
            // 矮窗口优先保留读数高度，压缩图表和快捷区的纵向间隔。
            owner.SizeChanged += (_,e) =>
            {
                var height = e.NewSize.Height+56;
                var compact = height < 815;
                top.MinHeight = compact ? 172 : e.NewSize.Width < 960 ? 189 : 194;
                var band = Math.Clamp((height - 600) / 3,compact ? 66 : 74,140);
                Trends.Height = 26 + 3 * band;
                lightLevel.Height = volumeLevel.Height = compact ? 32 : Math.Clamp((Trends.Height - 266)/2,42,60);
                _switches.Margin = compact ? new Thickness(-3.5,2,-3.5,3) : new Thickness(-3.5,7,-3.5,7);
                // 快捷键等分图表剩余高度，避免大窗口把按键拉成方块。
                _switches.Height = Math.Clamp(Trends.Height - lightLevel.Height * 2 - (compact ? 5 : 14),
                    compact ? 156 : 174, 252);
                var gap = Math.Max(0,(Trends.Height - _switches.Height - 2 * lightLevel.Height - 14) / 2);
                if (gap > 0) _switches.Margin = new Thickness(-3.5,7 + gap,-3.5,7 + gap);
            };
            var periods = new StackPanel { Orientation = Orientation.Horizontal };
            var buttons = new List<Button>();
            var selected = HistoryWindow.DefaultSec;
            void SelectPeriod(int seconds)
            {
                selected = seconds;
                Trends.SetPeriod(seconds);
                foreach (var button in buttons)
                {
                    bool active = (int)button.Tag == seconds;
                    button.SetResourceReference(Control.ForegroundProperty,active ? "AccBrush" : "DimBrush");
                    button.SetResourceReference(Control.BackgroundProperty,active ? "AccSoftBrush" : "BgBrush");
                    button.SetResourceReference(Control.BorderBrushProperty,active ? "AccBrush" : "LineBrush");
                }
            }
            foreach (var seconds in new[] { HistoryWindow.ShortSec, HistoryWindow.DefaultSec })
            {
                var option = new Button { Content = $"{seconds}s", Margin = new Thickness(0,0,4,0), Tag = seconds,
                    Padding = new Thickness(0), Width=50,Height=28,FontSize=12, Style = layout.Style("MiniButton") };
                buttons.Add(option);
                periods.Children.Add(option);
                option.Click += async (_,_) =>
                {
                    if (selected == seconds) return;
                    var previous = selected;
                    SelectPeriod(seconds);
                    if (!_api.HasState) return;
                    periods.IsEnabled = false;
                    try
                    {
                        var result = await Task.Run(() => _api.Post("/api/model/preset", new JsonObject
                        {
                            ["path"] = new JsonArray(HistoryWindow.ConfigSection,HistoryWindow.ConfigKey),
                            ["value"] = seconds
                        }));
                        if (!result.Ok)
                        {
                            SelectPeriod(previous);
                            (Window.GetWindow(_owner) as MainWindow)?.Toast(result.Why(Loc.T("历史曲线时间保存失败")),false);
                        }
                    }
                    catch (Exception ex)
                    {
                        SelectPeriod(previous);
                        (Window.GetWindow(_owner) as MainWindow)?.Toast(ex.Message,false);
                    }
                    finally { periods.IsEnabled = true; }
                };
            }
            SelectPeriod(selected);
            periods.Loaded += (_,_) =>
            {
                if (!periods.IsEnabled || !_api.HasState) return;
                var current = _api.HistoryWindowSec;
                if (selected != current) SelectPeriod(current);
            };
            var export = new Button { Content = Loc.T("导出 CSV"), Margin=new Thickness(5,0,0,0), MinWidth=78, Height=28, Padding=new Thickness(8,0,8,0), FontSize=12, Style = layout.Style("MiniButton") };
            export.Click += (_,_) => ExportCsv(_api,export);
            periods.Children.Add(export);
            var guide = Note(Loc.T("点击波形锁定"));
            guide.FontSize = 11;
            guide.Margin = new Thickness(10,0,0,0);
            guide.VerticalAlignment = VerticalAlignment.Center;
            var history = layout.SectionWithHint(Loc.T("历史趋势"),Icons.Chart,periods,guide,[Trends]);
            history.SizeChanged += (_,_) => guide.Visibility = history.ActualWidth >= 500 ? Visibility.Visible : Visibility.Collapsed;
            _source.Margin = new Thickness(0);
            _charge.FontSize = 22;
            _charge.Margin = new Thickness(7,5,6,5);
            _charge.FontWeight = FontWeights.Bold;
            _source.SetResourceReference(TextBlock.ForegroundProperty,"OkBrush");
            _metrics[5].Visibility = Visibility.Collapsed;
            _fanSource.Margin = new Thickness(0);
            _fanSource.VerticalAlignment = VerticalAlignment.Center;
            var pch = Pair(Note(Loc.T("PCH 温度")),_pch);
            pch.SetBinding(VisibilityProperty,new System.Windows.Data.Binding("Visibility"){Source=_pch});
            var summary = Row((1,Ec(layout.Section(Loc.T("散热系统"),Icons.Fan,_fanSource,
                    _metrics[0],_metrics[1],_metrics[2],pch),trusted)),
                (1,layout.Section(Loc.T("资源占用"),Icons.Ram,null,_metrics[3..6])),
                (1,layout.Section(Loc.T("网络与供电"),Icons.Battery,null,
                    Inline(_battery,_charge,_source),_metrics[6],_metrics[7],_metrics[8])));
            summary.MinHeight = 172;
            var barcode = new System.Windows.Shapes.Path { Data=Geometry.Parse(
                "M0,0V12 M3,0V12 M5,0V12 M9,0V12 M14,0V12 M16,0V12 M19,0V12 M26,0V12 M30,0V12 M32,0V12 M36,0V12 M39,0V12 M43,0V12 M47,0V12"),
                Margin = new Thickness(0,0,9,0), VerticalAlignment=VerticalAlignment.Center, Opacity=.7 };
            barcode.SetResourceReference(UIElement.VisibilityProperty,"Decoration");
            barcode.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"DimBrush");
            var log = UiKit.Icon(Icons.Log,15);
            log.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"DimBrush");
            _state.Margin = new Thickness(8,0,0,0);
            _uptime.Margin = new Thickness(0);
            var footer = new Border { Child=Pair(Inline(log,_state),Inline(barcode,_uptime)), Margin=new Thickness(3,3,3,0),
                Padding=new Thickness(7,0,7,0), BorderThickness=new Thickness(0,1,0,0) };
            footer.SetResourceReference(Border.BorderBrushProperty,"LineHoverBrush");
            var root = Column(top, Row((2,history),(1,quick)),summary,footer);
            var poll = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Normal)
                { Interval = TimeSpan.FromMilliseconds(350) };
            void RefreshShortcuts()
            {
                if (!poll.IsEnabled || !_api.HasState) return;
                RefreshKeyboard();
                RefreshCamera();
                RefreshPlan();
                RefreshLevel(_brightness);
                RefreshLevel(_volume);
            }
            poll.Tick += (_,_) => RefreshShortcuts();
            ObserveVisibility(root,active =>
            {
                _pollGeneration++;
                _cameraGeneration++;
                poll.IsEnabled = active && _api.HasState;
                if (!poll.IsEnabled) return;
                _nextCameraRead = _nextPlanRead = 0;
                ((LevelState)_brightness.Tag).NextRead = 0;
                ((LevelState)_volume.Tag).NextRead = 0;
                RefreshShortcuts();
            });
            layout.Mount(root);
        }

        private Button ActionButton(string label, Func<ActResult>? action)
        {
            var button = new Button { Content = label, Margin = new Thickness(3), Padding = new Thickness(3,7,3,7),
                Style = (Style)_owner.FindResource("MiniButton") };
            if (action is not null) button.Click += (_,_) => Execute(button,action);
            return button;
        }

        private async void Execute(Button button,Func<ActResult> action, Action<ActResult>? onSuccess = null)
        {
            if (!_api.HasState || !_pending.Add(button)) return;
            button.IsEnabled = false;
            if (_modes.Children.Contains(button)) _modes.IsEnabled = false;
            try
            {
                var result = await Task.Run(action);
                if (result.Ok) onSuccess?.Invoke(result);
                if (Window.GetWindow(_owner) is MainWindow window)
                {
                    var message = result.Ok ? result.Raw?["message"]?.ToString() ?? Loc.T("已应用") : result.Why(Loc.T("操作失败"));
                    window.Toast(message,result.Ok);
                }
            }
            catch (Exception ex) { (Window.GetWindow(_owner) as MainWindow)?.Toast(ex.Message,false); }
            finally
            {
                _pending.Remove(button);
                button.IsEnabled = true;

                if (_modes.Children.Contains(button)) _nextPlanRead = 0;
                if (_owner.IsLoaded) Render(_owner._lastDashboardStatus,_fans);
            }
        }

        private Grid Level(string label, Slider slider)
        {
            slider.IsMoveToPointEnabled = true;
            slider.Minimum = 0;
            slider.Maximum = 100;
            slider.IsEnabled = false;
            slider.Style = (Style)_owner.FindResource("RangeSlider");
            var value = Note($"{slider.Value:0}%");
            value.Visibility = Visibility.Hidden;
            slider.IsEnabledChanged += (_,_) => value.Visibility = slider.IsEnabled ? Visibility.Visible : Visibility.Hidden;
            slider.ValueChanged += (_,_) => value.Text = $"{slider.Value:0}%";
            slider.Tag = new LevelState();
            slider.TickFrequency = slider.SmallChange = 1;
            slider.LargeChange = 5;
            slider.IsSnapToTickEnabled = true;
            slider.ValueChanged += (_,_) =>
            {
                var state = (LevelState)slider.Tag;
                if (state.Syncing || !_api.HasState || !slider.IsEnabled || !slider.IsVisible) return;
                state.Version++;
                if (!state.Writing) WriteLevel(slider,state);
            };
            value.HorizontalAlignment = HorizontalAlignment.Right;
            value.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
            value.FontWeight = FontWeights.Bold;
            var name = Note(label);
            name.Margin = value.Margin = new Thickness(0);
            name.TextWrapping = TextWrapping.NoWrap;
            name.VerticalAlignment = value.VerticalAlignment = VerticalAlignment.Center;
            var line = Row((.92,name),(2.1,slider),(.83,value));
            line.ColumnDefinitions[0].MinWidth = Loc.IsEnglish ? 76 : 61;
            line.ColumnDefinitions[2].MinWidth = 42;
            line.Height = 46;
            return line;
        }

        private sealed class LevelState
        {
            internal bool Syncing, Reading, Writing;
            internal int Version;
            internal long NextRead;
        }

        private static void DisplayLevel(Slider slider,double level)
        {
            if (slider.IsMouseCaptureWithin || !double.IsFinite(level) || level is < 0 or > 100) return;
            var state = (LevelState)slider.Tag;
            state.Syncing = true;
            try
            {
                slider.Value = Math.Round(level);
                slider.IsEnabled = true;
            }
            finally { state.Syncing = false; }
        }

        private static int? BrightnessOf(JsonObject? data) =>
            data?["level"] is JsonValue v && v.TryGetValue<int>(out var n) && n is >= 0 and <= 100 ? n : null;

        // 轨道点击、键盘与拖动共用同一路。两个滑块各自串行，只提交最新目标。
        private async void WriteLevel(Slider slider,LevelState state)
        {
            bool screen = slider == _brightness;
            state.Writing = true;
            try
            {
                while (true)
                {
                    await Task.Delay(screen ? 100 : 32);
                    var version = state.Version;
                    int level = (int)Math.Round(slider.Value);
                    double? applied;
                    string? error = null;
                    if (screen)
                    {
                        if (QControl.Hal.Sys.LidSwitch.IsClosed == true) return;
                        var result = await Task.Run(() => _api.Post("/api/display/brightness",new JsonObject { ["level"] = level }));
                        applied = BrightnessOf(result.Raw);
                        if (!result.Ok) error = result.Why(Loc.T("亮度调整失败"));
                    }
                    else
                    {
                        applied = await Task.Run(() => MicProbe.OutputLevel(level / 100f) * 100d);
                        if (!applied.HasValue) error = Loc.T("音量调整失败");
                    }
                    if (version != state.Version) continue;
                    if (applied.HasValue) DisplayLevel(slider,applied.Value);
                    if (error != null) (Window.GetWindow(_owner) as MainWindow)?.Toast(error,false);
                    break;
                }
            }
            catch (Exception ex) { (Window.GetWindow(_owner) as MainWindow)?.Toast(ex.Message,false); }
            finally { state.Writing = false; state.NextRead = 0; }
        }

        private async void RefreshLevel(Slider slider)
        {
            var state = (LevelState)slider.Tag;
            if (state.Reading || state.Writing || slider.IsMouseCaptureWithin || Environment.TickCount64 < state.NextRead) return;
            var generation = _pollGeneration;
            var version = state.Version;
            var screen = slider == _brightness;
            state.Reading = true;
            state.NextRead = Environment.TickCount64 + (screen ? 1300 : 300);
            try
            {
                double? level = screen
                    ? await Task.Run(() => BrightnessOf(_api.Brightness()))
                    : await Task.Run(() => MicProbe.OutputLevel() * 100d);
                if (generation != _pollGeneration || version != state.Version || slider.IsMouseCaptureWithin || !slider.IsLoaded) return;
                if (level.HasValue && (!screen || QControl.Hal.Sys.LidSwitch.IsClosed != true)) DisplayLevel(slider,level.Value);
                else slider.IsEnabled = false;
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            finally { state.Reading = false; }
        }

        private ActResult ToggleFan()
        {
            var fans = _api.FanState();
            if (fans?.EcHurricane == true) return ActResult.Fail(Loc.T("请先退出 Fn + 1 强冷"));
            if (ManualMax(fans))
                return _api.Post("/api/fan/mode",new JsonObject { ["mode"] = "auto" });
            // 后端统一处理自定义曲线、临时满转和交回固件。
            return _api.Post("/api/ec/fan-max",new JsonObject());
        }

        private ActResult ToggleTouchpad()
        {
            if (KeyWatch.TouchpadEnabled() is bool before && !_api.WinKeyLocked)
            {
                if (!Input.TouchpadShortcut.Send()) return ActResult.Fail(Loc.T("请松开修饰键后再切换触控板"));
                for (int i = 0; i < 15; i++)
                {
                    Thread.Sleep(60);
                    if (KeyWatch.TouchpadEnabled() == !before) return new(true,null,null);
                }
            }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:devices-touchpad")
                { UseShellExecute = true });
            return new(true,null,new JsonObject { ["message"] = Loc.T("请在 Windows 设置中切换触控板") });
        }

        private async void RefreshKeyboard()
        {
            if (_readingKeys) return;
            var generation = _pollGeneration;
            _readingKeys = true;
            try
            {
                var (keys,pad) = await Task.Run(() => (_api.ShortcutState(),KeyWatch.TouchpadEnabled()));
                if (generation != _pollGeneration) return;
                _lock.IsEnabled = !_pending.Contains(_lock);
                Caption(_lock,Loc.T(keys.WinLocked ? "已锁定" : "未锁定"),keys.WinLocked);
                Caption(_fn,keys.FnLocked switch { true => Loc.T("已锁定"), false => Loc.T("未锁定"), _ => "Fn + Esc" },keys.FnLocked == true);
                if (_cameraRevision != keys.CameraRevision)
                {
                    _cameraRevision = keys.CameraRevision;
                    _cameraGeneration++;
                    _nextCameraRead = 0;
                    RefreshCamera();
                }
                Caption(_pad,pad.HasValue ? Loc.T(pad.Value ? "已启用" : "已关闭") : Loc.T("系统设置"),pad == true);
                _pad.ToolTip = keys.WinLocked || pad == null ? Loc.T("打开 Windows 触控板设置") : Loc.T("切换触控板");
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            finally { _readingKeys = false; }
        }

        private void DisplayCamera(bool? on)
        {
            _cameraOn = on;
            _camera.IsEnabled = on.HasValue && !_pending.Contains(_camera);
            Caption(_camera,on is bool enabled ? Loc.T(enabled ? "已启用" : "已关闭") : Loc.T("未检测到"),on == true);
        }

        private async void RefreshCamera()
        {
            if (_readingCamera || _pending.Contains(_camera) || Environment.TickCount64 < _nextCameraRead) return;
            var generation = _cameraGeneration;
            _readingCamera = true;
            _nextCameraRead = Environment.TickCount64 + 2000;
            try
            {
                var camera = await Task.Run(() => _api.CameraEnabled);
                if (generation == _cameraGeneration) DisplayCamera(camera);
            }
            catch (Exception ex)
            {
                if (generation == _cameraGeneration) DisplayCamera(null);
                System.Diagnostics.Debug.WriteLine(ex);
            }
            finally { _readingCamera = false; }
        }

        private async void RefreshPlan()
        {
            if (_readingPlan || Environment.TickCount64 < _nextPlanRead) return;
            var generation = _pollGeneration;
            _readingPlan = true;
            _nextPlanRead = Environment.TickCount64 + 10000;
            try
            {
                var plan = await Task.Run(_api.ActivePlanName);
                if (generation != _pollGeneration) return;
                _plan.Text = plan == null ? "" : Loc.T("电源计划") + " · " + Loc.T(plan);
            }
            catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            finally { _readingPlan = false; }
        }

        internal void Render(StatusDto? status,FanCurveStateDto? fans)
        {
            _fans = fans;
            RenderSummary(status);
            _cpu.Display(status?.Cpu?.Name,status?.Ec?.CpuTemp,status?.Cpu?.Usage,status?.Cpu?.Power,status?.Cpu?.FreqMhz,null,status?.Cpu?.Voltage);
            var gpu = status?.Gpu is { Available: true } available ? available : null;
            _gpu.Display(gpu?.Name,gpu?.Temp,gpu?.Usage,gpu?.Power,gpu?.Clock,gpu?.Hotspot,memory:gpu?.MemUsed);
            var canWrite = status?.Device is { MachineTrusted:true, WritesAllowed:true } && status.Ec?.Contended != true;
            var supported = status?.Device?.Caps?.PerfModes;
            _modes.IsEnabled = !_pending.Any(b => _modes.Children.Contains(b)) && canWrite && supported?.Count > 0;
            string[] keys = ["office","game","beast"];
            for (var i = 0; i < keys.Length; i++)
            {
                var choice = (Button)_modes.Children[i];
                choice.IsEnabled = supported?.Contains(keys[i]) == true;
                var active = status?.Perf?.Mode == keys[i];
                if (choice.Tag is bool selected && selected == active) continue;
                choice.Tag = active;
                choice.SetResourceReference(Control.TemplateProperty,active ? "ConsolePrimary" : "ConsoleButton");
                choice.SetResourceReference(Control.BackgroundProperty,"BgBrush");
                choice.SetResourceReference(Control.ForegroundProperty,active ? "OnAccFgBrush" : "TxtBrush");
                var glyph = (System.Windows.Shapes.Path)((StackPanel)choice.Content).Children[0];
                glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,
                    active ? "OnAccFgBrush" : i == 0 ? "Ok2Brush" : i == 2 ? "WarnBrush" : "AccBrush");
            }
            _switches.IsEnabled = _api.HasState && status?.Ec?.Contended != true;
            _fan.IsEnabled = !_pending.Contains(_fan) && canWrite && status?.Device?.Caps?.FanManual == true && fans?.EcHurricane != true;
            _fan.ToolTip = fans?.EcHurricane == true ? Loc.T("请先退出 Fn + 1 强冷") :
                fans?.Enabled == true ? Loc.T("满转时切换到手动控制，再点一次恢复自动曲线") : Loc.T("再次点击交还固件控制");
            ToolTipService.SetShowOnDisabled(_fan,true);
            var max = status?.FanOemMax == true || ManualMax(fans);
            Caption(_fan,fans?.EcHurricane == true ? Loc.T("强冷中") : max ? Loc.T("已开启") :
                status?.FanOemMax.HasValue == true ? Loc.T("未开启") : null,max);
            var level = status?.Ec?.BacklightLevel;
            if (level == _backlightTarget || Environment.TickCount64 >= _backlightDeadline)
                _backlightTarget = null;
            level = _backlightTarget ?? level;
            Caption(_backlight,level is >= 0 and <= 2 ? (Loc.IsEnglish ? "" : Loc.T("亮度") + " ") + $"{level*50}%" : null,level > 0);
            _state.Text = status?.Ts is {} time && time is > 0 and < 253402300799
                ? DateTimeOffset.FromUnixTimeSeconds((long)time).ToLocalTime().ToString("HH:mm:ss") + "   " + Loc.T("监测就绪")
                : Loc.T(status?.Device?.Name);
            _wave.Profile = Math.Max(0,Array.IndexOf(keys,status?.Perf?.Mode));
            _backlight.IsEnabled = !_pending.Contains(_backlight) && canWrite && status?.Ec?.BacklightLevel is >= 0 and <= 2 && _backlightWritable;
            _camera.IsEnabled = _cameraOn.HasValue && !_pending.Contains(_camera);
            var profile = Array.IndexOf(keys,status?.Perf?.Mode);
            _profileName.Text = profile >= 0 ? $"──   P R O F I L E    /    0{profile+1}   ──" : "";
            _mode.Text = status?.Perf?.Mode switch
            {
                "office"=>Loc.T("办公模式"), "game"=>Loc.T("游戏模式"), "beast"=>Loc.T("狂暴模式"), _=>Loc.T("性能模式")
            };
            _uptime.Text = status?.System?.UptimeS is long seconds ? Loc.T("已运行") + "   " + TimeSpan.FromSeconds(seconds).ToString("g") : "";
        }

        private sealed class Meter : StackPanel
        {
            private readonly TextBlock _model = Note(""), _usageText = Value(), _hint = Note("");
            private readonly Viewbox _hintBox;
            private readonly UsageDial _ring = new() { Width = 112, Height = 112 };
            private readonly SegmentBar _usage = new() { Height = 7 };
            private readonly (FrameworkElement Row,TextBlock Reading)[] _stats = new (FrameworkElement,TextBlock)[4];

            internal Meter(ConsoleOverview owner, string label, string brush)
            {
                Margin = new Thickness(20,12,20,12);
                var icon = UiKit.Icon(label == "CPU" ? Icons.Cpu : Icons.Gpu,18);
                icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,brush);
                var title = Value(label);
                title.Margin = new Thickness(10,2,4,2);
                title.FontSize = 19;
                title.FontWeight = FontWeights.Bold;
                title.SetResourceReference(TextBlock.ForegroundProperty,brush);
                _model.Margin = new Thickness(6,6,0,5);
                _model.FontWeight = FontWeights.SemiBold;
                _model.TextTrimming = TextTrimming.CharacterEllipsis;
                _model.TextWrapping = TextWrapping.NoWrap;
                _model.TextAlignment = TextAlignment.Right;
                _model.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
                var head = new DockPanel { Children = { Inline(icon,title),_model } };
                Children.Add(head);
                _ring.ColorKey = brush;
                _hint.HorizontalAlignment = _usageText.HorizontalAlignment = HorizontalAlignment.Center;
                _hint.Margin = new Thickness(0);
                _hint.FontSize = 11;
                _usageText.FontSize = 38;
                _usageText.FontFamily = new FontFamily("Bahnschrift");
                _usageText.FontWeight = FontWeights.Bold;
                // 下方越靠近圆弧，可用的弦长越短。固定读数区，长热点值只在区内缩放。
                _usageText.Margin = new Thickness(0);
                _hint.TextWrapping = TextWrapping.NoWrap;
                _hintBox = new Viewbox { Child=_hint, Width=60, Height=14, StretchDirection=StretchDirection.DownOnly };
                var center = Column(
                    new Viewbox { Child=_usageText, Width=74, Height=40, StretchDirection=StretchDirection.DownOnly },
                    _hintBox);
                center.VerticalAlignment = VerticalAlignment.Center;
                var gauge = new Grid { Width=112,Height=112,Children = { _ring,center } };
                var stats = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                string[] labels = ["温度","功耗","频率",label == "CPU" ? "电压" : "显存"];
                string[] units = ["°C","W","GHz",label == "CPU" ? "V" : "GB"];
                for (int i=0;i<4;i++)
                {
                    var value = Value();
                    value.FontFamily = new FontFamily("Bahnschrift");
                    value.FontSize = i == 0 ? 22 : 17;
                    value.FontWeight = FontWeights.Bold;
                    if (i == 0) value.SetResourceReference(TextBlock.ForegroundProperty,brush);
                    var name = Note(i == 0 && Loc.IsEnglish ? "Temp" : Loc.T(labels[i]));
                    if (i == 0) name.ToolTip = Loc.T(labels[i]);
                    var unit = Note(units[i]);
                    unit.VerticalAlignment = VerticalAlignment.Center;
                    unit.MinWidth = 16;
                    unit.Margin = name.Margin = new Thickness(0);
                    var line = Pair(name,Inline(value,unit));
                    line.MinHeight = 28;
                    stats.Children.Add(line);
                    _stats[i] = (line,value);
                }
                var dial = new Viewbox { Child=gauge, Height=124, MaxWidth=124, Margin=new Thickness(0,0,6,0),
                    HorizontalAlignment=HorizontalAlignment.Left };
                owner.SizeChanged += (_,e) =>
                {
                    var compact = e.NewSize.Height + 56 < 815;
                    dial.Height = compact ? 108 : e.NewSize.Width < 960 ? 119 : 124;
                    Margin = new Thickness(20,compact ? 7 : 12,20,compact ? 7 : 12);
                    foreach (var entry in _stats) entry.Row.MinHeight = compact ? 25 : 28;
                };
                Children.Add(Row((.9,dial),(1,stats)));
                _usage.Margin = new Thickness(0,8,0,0);
                _usage.ColorKey = brush;
                _usage.HighContrast = true;
                Children.Add(_usage);
            }

            internal void Display(string? name,double? temperature,double? usage,double? watts,double? clock,double? hotspot,
                double? voltage = null,double? memory = null)
            {
                _model.Text = name;
                _model.ToolTip = name;
                _usageText.Text = usage is double percent ? $"{percent:0}%" : "";
                _hint.Text = hotspot is {} hot ? Loc.T("热点") + $" {hot:0.#}°" : "";
                _hintBox.Visibility = hotspot.HasValue ? Visibility.Visible : Visibility.Collapsed;
                _ring.Value = usage ?? 0;
                _usage.Visibility = usage.HasValue ? Visibility.Visible : Visibility.Hidden;
                _usage.Value = usage ?? 0;
                void Show(int index,string? text)
                {
                    _stats[index].Reading.Text = text;
                    _stats[index].Row.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
                }
                Show(0,temperature?.ToString("0"));
                Show(1,watts?.ToString("0.#"));
                Show(2,(clock/1000)?.ToString("F2"));
                Show(3,voltage?.ToString("F2") ?? (memory/1024)?.ToString("F1"));
            }
        }

        private sealed class UsageDial : FrameworkElement
        {
            private static readonly Geometry Ticks = CreateTicks();
            internal string ColorKey { get; set; } = "AccBrush";
            private int _value;
            internal double Value
            {
                set
                {
                    // 圆弧按整百分比绘制，小数变化只刷新中心读数。
                    var next = (int)Math.Clamp(value,0,100);
                    if (_value == next) return;
                    _value = next;
                    InvalidateVisual();
                }
            }

            private static Point Polar(double n,double r)
            {
                var a = Math.PI * (n / 50 - .5);
                return new Point(56+r*Math.Cos(a),56+r*Math.Sin(a));
            }

            private static Geometry CreateTicks()
            {
                var ticks = new StreamGeometry();
                using (var path = ticks.Open())
                {
                    for (var i=0;i<60;i++)
                    {
                        var n = i * 100d / 60;
                        path.BeginFigure(Polar(n,51),false,false);
                        path.LineTo(Polar(n,i%5 == 0 ? 56 : 53),true,false);
                    }
                }
                ticks.Freeze();
                return ticks;
            }

            protected override void OnRender(DrawingContext dc)
            {
                var active = (Brush)FindResource(ColorKey);
                var track = (Brush)FindResource("ConsoleTrack");
                dc.DrawEllipse(null,new Pen(track,7),new Point(56,56),45,45);
                if (!UiTheme.Rounded) dc.DrawGeometry(null,new Pen(active,1.3),Ticks);
                if (_value == 0) return;
                var arc = new StreamGeometry();
                using (var path = arc.Open())
                {
                    path.BeginFigure(Polar(0,45),false,false);
                    for (var i=1;i<=_value;i++) path.LineTo(Polar(i,45),true,true);
                }
                arc.Freeze();
                var pen = new Pen(active,7);
                if (UiTheme.Rounded) pen.StartLineCap = pen.EndLineCap = PenLineCap.Round;
                dc.DrawGeometry(null,pen,arc);
            }
        }

        private sealed class SegmentBar : FrameworkElement
        {
            private double _value;
            private int _lit = -1;
            internal bool HighContrast { get; set; }
            internal string ColorKey { get; set; } = "AccBrush";
            internal double Value
            {
                set
                {
                    var next = Math.Clamp(value,0,100);
                    if (_value == next) return;
                    _value = next;
                    if (_lit != LitCount) InvalidateVisual();
                }
            }

            private int LitCount => (int)Math.Ceiling(ActualWidth * _value / 100 / 8);

            protected override void OnRender(DrawingContext dc)
            {
                var on = (Brush)FindResource(ColorKey);
                var off = (Brush)FindResource(HighContrast ? "ConsoleTrack" : "RingTrackBrush");
                _lit = LitCount;
                var radius = UiTheme.Rounded ? 3 : 0;
                for (var x = 0; x < ActualWidth; x += 8)
                    dc.DrawRoundedRectangle(x < _lit * 8 ? on : off, null,
                        new Rect(x,0,Math.Min(6,ActualWidth-x),ActualHeight),radius,radius);
            }
        }

        private sealed class SignalBackdrop : FrameworkElement
        {
            private int _profile;
            private WriteableBitmap? _image;
            private (Size Size, double Dpi, bool Light, int Profile, string Accent) _imageKey;

            // 逐列计算折线覆盖率。先合成 32 条线，再乘纵向渐隐，避免交点过亮。
            private void PaintWaves(WriteableBitmap image,
                double width, double height, int offset, double scale, bool light)
            {
                int rows = image.PixelHeight;
                // 分块写入，临时数组控制在 64 KiB 以内。
                int columns = Math.Max(1,16384 / rows);
                var pixels = System.Buffers.ArrayPool<int>.Shared.Rent(columns * rows);
                Span<double> y = stackalloc double[32];
                Span<double> slope = stackalloc double[32];
                Span<double> radius = stackalloc double[32];
                var start = ((SolidColorBrush)FindResource("CpuMeterBrush")).Color;
                var stop = ((SolidColorBrush)FindResource("GpuMeterBrush")).Color;
                double fade = light ? .25 : .54;
                image.Lock();
                try
                {
                    int segment = -1;
                    for (int left=0;left<image.PixelWidth;left+=columns)
                    {
                        int count = Math.Min(columns,image.PixelWidth-left);
                        Array.Clear(pixels,0,count*rows);
                        for (int col=0;col<count;col++)
                        {
                            double x = (left+col+.5)/width;
                            double u = x*120;
                            if ((int)u != segment)
                            {
                                segment = (int)u;
                                for (int i=0;i<32;i++)
                                {
                                    double phase = i/31.0;
                                    double Wave(int t) => (160+phase*58+(28+_profile*9)*Math.Sin(t*.108+phase*2.6)
                                        +15*Math.Cos(t*.195-phase*3))*height/220-offset;
                                    y[i] = Wave(segment);
                                    slope[i] = Wave(segment+1)-y[i];
                                    double dy = slope[i]*120/width;
                                    radius[i] = .55*scale*Math.Sqrt(1+dy*dy);
                                }
                            }
                            for (int i=0;i<32;i++)
                            {
                                double center = y[i]+slope[i]*(u-segment);
                                double opacity = (light ? .76 : .48)*(.18+.44*i/31);
                                double reach = radius[i]+.5;
                                int end = Math.Min(rows,(int)Math.Ceiling(center+radius[i]));
                                for (int row=Math.Max(0,(int)(center-radius[i]));row<end;row++)
                                {
                                    double coverage = Math.Clamp(reach-Math.Abs(row+.5-center),0,1);
                                    ref int a = ref pixels[row*count+col];
                                    a += (int)((255-a)*coverage*opacity+.5);
                                }
                            }
                            double t = x * x * (3 - 2 * x);
                            int Blend(byte a,byte b) => (int)(a+(b-a)*t+.5);
                            int r = Blend(start.R,stop.R), g = Blend(start.G,stop.G), b = Blend(start.B,stop.B);
                            for (int row=0;row<rows;row++)
                            {
                                ref int pixel = ref pixels[row*count+col];
                                if (pixel==0) continue;
                                int a = (int)(pixel*Math.Clamp(((row+offset+.5)/height-fade)/(1-fade),0,1)+.5);
                                pixel = (a<<24) | ((r*a+127)/255<<16) | ((g*a+127)/255<<8) | (b*a+127)/255;
                            }
                        }
                        image.WritePixels(new Int32Rect(left,0,count,rows),pixels,count*4,0);
                    }
                }
                finally
                {
                    image.Unlock();
                    System.Buffers.ArrayPool<int>.Shared.Return(pixels);
                }
            }

            internal int Profile
            {
                set
                {
                    if (_profile == value) return;
                    _profile = value;
                    InvalidateVisual();
                }
            }

            protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
            {
                base.OnDpiChanged(oldDpi,newDpi);
                InvalidateVisual();
            }

            protected override void OnRender(DrawingContext dc)
            {
                var w = ActualWidth;
                var h = ActualHeight;
                if (w <= 0 || h <= 0) return;
                if (!UiTheme.Rounded)
                {
                    var grid = new Pen((Brush)FindResource("LineBrush"),1);
                    dc.PushOpacity(.42);
                    for (var x=0;x<w;x+=22) dc.DrawLine(grid,new Point(x,0),new Point(x,h));
                    for (var y=0;y<h;y+=22) dc.DrawLine(grid,new Point(0,y),new Point(w,y));
                    dc.Pop();
                }
                var themed = UiTheme.Palette != UiTheme.EffectivePalette;
                var sky = ((SolidColorBrush)FindResource(themed ? "AccentFillBrush" : "AccBrush")).Color;
                var violet = ((SolidColorBrush)FindResource("Acc2Brush")).Color;
                if (themed && UiTheme.Palette == UiPalette.Light && !UiTheme.EffectivePalette.Graphite)
                {
                    // 两个仪表各自带一点底光，中央模式标题区留白。
                    void GaugeGlow(double x, Color color)
                    {
                        var center = new Point(x, .52);
                        var glow = new RadialGradientBrush
                        {
                            Center = center, GradientOrigin = center, RadiusX = .27, RadiusY = .85
                        };
                        color.A = 38;
                        glow.GradientStops.Add(new GradientStop(color, 0));
                        color.A = 0;
                        glow.GradientStops.Add(new GradientStop(color, 1));
                        dc.DrawRectangle(glow, null, new Rect(RenderSize));
                    }
                    GaugeGlow(.075, sky);
                    GaugeGlow(.73, violet);
                }
                else if (!themed)
                {
                    var tint = new LinearGradientBrush(Color.FromArgb(22,sky.R,sky.G,sky.B),
                        Color.FromArgb(24,violet.R,violet.G,violet.B),0.0);
                    tint.GradientStops.Add(new GradientStop(Colors.Transparent,.45));
                    dc.DrawRectangle(tint,null,new Rect(RenderSize));
                }
                if (!UiTheme.Rounded)
                {
                    var stripe = new Pen((Brush)FindResource("Acc2Brush"),3.5);
                    for (int i=0;i<8;i++) dc.DrawLine(stripe,new Point(w-82+i*7,5),new Point(w-79+i*7,0));
                }

                var light = UiTheme.Palette == UiPalette.Light;
                var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
                // 超大窗口按像素预算限制背景缓存，不改变控件和读数的分辨率。
                scale = Math.Min(scale,Math.Sqrt(1048576/(w*h*.61)));
                var key = (RenderSize,scale,light,_profile,UiTheme.Accent.Key);
                int offset = (int)(h*(light ? .4 : .54)*scale);
                if (_image == null || _imageKey != key)
                {
                    int width = (int)Math.Ceiling(w*scale);
                    int height = (int)Math.Ceiling(h*scale)-offset;
                    if (_image == null || _image.PixelWidth != width || _image.PixelHeight != height ||
                        _imageKey.Dpi != scale)
                        _image = new WriteableBitmap(
                            width,height,96*scale,96*scale,PixelFormats.Pbgra32,null);
                    PaintWaves(_image,w*scale,h*scale,offset,scale,light);
                    _imageKey = key;
                }
                dc.DrawImage(_image,new Rect(0,offset/scale,_image.Width,_image.Height));
            }
        }
    }
}
