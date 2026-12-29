using QControl.App.Ui.Views;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace QControl.App.Ui;

public partial class MainWindow
{
    // 共享主题也用于独立窗口，只有主窗口内的控件使用控制台样式。
    public bool UseConsoleStyles => true;

    private readonly Dictionary<string,FrameworkElement> _views = new();
    private ConsoleOverview? _overview;
    private ConsoleSystem? _systemBoard;

    private FrameworkElement GetPage(string key)
    {
        if (!_views.TryGetValue(key,out var view))
        {
            var start = Environment.TickCount64;
            _pageMemory.Building(start,GC.GetTotalAllocatedBytes(false));
            view = key switch
            {
                "dash" => new ConsoleOverview(_api),
                "sys" => new ConsoleSystem(_api),
                "perf" => new PerfView(_api),
                "cool" => new CoolView(_api),
                "light" => new LightView(_api),
                "hw" => new HardwareView(_api),
                "about" => new AboutView(_api),
                "set" => new SettingsView(_api),
                _ => throw new ArgumentOutOfRangeException(nameof(key))
            };
            _views.Add(key,view);
        }
        return view;
    }

    private void SelectPageInstance(FrameworkElement view)
    {
        switch (view)
        {
            case ConsoleOverview overview: _overview = overview; break;
            case ConsoleSystem system: _systemBoard = system; break;
            case PerfView perf: _perf = perf; break;
            case CoolView cool: _cool = cool; break;
            case LightView light: _light = light; break;
            case HardwareView hw: _hw = hw; break;
            case AboutView about: _about = about; break;
            case SettingsView set: _set = set; break;
        }
    }

    private readonly Dictionary<string, ToggleButton> _consoleItems = new();

    private static (string Number, string Caption) Section(string key) => key switch
    {
        "dash" => ("01","OVERVIEW"), "perf" => ("02","PERFORMANCE"),
        "cool" => ("03","COOLING"), "light" => ("04","LIGHTING"),
        "sys" => ("05","SYSTEM"), "hw" => ("06","HARDWARE"),
        "about" => ("07","DIAGNOSTICS"), _ => ("08","SETTINGS")
    };

    private void SetPageHeader(string key)
    {
        foreach (var (name,item) in _consoleItems)
        {
            item.IsChecked = name == key;
            item.SetResourceReference(ForegroundProperty,name == key ? "OnAccFgBrush" : "DimBrush");
        }
        var section = Section(key);
        PageNumber.Text = section.Number;
        PageTitle.Text = LayoutTitle(key,Meta[key].Title);
        PageDesc.Text = string.Join("\u2009",section.Caption.ToCharArray());
        PageDesc.Visibility = Loc.IsEnglish ? Visibility.Collapsed : Visibility.Visible;
    }

    private string LayoutTitle(string key, string title) =>
        key == "about" ? Loc.T("诊断中心") : title;

    private void InitializeLayout()
    {
        MachineCaption.Text = Loc.T("机型");
        WriteCaption.Text = Loc.T("EC 写入");
        MachineIcon.Content = UiKit.Icon(Icons.Monitor,14);
        WriteIcon.Content = UiKit.Icon(Icons.Ec,14);
        BuildLabel.Text = "v" + AppState.AppVersion.TrimStart('v','V');
        foreach (var spec in VisibleMainNav.Concat(FootNav))
        {
            if (spec.Key is "dash" or "sys")
            {
                var heading = new TextBlock { Text = Loc.T(spec.Key == "dash" ? "监测与控制" : "设备与管理"),
                    Margin = new Thickness(10,spec.Key == "sys" ? 17 : 14,0,6), FontSize = 11, LineHeight = 19 };
                heading.SetResourceReference(ForegroundProperty,"DimBrush");
                ConsoleMenu.Children.Add(heading);
            }
            var text = new StackPanel { Margin = new Thickness(14,0,0,0) };
            text.Children.Add(new TextBlock { Text = LayoutTitleForConsole(spec), FontSize=14, LineHeight=20, FontWeight = FontWeights.SemiBold });
            text.Children.Add(new TextBlock { Text = Section(spec.Key).Caption, Margin = new Thickness(0,1,0,0), FontSize = 10.5, LineHeight=14,
                FontFamily = new System.Windows.Media.FontFamily("Bahnschrift"), Opacity = .8 });
            var caption = (TextBlock)text.Children[1];
            if (Loc.IsEnglish) caption.Visibility = Visibility.Collapsed;
            var item = new ToggleButton { Content = new StackPanel { Orientation = Orientation.Horizontal,
                Children = { UiKit.Icon(spec.Icon,20),text } }, Template = (ControlTemplate)FindResource("ConsoleNavigation"), Height=54.5,
                Focusable = false };
            item.SizeChanged += (_,e) =>
            {
                if (!e.WidthChanged) return;
                var narrow = e.NewSize.Width < 130;
                text.Margin = new Thickness(narrow ? 7 : 14,0,0,0);
                caption.FontSize = narrow ? 9 : 10.5;
            };
            item.SetResourceReference(ForegroundProperty,"DimBrush");
            item.Click += (_,_) => ShowPage(spec.Key);
            _consoleItems.Add(spec.Key,item);
            if (spec.Key == "set") ConsoleSettings.Content = item;
            else ConsoleMenu.Children.Add(item);
        }
        // 设置与设备状态固定在底部。矮窗口按导航区的实际余量收紧行距。
        var buttons = ConsoleMenu.Children.OfType<ToggleButton>().ToArray();
        var headings = ConsoleMenu.Children.OfType<TextBlock>().ToArray();
        ConsoleScroller.SizeChanged += (_,e) =>
        {
            if (!e.HeightChanged) return;
            if (buttons.Length == 0) return;
            var headers = headings.Sum(t => t.DesiredSize.Height);
            var height = Math.Clamp(Math.Floor((e.NewSize.Height - headers - 2) * 2 / buttons.Length) / 2,41,54.5);
            foreach (var button in buttons) button.Height = height;
        };
        static string LayoutTitleForConsole(NavSpec spec) => spec.Key == "about" ? Loc.T("诊断中心") : spec.Label;
        SizeChanged += (_,e) =>
        {
            if (e.WidthChanged) SizeConsole(e.NewSize.Width);
        };
        SizeConsole(ActualWidth);
        UpdateThemeIcon();
    }

    private void SizeConsole(double width)
    {
        var compact = width is > 0 and <= 1100;
        ConsoleBrand.FontSize = compact ? 14 : 19;
        RailColumn.Width = new GridLength(compact && !Loc.IsEnglish ? 138 : 174);
        PageHeader.Margin = new Thickness(compact ? 12 : 14,0,0,0);
        PageHeader.MaxWidth = Math.Max(230,width * .32);
    }

    private void ChangeAppearance(object sender, RoutedEventArgs e)
    {
        ToggleTheme();
    }

}
