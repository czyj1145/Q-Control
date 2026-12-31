using System.Windows;
using System.Windows.Controls;
using QControl.App.Http.Contract;
using static QControl.App.Ui.Views.ConsoleLayout;

namespace QControl.App.Ui.Views;

public partial class SettingsView
{
    internal Border EcTagBox = null!;
    internal TextBlock EcTag = null!;
    internal StackPanel EcRows = null!;
    internal StackPanel StartRows = null!;
    internal ComboBox LanguageCombo = null!;
    internal TextBlock ThemeTag = null!;
    internal StackPanel UiRows = null!;
    internal Border VendorTagBox = null!;
    internal TextBlock VendorTag = null!;
    internal StackPanel VendorRows = null!;

    private KvRow[]? _accessRows;
    private readonly List<(Button Button,ThemeMode Mode)> _appearances = new();

    private readonly List<(Button Button, bool Rounded)> _styles = new();

    private sealed record AccentOption(UiPalette.AccentPreset Preset, string Label, System.Windows.Media.Brush Swatch);

    private ComboBox AccentPicker()
    {
        var picker = new ComboBox { Style = (Style)FindResource("Select"), MinWidth = 116,
            Height = ActionHeight, Margin = new Thickness(7,0,0,0), ToolTip = Loc.T("主题色") };
        System.Windows.Automation.AutomationProperties.SetName(picker,Loc.T("主题色"));
        // 下拉项与收起后的选中项各自实例化模板，避免复用弹层布局后的可视对象。
        picker.ItemTemplate = (DataTemplate)FindResource("AccentOptionTemplate");
        foreach (var preset in UiPalette.Presets)
        {
            var sample = UiPalette.Dark.WithAccent(preset);
            var label = Loc.T(preset.Label);
            var text = new TextBlock { Text = label, FontFamily = picker.FontFamily,
                FontSize = picker.FontSize, FontWeight = FontWeights.SemiBold };
            text.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            // 按最长译名固定宽度，预留色块和间隔 29、模板边距 37、两侧留白 12。
            picker.MinWidth = Math.Max(picker.MinWidth, Math.Ceiling(text.DesiredSize.Width) + 78);
            var item = new AccentOption(preset, label,
                new System.Windows.Media.LinearGradientBrush(sample.Acc,
                    preset.Key == "graphite" ? UiPalette.Light.WithAccent(preset).Acc : sample.Acc2, 0));
            picker.Items.Add(item);
            if (preset == UiTheme.Accent) picker.SelectedItem = item;
        }
        picker.Width = picker.MinWidth;
        picker.SelectionChanged += async (_,_) =>
        {
            if (picker.SelectedItem is not AccentOption { Preset: var preset } ||
                preset == UiTheme.Accent || Window.GetWindow(this) is not MainWindow window) return;
            picker.IsEnabled = false;
            try
            {
                var result = await Task.Run(() => _api.Post("/api/app/settings",
                    new System.Text.Json.Nodes.JsonObject { ["accent"] = preset.Key }));
                if (!result.Ok)
                {
                    picker.SelectedIndex = Array.IndexOf(UiPalette.Presets,UiTheme.Accent);
                    Toast(result.Why(Loc.T("保存失败")),false);
                }
                else if (window.IsLoaded) UiTheme.SetAccent(preset);
            }
            finally { picker.IsEnabled = true; }
        };
        return picker;
    }

    private FrameworkElement StylePicker()
    {
        var panel = Inline();
        foreach (var (name,rounded) in new[] { ("硬朗",false), ("圆润",true) })
        {
            var button = new Button { Content = Loc.T(name), Style = (Style)FindResource("MiniButton"),
                Margin = new Thickness(7,0,0,0), Height = ActionHeight, FontSize = ActionFontSize,
                Padding = new Thickness(12,0,12,0) };
            button.Click += async (_,_) =>
            {
                if (rounded == UiTheme.Rounded || Window.GetWindow(this) is not MainWindow window) return;
                panel.IsEnabled = false;
                try
                {
                    var result = await Task.Run(() => _api.Post("/api/app/settings",
                        new System.Text.Json.Nodes.JsonObject { ["rounded"] = rounded }));
                    if (!result.Ok) Toast(result.Why(Loc.T("保存失败")),false);
                    else if (window.IsLoaded) UiTheme.SetRounded(rounded);
                }
                finally { panel.IsEnabled = true; }
            };
            _styles.Add((button,rounded));
            panel.Children.Add(button);
        }
        return panel;
    }

    private FrameworkElement AppearancePicker()
    {
        var panel = Inline();
        foreach (var (name,mode) in new[] { ("夜间",ThemeMode.Dark),("日间",ThemeMode.Light),("跟随系统",ThemeMode.Auto) })
        {
            var button = new Button { Content=Loc.T(name),Style=(Style)FindResource("MiniButton"),Margin=new Thickness(7,0,0,0), Height=ActionHeight,FontSize=ActionFontSize,Padding=new Thickness(9,0,9,0) };
            button.Click += (_,_) =>
            {
                if (UiTheme.SetMode(mode)) _api.SaveTheme(UiTheme.Token(mode));
                SyncThemeViews();
            };
            _appearances.Add((button,mode));
            panel.Children.Add(button);
        }
        return panel;
    }

    private (bool? Device,bool? Admin,bool? Writes)? _shownAccess;

    private void RenderAccess(StatusDto? status)
    {
        if (_accessRows is not {} rows) return;
        bool? readable = status?.Device is {} device ? device.MachineTrusted == true && device.Caps?.EcRead == true : null;
        var state = (readable,status?.Env?.Admin,status?.EcWrites);
        if (_shownAccess == state) return;
        _shownAccess = state;
        ReadOnlySpan<bool?> flags = [null,readable,status?.Env?.Admin,status?.EcWrites,null,null];
        for (var i=0; i<flags.Length; i++)
        {
            var value = flags[i];
            if (i is 1 or 2 or 3)
                rows[i].Value.Text = value switch { true => Loc.T("已通过"),false => Loc.T("未通过"),_ => Loc.T("等待状态") };
            rows[i].Value.SetResourceReference(TextBlock.ForegroundProperty,value switch
                { true => "OkBrush",false => "HotBrush",_ => "DimBrush" });
        }
    }

    private void InitializeConsole(ConsoleLayout layout)
    {
        EcTagBox = new() { Style = layout.Style("CardTag") };
        EcTag = Note(Loc.TKey("X0011"));
        EcRows = new();
        StartRows = new();
        LanguageCombo = new() { Style = layout.Style("Select"), ToolTip = Loc.TKey("X0204") };
        LanguageCombo.SelectionChanged += Language_Changed;
        ThemeTag = Note(Loc.TKey("X0011"));
        UiRows = new();
        VendorTagBox = new() { Style = layout.Style("CardTag") };
        VendorTag = Note(Loc.TKey("X0011"));
        VendorRows = new();
        EcTagBox.Child = EcTag;
        VendorTagBox.Child = VendorTag;
        LanguageCombo.MinWidth = 128;
        var about = new AboutView(_api,aboutOnly:true);
        var trusted = _api.MachineTrusted;
        UiRows.Children.Add(UiKit.MakeSetRow(this,Icons.Keyboard,Loc.T("界面语言"),
            Loc.T("切换后重新打开窗口生效"),LanguageCombo).Root);
        var protections = new StackPanel();
        string[] gates = ["禁写地址名单","机型与能力校验","管理员权限","用户写入总开关","Arm 二次授权","命令速率限制"];
        string[] descriptions = ["禁止向受限地址写入","校验本机型号和 EC 能力","检查当前进程权限",
            "需手动允许写入","按命令检查二次授权","限制连续下发频率"];
        _accessRows = new KvRow[gates.Length];
        for (int i=0;i<gates.Length;i++)
        {
            var number = Value($"{i+1:00}");
            number.SetResourceReference(TextBlock.ForegroundProperty,i<4 ? "OkBrush" : "AccBrush");
            number.TextAlignment = TextAlignment.Center;
            number.VerticalAlignment = VerticalAlignment.Center;
            number.Margin = new Thickness(0);
            var box = new Border { Child=number,Width=28,Height=25,VerticalAlignment=VerticalAlignment.Center,Margin=new Thickness(0,0,9,0) };
            box.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
            box.SetResourceReference(Border.BackgroundProperty,"Panel2Brush");
            var name = Value(Loc.T(gates[i]));
            name.Margin = new Thickness(0);
            var caption = Note(Loc.T(descriptions[i]));
            caption.Margin = new Thickness(0,2,0,0);
            caption.FontSize = 12;
            var state = Note("");
            state.FontSize = 11;
            var line = new DockPanel();
            line.Children.Add(box);
            line.Children.Add(Column(Pair(name,state),caption));
            var root = new Border { Child=line, Padding=new Thickness(0,6,0,6),BorderThickness=new Thickness(0,0,0,i == 5 ? 0 : 1) };
            root.SetResourceReference(Border.BorderBrushProperty,"LineBrush");
            _accessRows[i] = new KvRow { Root=root,Value=state };
            protections.Children.Add(root);
        }
        var checks = layout.Section(Loc.T("EC 写入六道门禁"),Icons.Shield,null,protections);
        var write = layout.Section(Loc.T("EC 写入"),Icons.Ec,EcTagBox,EcRows);
        var start = layout.FlowSection(Loc.T("启动与窗口"),Icons.Window,Note(Loc.T("本地偏好")),StartRows);
        var keys = layout.FlowSection(Loc.T("界面与按键"),Icons.Keyboard,ThemeTag,UiRows);
        var vendor = layout.FlowSection(Loc.T("原厂软件"),Icons.Power,VendorTagBox,VendorRows);
        var reset = new Button { Content=Loc.T("恢复出厂设置"),Style=layout.Style("MiniButtonDanger"),
            Height=ActionHeight,Padding=new Thickness(12,0,12,0),FontSize=ActionFontSize };
        reset.Click += async (_,_) => await SysView.RestoreDefaultsAsync(this,_api,reset);
        var automationButton = new Button { Content=Loc.T("管理规则…"),Style=layout.Style("MiniButton"),
            Height=ActionHeight,Padding=new Thickness(12,0,12,0),FontSize=ActionFontSize };
        automationButton.Click += (_,_) => _ = AutomationDialog.ShowAsync(this,_api);
        var automation = layout.FlowSection(Loc.T("自动化"),Icons.Auto,null,
            Pair(Note(Loc.T("按电源、电量、温度、进程和前台窗口条件自动切换性能模式、亮度、CPU 配置、电源计划或风扇曲线。")),automationButton));
        var recovery = layout.FlowSection(Loc.T("配置恢复"),Icons.Shield,null,
            Pair(Note(Loc.T("重置全部预设，包括性能、散热和背光。")),reset));
        var groups = Column(start,keys,vendor,automation,recovery);
        groups.Name = "PreferenceGroups";
        foreach (var card in new[] { keys,vendor,automation,recovery })
            card.SetResourceReference(FrameworkElement.MarginProperty,"GroupGap");
        var preferences = new Border { Child = groups,Margin = CardMargin,
            VerticalAlignment = VerticalAlignment.Top };
        preferences.SetResourceReference(Border.PaddingProperty,"GroupInset");
        preferences.SetResourceReference(Border.BorderThicknessProperty,"GroupEdge");
        preferences.SetResourceReference(Border.BorderBrushProperty,"LineBrush");
        var columns = Row((1,Column(about,checks,Ec(write,trusted))),(1.94,preferences));
        columns.SizeChanged += (_,e) =>
        {
            columns.ColumnDefinitions[1].Width = new GridLength(e.NewSize.Width < 980 ? 1.75 : 1.94,GridUnitType.Star);
        };
        layout.Mount(columns);
        RenderAccess(null);
    }
}
