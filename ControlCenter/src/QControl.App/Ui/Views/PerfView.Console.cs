using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using static QControl.App.Ui.Views.ConsoleLayout;

namespace QControl.App.Ui.Views;

public partial class PerfView
{
    internal Border CpuStateBox = null!;
    internal TextBlock CpuState = null!;
    internal Border TsTag = null!;
    internal TextBlock TsTagText = null!;
    internal TextBlock PerfState = null!;
    internal TextBlock EcBlockNote = null!;
    internal Grid ModesHost = null!;
    internal TextBlock ModesNote = null!;
    internal StackPanel AutoHost = null!;
    internal StackPanel BrightBlock = null!;
    internal TextBlock BrightValue = null!;
    internal Slider BrightSlider = null!;
    internal StackPanel CpuEntry = null!;
    internal TextBlock CpuEntryLabel = null!;
    internal Controls.SwitchButton CpuCfgSwitch = null!;
    internal TextBlock CpuFollowLabel = null!;
    internal Controls.SwitchButton CpuFollowSwitch = null!;
    internal TextBlock CpuRisk = null!;
    internal DockPanel FollowPlanRow = null!;
    internal Controls.SwitchButton FollowPlanSwitch = null!;
    internal StackPanel PlansHost = null!;
    internal CpuTuningPanel CpuPanel = null!;
    internal Border OcStateBox = null!;
    internal TextBlock OcState = null!;
    internal Border OcNameBox = null!;
    internal TextBlock OcName = null!;
    internal StackPanel GfxBlock = null!;
    internal Grid GfxHost = null!;
    internal Border RebootRow = null!;
    internal Button RebootCancel = null!;
    internal TextBlock RebootText = null!;
    internal TextBlock OcCoreValue = null!;
    internal Slider OcCoreSlider = null!;
    internal TextBlock OcMemValue = null!;
    internal Slider OcMemSlider = null!;
    internal Button OcApplyButton = null!;
    internal Button OcResetButton = null!;
    internal TextBlock OcNow = null!;
    internal Controls.SwitchButton OcAutoSwitch = null!;
    internal StackPanel OcLive = null!;

    internal static ActResult SelectProfile(LocalApi api, int index)
    {
        var mode = Modes[index];
        var result = SwitchMode(api, mode.Number, api.PerfPlan(mode.Key) ?? "");
        return result.EcHit ? new ActResult(true, null, new() { ["message"] = PlanNote(result.Plan) })
                            : ActResult.Fail(result.Error ?? Loc.T("切换失败"));
    }

    private KvRow? _hotspot;
    private ColumnDefinition? _outputColumn;
    private FrameworkElement OffsetRow(string label,Slider slider,TextBlock value)
    {
        // 加减按钮只更新滑块的待应用值，继续使用原来的范围、权限和应用操作。
        Button Step(string caption,int direction)
        {
            var button = new Button { Style=(Style)FindResource("MiniButton"), Content=caption, Width=28, Height=28,
                FontSize=13, Padding=new Thickness(0),Margin=new Thickness(3,0,0,0) };
            button.SetBinding(IsEnabledProperty,new Binding(nameof(IsEnabled)) { Source=slider });
            button.Click += (_,_) => slider.Value = Math.Clamp(slider.Value + direction * slider.SmallChange,
                slider.Minimum,slider.Maximum);
            return button;
        }
        var controls = Inline(value,Note(" MHz"),Step("−",-1),Step("+",1));
        value.VerticalAlignment = VerticalAlignment.Center;
        value.MinWidth = 38;
        value.TextAlignment = TextAlignment.Right;
        controls.HorizontalAlignment = HorizontalAlignment.Right;
        slider.MaxWidth = 158;
        slider.MinHeight = 37;
        slider.Margin = new Thickness(0,0,9,0);
        var row = new DockPanel();
        DockPanel.SetDock(controls,Dock.Right);
        row.Children.Add(controls);
        row.Children.Add(Row((1.37,Note(Loc.T(label))),(1,slider)));
        return EcBlockUi.Shade(row,slider);
    }

    private void InitializeConsole(ConsoleLayout layout)
    {
        CpuStateBox = new() { Style = layout.Style("CardTag") };
        CpuState = Note(Loc.TKey("X0011"));
        TsTag = new() { Style = layout.Style("CardTagHot"), ToolTip = Loc.TKey("X0201"), Visibility = Visibility.Collapsed };
        TsTagText = Note("");
        TsTagText.SetResourceReference(TextBlock.ForegroundProperty, "HotBrush");
        PerfState = Note(Loc.TKey("X0011"));
        EcBlockNote = Note("");
        EcBlockNote.Visibility = Visibility.Collapsed;
        ModesHost = new();
        ModesNote = Note(Loc.TKey("X0199"));
        ModesNote.Visibility = Visibility.Collapsed;
        AutoHost = new() { Visibility = Visibility.Collapsed };
        BrightBlock = new() { Visibility = Visibility.Collapsed };
        BrightValue = Note(Loc.TKey("X0011"));
        BrightSlider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, ToolTip = Loc.TKey("X0197"), Minimum = 0, Maximum = 100, SmallChange = 1, LargeChange = 10 };
        CpuEntry = new() { Visibility = Visibility.Collapsed };
        CpuEntryLabel = Note(Loc.TKey("X0196"));
        CpuCfgSwitch = new() { Style = layout.Style("SwitchButton"), ToolTip = Loc.TKey("X0193") };
        CpuCfgSwitch.Click += CpuCfgSwitch_Click;
        CpuFollowSwitch = new() { Style = layout.Style("SwitchButton"), ToolTip = Loc.T("跟随系统模式：开启后切系统模式会同步切到对应的 CPU 配置（狂暴→配置 1、游戏→配置 2、办公→配置 3）；关闭则互不相干") };
        CpuFollowSwitch.Click += CpuFollowSwitch_Click;
        FollowPlanRow = new();
        FollowPlanSwitch = new() { Style = layout.Style("SwitchButton"), ToolTip = Loc.TKey("X0246") };
        FollowPlanSwitch.Click += FollowPlanSwitch_Click;
        PlansHost = new();
        OcStateBox = new() { Style = layout.Style("CardTag") };
        OcState = Note(Loc.TKey("X0011"));
        OcNameBox = new() { Style = layout.Style("CardTag"), Visibility = Visibility.Collapsed };
        OcName = Note("");
        GfxBlock = new();
        GfxHost = new();
        RebootRow = new() { Visibility = Visibility.Collapsed };
        RebootCancel = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0182"), ToolTip = Loc.TKey("X0181") };
        RebootText = Note("");
        OcCoreValue = Note("0");
        OcCoreSlider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, Minimum = -1000, Maximum = 1000, TickFrequency = 5, SmallChange = 5, LargeChange = 50, IsSnapToTickEnabled = true };
        OcMemValue = Note("0");
        OcMemSlider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, Minimum = -1000, Maximum = 3000, TickFrequency = 10, SmallChange = 10, LargeChange = 100, IsSnapToTickEnabled = true };
        OcApplyButton = new() { Style = layout.Style("MiniButtonAccent"), Content = Loc.TKey("X0005") };
        OcApplyButton.Click += OcApply_Click;
        OcResetButton = new() { Style = layout.Style("MiniButtonDanger"), Content = Loc.TKey("X0003"), ToolTip = Loc.TKey("X0177") };
        OcResetButton.Click += OcReset_Click;
        OcNow = Note(Loc.TKey("X0011"));
        OcAutoSwitch = new() { Style = layout.Style("SwitchButton"), ToolTip = Loc.TKey("X0176") };
        OcAutoSwitch.Click += OcAuto_Click;
        OcLive = new() { Visibility = Visibility.Collapsed };
        CpuPanel = new CpuTuningPanel();
        CpuStateBox.Child = CpuState;
        TsTag.Child = TsTagText;
        OcNameBox.Child = OcName;
        OcStateBox.Child = OcState;
        ModesHost.Margin = new Thickness(0,10,0,10);
        AutoHost.MinHeight = BrightBlock.MinHeight = 34;
        PerfState.SetResourceReference(TextBlock.ForegroundProperty,"AccBrush");
        for (var i=0;i<3;i++) ModesHost.ColumnDefinitions.Add(new ColumnDefinition());
        BrightBlock.Children.Add(Row((1,Note(Loc.T("屏幕亮度"))),(1.85,BrightSlider),(.9,BrightValue)));
        AutoHost.Margin = new Thickness(0,0,6,0);
        BrightBlock.Margin = new Thickness(18,0,0,0);
        var mode = layout.Section(Loc.T("系统性能模式"),Icons.Perf,PerfState,EcBlockNote,
            ModesHost,ModesNote,Row((1,AutoHost),(1,EcBlockUi.Shade(BrightBlock,BrightSlider))));
        RebootRow.Child = Pair(RebootText,RebootCancel);
        GfxBlock.Children.Add(GfxHost);
        GfxBlock.Children.Add(RebootRow);
        var output = layout.Section(Loc.T("显卡输出"),Icons.Gpu,null,GfxBlock);
        EcBlockUi.ShadeCard(output,GfxBlock);
        output.SetBinding(VisibilityProperty,new Binding("Visibility") { Source = GfxBlock });
        FollowPlanSwitch.Margin = new Thickness(8,0,0,0);
        FollowPlanRow.Children.Add(Inline(Note(Loc.T("跟随性能模式")),FollowPlanSwitch));
        PlansHost.Margin = new Thickness(0,9,0,5);
        var plans = layout.Section(Loc.T("Windows 电源计划"),Icons.Power,FollowPlanRow,PlansHost);
        // 「跟随系统模式」与总开关并排放在卡头（与「CPU 配置」同一行），避免挤进调校区。
        CpuFollowLabel = Note(Loc.T("跟随系统模式"));
        CpuFollowLabel.Margin = new Thickness(14,0,0,0);
        CpuFollowSwitch.Margin = new Thickness(6,0,0,0);
        CpuEntry.Children.Add(Inline(CpuEntryLabel,CpuCfgSwitch,CpuFollowLabel,CpuFollowSwitch));
        CpuPanel.IsEnabled = false;
        var risk = Note(Loc.T("功耗与电压调整有风险：PL1/PL2 设得过高或欠压过多可能导致死机、重启或数据丢失。滑块上限是寄存器允许值，不等于本机能长期稳定 —— 小步试探，异常立刻复位，风险自担。"));
        risk.SetResourceReference(TextBlock.ForegroundProperty,"WarnBrush");
        CpuRisk = risk;
        CpuState.Margin = TsTagText.Margin = new Thickness(0);
        CpuState.FontSize = TsTagText.FontSize = 12;
        var cpu = layout.Section(Loc.T("CPU 功耗与电压"),Icons.Cpu,
            Inline(CpuStateBox,TsTag,CpuEntry),EcBlockUi.Shade(Column(CpuPanel,CpuRisk),CpuPanel));
        EcBlockUi.ShadeCard(cpu,CpuEntry);

        // 读数直接更新新版单元格。未提供的指标整格折叠。
        var snapshot = new UniformGrid { Columns = 3, Margin = new Thickness(0,0,0,6) };
        KvRow Reading(string label,string accent)
        {
            var value = Note("");
            value.Margin = new Thickness(0,0,0,8);
            value.FontWeight = FontWeights.Bold;
            value.FontSize = 15;
            value.SetResourceReference(TextBlock.ForegroundProperty,accent);
            var caption = Note(Loc.T(label));
            caption.FontSize = 12;
            caption.Margin = new Thickness(0,9,0,4);
            var cell = new Border { Child = Column(caption,value), Padding = new Thickness(10,0,10,0),
                MinHeight=59,Margin = new Thickness(.5) };
            cell.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
            cell.SetResourceReference(BackgroundProperty,"Panel2Brush");
            snapshot.Children.Add(cell);
            return new KvRow { Root = cell, Value = value };
        }
        _ocRows["temp"] = Reading("核心温度","ConsoleRose");
        _hotspot = Reading("热点温度","WarnBrush");
        _ocRows["power"] = Reading("实时功耗","Ok2Brush");
        _ocRows["clock"] = Reading("核心频率","TxtBrush");
        _ocRows["mem"] = Reading("显存频率","TxtBrush");
        _ocRows["ps"] = Reading("电源状态","TxtBrush");
        var pcie = Value();
        var link = new Border { Child = Pair(Note(Loc.T("PCIe 链路")),pcie), Padding = new Thickness(10,4,10,4) };
        link.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
        link.SetResourceReference(Border.BackgroundProperty,"Panel2Brush");
        // 在缺少显存频率或电源状态时重排读数，避免最后一行只剩一个格子。
        snapshot.IsVisibleChanged += (_,_) => FitSnapshot();
        foreach (FrameworkElement cell in snapshot.Children)
            cell.IsVisibleChanged += (_,_) => FitSnapshot();
        void FitSnapshot()
        {
            int count = snapshot.Children.Cast<UIElement>().Count(c => c.Visibility == Visibility.Visible);
            snapshot.Columns = count == 4 ? 2 : Math.Clamp(count,1,3);
        }
        snapshot.Margin = new Thickness(0);
        _ocRows["pcie"] = new KvRow { Root = link, Value = pcie };
        OcLive.Children.Add(snapshot);
        OcLive.Children.Add(link);
        UpdateOcLive();
        var disclaimer = Note(Loc.TKey("X0180"));
        disclaimer.SetResourceReference(TextBlock.ForegroundProperty,"WarnBrush");
        OcState.Margin = OcName.Margin = new Thickness(0);
        OcState.FontSize = OcName.FontSize = 12;
        OcApplyButton.Margin = new Thickness(0,0,7,0);
        var actions = Inline(OcApplyButton,OcResetButton);
        foreach (var action in new[] { OcApplyButton,OcResetButton })
        {
            action.Height = 34;
            action.FontSize = 14;
            action.MinWidth = 48;
        }
        OcNow.Margin = new Thickness(0,5,0,6);
        var automatic = Pair(Column(Value(Loc.TKey("X0175")),Note(Loc.T("仅在偏移值通过验证后启用。"))),OcAutoSwitch);
        automatic.Margin = new Thickness(0,8,0,0);
        automatic.MinHeight = 53;
        OcNow.MinHeight = 23;
        OcNow.TextAlignment = TextAlignment.Right;
        var oc = layout.Section(Loc.T("显卡超频与实时状态"),Icons.Oc,Inline(OcStateBox,OcNameBox),
            OcLive,OffsetRow("核心偏移",OcCoreSlider,OcCoreValue),OffsetRow("显存偏移",OcMemSlider,OcMemValue),
            OcNow,EcBlockUi.Shade(Column(actions,automatic),OcAutoSwitch),disclaimer);
        CpuPanel.Margin = new Thickness(0,8,0,6);
        OcLive.Margin = new Thickness(0,8,0,8);
        OcCoreValue.FontWeight = OcMemValue.FontWeight = FontWeights.SemiBold;
        OcCoreValue.SetResourceReference(ForegroundProperty,"TxtBrush");
        OcMemValue.SetResourceReference(ForegroundProperty,"TxtBrush");
        var trusted = _api.MachineTrusted;
        var top = Row((1.28,Ec(mode,trusted)),(1,Ec(output,trusted)));
        _outputColumn = top.ColumnDefinitions[1];
        layout.Mount(Column(top,Row((1,cpu),(1,oc)),plans));
    }
}
