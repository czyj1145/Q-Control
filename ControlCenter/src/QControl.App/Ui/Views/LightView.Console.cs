using System.Windows;
using System.Windows.Controls;
using static QControl.App.Ui.Views.ConsoleLayout;

namespace QControl.App.Ui.Views;

public partial class LightView
{
    internal TextBlock EcBlockNote = null!;
    internal Grid Body = null!;
    internal StackPanel TabsHost = null!;
    internal System.Windows.Controls.Primitives.UniformGrid ModeHost = null!;
    internal StackPanel Ctl = null!;
    internal Controls.SwitchButton LightSwitch = null!;
    internal StackPanel SecSync = null!;
    internal Controls.SwitchButton SyncSwitch = null!;
    internal StackPanel SecLightSync = null!;
    internal Controls.SwitchButton LightSyncSwitch = null!;
    internal StackPanel SecAllSync = null!;
    internal Controls.SwitchButton FullSyncSwitch = null!;
    internal Controls.CardButton ResetButton = null!;
    internal Grid EffHost = null!;
    internal Controls.ColorWheel Wheel = null!;
    internal TextBlock BrightValue = null!;
    internal Slider BrightSlider = null!;
    internal StackPanel SecExtraLights = null!;
    internal Grid LogoRow = null!;
    internal Button LogoSwatch = null!;
    internal Grid TailRow = null!;
    internal Button TailSwatch = null!;
    internal TextBlock HexText = null!;
    internal ComboBox AutoOffCombo = null!;

    private TextBlock? _zoneName;
    private Border? _colorSample;

    private Panel _swatchRow = null!;

    private void InitializeConsole(ConsoleLayout layout)
    {
        EcBlockNote = Note("");
        EcBlockNote.Visibility = Visibility.Collapsed;
        Body = new();
        TabsHost = new() { Orientation = Orientation.Horizontal };
        ModeHost = new() { Columns = 4 };
        Ctl = new();
        LightSwitch = new() { Style = layout.Style("SwitchButton"), ToolTip = Loc.TKey("X0172") };
        LightSwitch.Click += Light_Click;
        SecSync = new();
        SyncSwitch = new() { Style = layout.Style("SwitchButton"), ToolTip = Loc.TKey("X0170") };
        SyncSwitch.Click += Sync_Click;
        SecLightSync = new();
        LightSyncSwitch = new() { Style = layout.Style("SwitchButton"), ToolTip = Loc.TKey("X0168") };
        LightSyncSwitch.Click += LightSync_Click;
        SecAllSync = new();
        FullSyncSwitch = new() { Style = layout.Style("SwitchButton"), ToolTip = Loc.TKey("X0244") };
        FullSyncSwitch.Click += FullSync_Click;
        ResetButton = new() { Style = layout.Style("MiniCard"), ToolTip = Loc.TKey("X0166") };
        ResetButton.Click += Reset_Click;
        EffHost = new();
        Wheel = new();
        BrightValue = Note(Loc.TKey("X0011"));
        BrightSlider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, Minimum = 0, Maximum = 2, TickFrequency = 1, SmallChange = 1, LargeChange = 1, IsSnapToTickEnabled = true };
        SecExtraLights = new() { Visibility = Visibility.Collapsed };
        LogoRow = new();
        LogoSwatch = new() { Style = layout.Style("MiniButton"), Tag = "logo", ToolTip = Loc.TKey("X0162") };
        LogoSwatch.Click += Extra_Click;
        TailRow = new();
        TailSwatch = new() { Style = layout.Style("MiniButton"), Tag = "tail", ToolTip = Loc.TKey("X0160") };
        TailSwatch.Click += Extra_Click;
        HexText = Note("#FFFFFF");
        AutoOffCombo = new() { Style = layout.Style("Select"), ToolTip = Loc.TKey("X0159") };
        _lightingSurface = new LightingSurface(this);
        var onlyBrightness = _lighting.BrightnessOnly && _lighting.Extras.Count == 0;
        if (onlyBrightness) _lightingSurface.Visibility = Visibility.Collapsed;
        ModeHost.Columns = 4;
        ModeHost.HorizontalAlignment = HorizontalAlignment.Left;
        ModeHost.MaxWidth = 480;
        TabsHost.Margin = new Thickness(0,4,0,0);
        TabsHost.MinHeight = 36;
        var modeTitle = Note(Loc.T("系统模式档案"));
        modeTitle.Margin = new Thickness(20,0,9,0);
        modeTitle.SetBinding(VisibilityProperty,new System.Windows.Data.Binding("Visibility") { Source=ModeHost });
        var powerTitle = Value(Loc.T("灯光总开关"));
        powerTitle.VerticalAlignment = VerticalAlignment.Center;
        var mode = Inline(powerTitle,LightSwitch,modeTitle,ModeHost);
        LightSwitch.VerticalAlignment = modeTitle.VerticalAlignment = VerticalAlignment.Center;
        ResetButton.Content = Loc.T("恢复默认");
        ResetButton.HorizontalAlignment = HorizontalAlignment.Right;
        var preview = layout.Section(Loc.T("灯光预览"),Icons.Keyboard,null,mode,_lightingSurface,Pair(TabsHost,ResetButton));
        mode.Margin = new Thickness(0,5,0,5);
        mode.VerticalAlignment = VerticalAlignment.Stretch;
        _lightingSurface.Margin = new Thickness(0,6,0,6);
        _lightingSurface.SizeChanged += (_,e) =>
        {
            if (e.WidthChanged) _lightingSurface.Height = Math.Clamp((e.NewSize.Width - 96) / 4.8 + 46,185,300);
        };
        LightSwitch.Margin = new Thickness(6,0,0,0);
        BrightValue.FontWeight = FontWeights.Bold;
        BrightValue.SetResourceReference(ForegroundProperty,"TxtBrush");
        EffHost.Margin = new Thickness(0,10,0,10);
        BrightSlider.MinHeight = 39;
        AutoOffCombo.MinWidth = 119;
        ResetButton.Height = 36;
        ResetButton.MinWidth = 78;
        ResetButton.FontSize = 14;
        var brightness = Note(Loc.T("亮度"));
        brightness.VerticalAlignment = BrightValue.VerticalAlignment = VerticalAlignment.Center;
        brightness.Margin = BrightValue.Margin = new Thickness(0,11,0,0);
        var effects = layout.Section(Loc.T("亮度与效果"),Icons.Sun,null,
            Row((1.15,brightness),(1.7,BrightSlider),(.65,BrightValue)),EffHost,
            Pair(Note(Loc.T("自动熄灭")),AutoOffCombo));
        SecSync.Children.Add(Pair(Note(Loc.T("分区联动")),SyncSwitch));
        SecLightSync.Children.Add(Pair(Note(Loc.T("灯珠联动")),LightSyncSwitch));
        SecAllSync.Children.Add(Pair(Note(Loc.T("神光同步")),FullSyncSwitch));
        LogoRow.Children.Add(Pair(Note("Logo"),LogoSwatch));
        TailRow.Children.Add(Pair(Note(Loc.T("尾灯")),TailSwatch));
        SecExtraLights.Children.Add(LogoRow);
        SecExtraLights.Children.Add(TailRow);
        var swatches = new System.Windows.Controls.Primitives.UniformGrid { Rows=1, Margin=new Thickness(0,6,-4,6) };
        _swatchRow = swatches;
        ResetButton.Margin = new Thickness(8,4,0,0);
        BrightSlider.Margin = new Thickness(10,11,10,0);
        // 无额外灯珠时，避免由色轮撑高两侧卡片。联动选项仍按实际内容展开。
        var wheelLimit = _lighting.Extras.Count == 0 ? 128 : 145;
        Wheel.Width = Wheel.Height = wheelLimit;
        Wheel.HorizontalAlignment = HorizontalAlignment.Left;
        Wheel.VerticalAlignment = VerticalAlignment.Top;
        Wheel.Margin = new Thickness(0,6,20,4);
        _zoneName = Note("");
        _colorSample = new Border { Width=56,Height=24,Margin=new Thickness(0,0,6,0) };
        HexText.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
        HexText.FontFamily = new System.Windows.Media.FontFamily("Consolas");
        HexText.Margin = new Thickness(0);
        _colorSample.SetResourceReference(Border.CornerRadiusProperty,"SmallRadius");
        var hex = new Border { Child=HexText,Height=24,Padding=new Thickness(8,0,8,0) };
        HexText.VerticalAlignment = VerticalAlignment.Center;
        hex.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
        hex.SetResourceReference(Border.BackgroundProperty,"Panel2Brush");
        var picker = Inline(_colorSample,hex);
        picker.Cursor = System.Windows.Input.Cursors.Hand;
        picker.Background = System.Windows.Media.Brushes.Transparent;
        picker.ToolTip = Loc.T("选择颜色或输入 HEX / RGB");
        picker.Focusable = true;
        picker.MouseLeftButtonUp += (_,e) => { e.Handled = true; OpenColorPicker(); };
        picker.KeyDown += (_,e) =>
        {
            if (e.Key is System.Windows.Input.Key.Enter or System.Windows.Input.Key.Space)
            {
                e.Handled = true;
                OpenColorPicker();
            }
        };
        var sample = Pair(_zoneName,picker);
        sample.SetBinding(IsEnabledProperty,new System.Windows.Data.Binding("IsEnabled") { Source=Wheel });
        SecSync.Margin = SecLightSync.Margin = SecAllSync.Margin = new Thickness(0,3,0,3);
        // 神光同步放在联动列的最后一行：选中灯珠时紧跟「灯珠联动」，选键盘时
        // 灯珠联动收起、自然落到「分区联动」下面（用户 2026-12-31）。
        var colors = layout.Section(Loc.T("颜色与联动"),Icons.EffWave,null,
            new DockPanel { Children = { Wheel,Column(sample,swatches,SecExtraLights,SecSync,SecLightSync,SecAllSync) } });
        colors.SizeChanged += (_,e) =>
        {
            if (e.WidthChanged) Wheel.Width = Wheel.Height = Math.Clamp(e.NewSize.Width - 286,105,wheelLimit);
        };
        EcBlockUi.ShadeCard(preview,Ctl);
        EcBlockUi.ShadeCard(effects,BrightSlider);
        EcBlockUi.ShadeCard(colors,Wheel);
        Ctl.Children.Add(preview);
        Ctl.Children.Add(onlyBrightness ? effects : Row((1,effects),(1,colors)));
        Body.Children.Add(Ctl);
        layout.Mount(Column(EcBlockNote,Ec(Body,_lighting.Trusted)));
    }
}
