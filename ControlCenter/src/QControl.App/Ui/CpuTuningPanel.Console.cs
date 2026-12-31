using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using QControl.App.Ui.Views;
using QControl.Core.Power;
using static QControl.App.Ui.Views.ConsoleLayout;

namespace QControl.App.Ui;

internal partial class CpuTuningPanel
{
    internal TextBlock StateLine = null!;
    internal StackPanel EditBlock = null!;
    internal StackPanel Pl1Panel = null!;
    internal TextBlock Pl1Value = null!;
    internal Slider Pl1Slider = null!;
    internal StackPanel Pl2Panel = null!;
    internal TextBlock Pl2Value = null!;
    internal Slider Pl2Slider = null!;
    internal TextBlock Pl2Warn = null!;
    internal StackPanel AmdBlock = null!;
    internal TextBlock SplValue = null!;
    internal Slider SplSlider = null!;
    internal TextBlock SpptValue = null!;
    internal Slider SpptSlider = null!;
    internal TextBlock FpptValue = null!;
    internal Slider FpptSlider = null!;
    internal TextBlock AmdWarn = null!;
    // Intel PL1/PL2 那一行的外层容器：AMD 平台连同内容一起收起（只收 Pl1Panel/Pl2Panel 会留下两个空 Well）。
    internal FrameworkElement IntelLimitsRow = null!;
    internal StackPanel VoltSection = null!;
    internal TextBlock BiosLine = null!;
    internal Button RetryButton = null!;
    internal Button ApplyButton = null!;
    internal Button ResetButton = null!;

    private UniformGrid _profiles = null!, _voltages = null!;
    private void InitializeConsole(ConsoleLayout layout)
    {
        StateLine = Warning(10);
        EditBlock = new();
        Pl1Panel = new();
        Pl1Value = Note(Loc.TKey("X0011"));
        Pl1Slider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, ToolTip = Loc.TKey("X0019"), Minimum = 15, Maximum = 125, TickFrequency = 5, SmallChange = 5, LargeChange = 10, IsSnapToTickEnabled = true };
        Pl2Panel = new();
        Pl2Value = Note(Loc.TKey("X0011"));
        Pl2Slider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, ToolTip = Loc.TKey("X0017"), Minimum = 15, Maximum = 175, TickFrequency = 5, SmallChange = 5, LargeChange = 10, IsSnapToTickEnabled = true };
        Pl2Warn = Warning(6);
        AmdBlock = new() { Visibility = Visibility.Collapsed };
        SplValue = Note(Loc.TKey("X0011"));
        SplSlider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, ToolTip = Loc.TKey("X0015"), Minimum = 15, Maximum = 95, TickFrequency = 5, SmallChange = 5, LargeChange = 10, IsSnapToTickEnabled = true };
        SpptValue = Note(Loc.TKey("X0011"));
        SpptSlider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, ToolTip = Loc.TKey("X0013"), Minimum = 15, Maximum = 95, TickFrequency = 5, SmallChange = 5, LargeChange = 10, IsSnapToTickEnabled = true };
        FpptValue = Note(Loc.TKey("X0011"));
        FpptSlider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, ToolTip = Loc.TKey("X0010"), Minimum = 15, Maximum = 120, TickFrequency = 1, SmallChange = 5, LargeChange = 10, IsSnapToTickEnabled = true };
        AmdWarn = Warning(6);
        VoltSection = new();
        BiosLine = new() { Text = "", TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed };
        RetryButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0007"), ToolTip = Loc.TKey("X0006"), Visibility = Visibility.Collapsed };
        RetryButton.Click += Retry_Click;
        ApplyButton = new() { Style = layout.Style("MiniButtonAccent"), Content = Loc.TKey("X0005"), ToolTip = Loc.TKey("X0004") };
        ApplyButton.Click += Apply_Click;
        ResetButton = new() { Style = layout.Style("MiniButtonDanger"), Content = Loc.TKey("X0003"), ToolTip = Loc.TKey("X0002") };
        ResetButton.Click += Reset_Click;
        _profiles = new UniformGrid { Columns = 3 };
        _voltages = new UniformGrid { Columns = 3, Margin = new Thickness(-2,10,-2,10) };
        _profiles.HorizontalAlignment = HorizontalAlignment.Stretch;
        _profiles.Margin = new Thickness(-2,3,-2,8);
        ApplyButton.Margin = new Thickness(0,0,7,0);
        ApplyButton.MinHeight = ResetButton.MinHeight = 34;
        ApplyButton.MinWidth = ResetButton.MinWidth = 48;
        ApplyButton.FontSize = ResetButton.FontSize = 14;
        BiosLine.Margin = new Thickness(0,13,0,0);
        void Limit(StackPanel host,string title,Slider slider,TextBlock value)
        {
            var name = Note(Loc.T(title));
            name.Margin = new Thickness(0,2,0,4);
            name.FontSize = 12;
            value.FontSize = 12;
            value.FontWeight = FontWeights.Bold;
            value.Margin = new Thickness(8,0,0,0);
            value.MinWidth = 42;
            value.TextAlignment = TextAlignment.Right;
            value.SetResourceReference(ForegroundProperty,"TxtBrush");
            host.Children.Add(name);
            var line = Pair(slider,value);
            line.MinHeight = 25;
            host.Children.Add(line);
        }
        Limit(Pl1Panel,"PL1 持续功耗",Pl1Slider,Pl1Value);
        Limit(Pl2Panel,"PL2 短时功耗",Pl2Slider,Pl2Value);
        Pl2Panel.Children.Add(Pl2Warn);
        IntelLimitsRow = Row((1,EcBlockUi.Shade(Well(Pl1Panel),Pl1Slider)),(1,EcBlockUi.Shade(Well(Pl2Panel),Pl2Slider)));
        FrameworkElement AmdLimit(string name,TextBlock value,Slider slider) =>
            EcBlockUi.Shade(Well(Column(Pair(Note(name),value),slider)),slider);
        AmdBlock.Children.Add(Row((1,AmdLimit("SPL",SplValue,SplSlider)),
            (1,AmdLimit("SPPT",SpptValue,SpptSlider)),(1,AmdLimit("FPPT",FpptValue,FpptSlider))));
        AmdBlock.Children.Add(AmdWarn);
        VoltSection.Children.Add(BiosLine);
        var range = Pair(Note(Loc.T("电压偏移范围")),Value($"{CpuVoltageLimit.Min} – {CpuVoltageLimit.Max} mV"));
        range.Margin = new Thickness(0,8,0,8);
        range.MinHeight = 34;
        VoltSection.Children.Add(range);
        VoltSection.Children.Add(_voltages);
        EditBlock.Children.Add(IntelLimitsRow);
        EditBlock.Children.Add(AmdBlock);
        EditBlock.Children.Add(VoltSection);
        EditBlock.Children.Add(Inline(RetryButton,ApplyButton,ResetButton));
        layout.Scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        layout.Scroll.Content = Column(_profiles,EcBlockUi.Shade(EditBlock,EditBlock),StateLine);
    }

    private static TextBlock Warning(double gap) => new()
    {
        TextWrapping = TextWrapping.Wrap, FontSize = 12, Visibility = Visibility.Collapsed,
        Margin = new Thickness(0,gap,0,0)
    };
}
