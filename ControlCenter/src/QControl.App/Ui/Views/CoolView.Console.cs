using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;
using QControl.App.Http.Contract;
using static QControl.App.Ui.Views.ConsoleLayout;

namespace QControl.App.Ui.Views;

public partial class CoolView
{
    internal StackPanel CurveGate = null!;
    internal Controls.SwitchButton CurveSwitch = null!;
    internal Border HurricaneBox = null!;
    internal TextBlock HurricaneTag = null!;
    internal TextBlock FanModeTag = null!;
    internal StackPanel LeftBlock = null!;
    internal StackPanel FansHost = null!;
    internal StackPanel PchBlock = null!;
    internal TextBlock PchText = null!;
    internal TextBlock HeatText = null!;
    private UIElement? _heatRow;
    internal TextBlock GuardText = null!;
    internal ContentControl LockPanel = null!;
    internal Controls.SwitchButton ManualSwitch = null!;
    internal StackPanel FanSliders = null!;
    internal TextBlock Fan1Value = null!;
    internal Slider Fan1Slider = null!;
    internal TextBlock Fan2Value = null!;
    internal Slider Fan2Slider = null!;
    internal DockPanel Fan3Row = null!;
    internal TextBlock Fan3Value = null!;
    internal Slider Fan3Slider = null!;
    internal Button FanApplyButton = null!;
    internal Button FanMaxButton = null!;
    internal Button FanMinButton = null!;
    internal TextBlock CoolNote = null!;
    internal TextBlock EcBlockNote = null!;
    internal DockPanel CurveBlock = null!;
    internal Controls.SwitchButton FixSwitch = null!;
    internal Border BindModeBox = null!;
    internal TextBlock BindModeTag = null!;
    internal Border CurveStateBox = null!;
    internal TextBlock CurveStateTag = null!;
    internal TextBlock CurveOffNote = null!;
    internal Button CurveResetButton = null!;
    internal Grid CurveToolsRow = null!;
    internal Controls.CardButton SrcCpu = null!;
    internal Controls.CardButton SrcGpu = null!;
    internal Controls.CardButton SrcSys = null!;
    internal Button BindAllButton = null!;
    internal StackPanel SlotsHost = null!;
    internal Border AlarmBar = null!;
    internal TextBlock AlarmText = null!;
    internal WrapPanel PointsHost = null!;
    internal Controls.CurveEditor Editor = null!;

    private DockPanel _pointActions = null!;
    private SysView _policyView = null!;
    private Grid? _coolColumns;
    private Rotor[]? _rotors;
    private TextBlock? _fanCount, _curveLabel;

    private void SizeCurveColumns()
    {
        if (_coolColumns == null) return;
        var show = CurveBlock.Visibility == Visibility.Visible;
        var compact = _coolColumns.ActualWidth < 980;
        _coolColumns.ColumnDefinitions[1].Width = new GridLength(!show ? 0 : compact ? 1.82 : 2.025,GridUnitType.Star);
        _coolColumns.ColumnDefinitions[2].Width = new GridLength(!show ? 0 : compact ? 1.06 : 1.135,GridUnitType.Star);
        for (int i=1;i<3;i++)
            _coolColumns.Children[i].Visibility = CurveBlock.Visibility;
    }

    private void RenderRotors()
    {
        if (_rotors is null) return;
        var ec = _status?.Ec;
        if (_fanCount != null)
            _fanCount.Text = _status?.Device?.Caps?.FanCount switch
            {
                2 => Loc.T("双风扇"), 3 => Loc.T("三风扇"), _ => ""
            };
        var duty = AppliedDuties(_fan);
        var scale = _status?.FanRpmScale ?? 5000;
        // 占空比优先取 EC RAM 直读的实际值（GFA，固件自动调速时也在维护）；
        // 机型档案没声明偏移 / 这一拍没读到时，回落曲线引擎的 applied_duty（仅软件曲线开着时有值）。
        _rotors[0].Display(ec?.Fan1Rpm,ec?.CpuTemp,ec?.Fan1Duty ?? duty.Cpu,scale);
        _rotors[1].Display(ec?.Fan2Rpm,ec?.GpuTemp,ec?.Fan2Duty ?? duty.Gpu,scale);
        // 第三路占用两组之间的弹性留白，画布和档案不跟着增高。
        FansHost.Margin = _hasFan3 ? new Thickness(0,6,0,3) : new Thickness(0,18,0,12);
        LockPanel.Margin = _hasFan3 ? new Thickness(0,5,0,3) : new Thickness(0,18,0,14);
        PchBlock.Margin = new Thickness(0,14,0,0);
        _rotors[2].Visibility = _hasFan3 ? Visibility.Visible : Visibility.Collapsed;
        if (_hasFan3) _rotors[2].Display(LongOf(ec?.Fan3Rpm),_fan?.SysTempTrusted == false ? null : _fan?.TempSys,duty.Sys,scale);
    }

    internal static long? SpeedPercent(long? rpm,int scale) =>
        rpm is >= 0 ? (long)Math.Min(100,Math.Round(rpm.Value*100d/Math.Clamp(scale,3000,9000))) : null;

    internal static (long? Cpu, long? Gpu, long? Sys) AppliedDuties(FanCurveStateDto? state)
    {
        // 只有自定义风扇开着时 applied_duty_* 才是当前占空比（曲线引擎自己写的）。
        // 关着时由固件调速 —— 现在能从 EC RAM 直读固件实际执行的占空（GFA，机型档案
        // 声明 ec.ecram_read 偏移的机型），调用方优先用它；这里返回的值只作"EC 没报"时的回落。
        static long? Valid(long? value) => value is >= 0 and <= 100 ? value : null;
        return state is not { Enabled: true } or { Mode: "manual" } or { EcHurricane: true } ? (null,null,null) :
            (Valid(state.AppliedDutyCpu),Valid(state.AppliedDutyGpu),Valid(state.AppliedDutySys));
    }

    // 与 HTML 的 SVG 共用 84×84 坐标系，圆弧从正上方顺时针表示实际占空比。
    internal sealed class FanWheel : Control
    {
        private static readonly Geometry Blade = Geometry.Parse("M-3 -8 Q-13 -18 -5 -28 L5 -28 Q-3 -20 1 -8 Z");
        private readonly RotateTransform _spin = new();
        private AnimationClock? _clock;
        private long? _duty;
        private long _rpm;

        private bool _visible;

        internal FanWheel()
        {
            ObserveVisibility(this,active =>
            {
                _visible = active;
                UpdateMotion();
            });
        }

        internal void Display(long? rpm,long? duty)
        {
            if (_rpm != (rpm ?? 0))
            {
                _rpm = rpm ?? 0;
                UpdateMotion();
            }
            if (_duty == duty) return;
            _duty = duty;
            InvalidateVisual();
        }

        private void StopMotion()
        {
            if (_clock == null) return;
            _spin.BeginAnimation(RotateTransform.AngleProperty,null);
            _clock = null;
        }

        private void UpdateMotion()
        {
            if (_rpm <= 0 || !_visible)
            {
                StopMotion();
                return;
            }
            if (_clock == null)
            {
                var animation = UiMotion.At(new DoubleAnimation(0,360,TimeSpan.FromSeconds(1))
                    { RepeatBehavior = RepeatBehavior.Forever },60);
                _clock = animation.CreateClock();
                _spin.ApplyAnimationClock(RotateTransform.AngleProperty,_clock);
            }
            // 十二片叶片按实际转速比例降速展示，避免屏幕采样导致视觉倒转。
            _clock.Controller!.SpeedRatio = Math.Clamp(_rpm / 5000d,.22,1.1);
        }

        protected override void OnRender(DrawingContext dc)
        {
            var scale = Math.Min(ActualWidth,ActualHeight)/84;
            dc.PushTransform(new TranslateTransform(ActualWidth/2,ActualHeight/2));
            dc.PushTransform(new ScaleTransform(scale,scale));
            var origin = new Point();
            if (_duty.HasValue)
            {
                dc.DrawEllipse(null,new Pen(Background,6),origin,37,37);
                if (_duty > 0)
                    dc.DrawGeometry(Foreground,null,DutyBand(_duty.Value));
            }
            dc.PushOpacity(.55);
            dc.PushTransform(_spin);
            for (int i=0;i<12;i++)
            {
                dc.PushTransform(new RotateTransform(30*i));
                dc.DrawGeometry(Foreground,null,Blade);
                dc.Pop();
            }
            dc.Pop();
            dc.Pop();
            dc.DrawEllipse(Foreground,null,new Point(),6,6);
            dc.Pop();
            dc.Pop();
        }
    }

    // 用内外两条同心弧围出已用部分。端点沿半径切齐，只有 100% 才闭合整圈。
    private static Geometry DutyBand(long duty)
    {
        var geometry = new StreamGeometry { FillRule = FillRule.EvenOdd };
        using (var path = geometry.Open())
        {
            static Point At(double radius,double percent)
            {
                double angle = percent * Math.Tau / 100;
                return new Point(radius * Math.Sin(angle), -radius * Math.Cos(angle));
            }
            path.BeginFigure(At(40,0),true,true);
            for (int i = 1; i <= duty; i++) path.LineTo(At(40,i),false,false);
            for (int i = (int)duty; i >= 0; i--) path.LineTo(At(34,i),false,false);
        }
        geometry.Freeze();
        return geometry;
    }

    private sealed class Rotor : Border
    {
        private readonly TextBlock _speed = Note(""), _duty = Note(""), _temperature = Note("");
        private readonly FanWheel _wheel = new() { Width=66,Height=66,Margin=new Thickness(0,0,11,0) };

        internal Rotor(string name,string accent)
        {
            Padding = new Thickness(10,9,10,9);
            BorderThickness = new Thickness(1);
            SetResourceReference(CornerRadiusProperty,"ControlRadius");
            SetResourceReference(BorderBrushProperty,"LineBrush");
            Margin = new Thickness(0,4,0,4);
            SetResourceReference(BackgroundProperty,"Panel2Brush");
            _wheel.SetResourceReference(Control.ForegroundProperty,accent);
            _wheel.SetResourceReference(Control.BackgroundProperty,"ConsoleTrack");
            SizeChanged += (_,e) =>
            {
                if (!e.WidthChanged) return;
                var compact = e.NewSize.Width < 210;
                _wheel.Width = _wheel.Height = Math.Clamp((Window.GetWindow(this)?.ActualWidth ?? 1320)*.05,52,85);
                _speed.FontSize = compact ? 18 : 22;
                Padding = compact ? new Thickness(7) : new Thickness(10,9,10,9);
            };
            var title = Note(name + " " + Loc.T("风扇"));
            title.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
            _speed.SetResourceReference(TextBlock.ForegroundProperty, name switch
            {
                "CPU" => "CpuFanTextBrush", "GPU" => "GpuFanTextBrush", _ => "TxtBrush"
            });
            title.FontWeight = FontWeights.Bold;
            _speed.FontSize = 22;
            _speed.FontWeight = FontWeights.Bold;
            _temperature.SetResourceReference(TextBlock.ForegroundProperty,accent);
            _temperature.FontWeight = FontWeights.Bold;
            _temperature.HorizontalAlignment = HorizontalAlignment.Right;
            var unit = Note("RPM");
            unit.FontSize = 12;
            unit.Margin = new Thickness(4,4,0,0);
            unit.SetBinding(VisibilityProperty,new Binding(nameof(Visibility)) { Source=_speed });
            var readings = new Viewbox { Child = Column(Inline(_speed,unit),_duty), StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,VerticalAlignment = VerticalAlignment.Center };
            Child = Column(Row((1,title),(1,_temperature)),new DockPanel { Children = { _wheel,readings } });
        }

        internal void Display(long? rpm,double? temp,long? duty,int scale)
        {
            _speed.Text = rpm?.ToString();
            _speed.Visibility = rpm.HasValue ? Visibility.Visible : Visibility.Collapsed;
            _temperature.Text = temp.HasValue ? $"{temp:F0} °C" : "";
            var percent = duty ?? SpeedPercent(rpm,scale);
            _wheel.Display(rpm,percent);
            _duty.Visibility = duty.HasValue ? Visibility.Visible : Visibility.Collapsed;
            if (duty.HasValue) _duty.Text = Loc.T("占空比") + $"  {duty}%";

        }
    }
    internal void UpdatePolicy(StatusDto? status) => _policyView?.UpdateProtection(status, _fan);
    private void InitializeConsole(ConsoleLayout layout)
    {
        CreateControls(layout);
        var gate = BuildGateBar(layout);
        var fan = BuildFanSection(layout);
        var editor = BuildEditorSection(layout);
        var slots = BuildSlotsSection(layout);
        _policyView = new SysView(_api,CurveResetButton);
        var right = new DockPanel();
        DockPanel.SetDock(_policyView,Dock.Bottom);
        right.Children.Add(_policyView);
        right.Children.Add(slots);
        var columns = _coolColumns = Row((1,fan),(2.025,editor),(1.135,right));
        // 窄窗口为两列曲线输入保留足够宽度。
        columns.SizeChanged += (_,e) =>
        {
            SizeCurveColumns();
        };
        layout.Mount(Ec(Column(gate,EcBlockNote,CoolNote,columns),_api.MachineTrusted));
    }

    private void CreateControls(ConsoleLayout layout)
    {
        CurveGate = new() { Orientation = Orientation.Horizontal };
        CurveSwitch = new() { Style = layout.Style("SwitchButton"), ToolTip = Loc.TKey("X0135") };
        CurveSwitch.Click += CurveSwitch_Click;
        HurricaneBox = new() { Style = layout.Style("CardTag"), Visibility = Visibility.Collapsed };
        HurricaneTag = Note(Loc.TKey("X0134"));
        FanModeTag = Note(Loc.TKey("X0011"));
        LeftBlock = new();
        FansHost = new() { Orientation = Orientation.Horizontal };
        PchBlock = new() { Orientation = Orientation.Horizontal, Visibility = Visibility.Collapsed };
        PchText = Note(Loc.TKey("X0011"));
        HeatText = Note(Loc.TKey("X0011"));
        GuardText = Note(Loc.TKey("X0011"));
        LockPanel = new();
        ManualSwitch = new() { Style = layout.Style("SwitchButton") };
        ManualSwitch.Click += Manual_Click;
        FanSliders = new();
        Fan1Value = Note("30");
        Fan1Slider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, Minimum = 30, Maximum = 100, TickFrequency = 5, SmallChange = 5, LargeChange = 10, IsSnapToTickEnabled = true, Value = 30 };
        Fan1Slider.ValueChanged += FanSlider_Changed;
        Fan2Value = Note("30");
        Fan2Slider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, Minimum = 30, Maximum = 100, TickFrequency = 5, SmallChange = 5, LargeChange = 10, IsSnapToTickEnabled = true, Value = 30 };
        Fan2Slider.ValueChanged += FanSlider_Changed;
        Fan3Row = new() { Visibility = Visibility.Collapsed };
        Fan3Value = Note("30");
        Fan3Slider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, Minimum = 30, Maximum = 100, TickFrequency = 5, SmallChange = 5, LargeChange = 10, IsSnapToTickEnabled = true, Value = 30 };
        Fan3Slider.ValueChanged += FanSlider_Changed;
        FanApplyButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0130") };
        FanApplyButton.Click += FanApply_Click;
        FanMaxButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0129") };
        FanMaxButton.Click += FanMax_Click;
        FanMinButton = new() { Style = layout.Style("MiniButton"), Content = Loc.T("最小转速") };
        FanMinButton.Click += FanMin_Click;
        CoolNote = Note("");
        CoolNote.Visibility = Visibility.Collapsed;
        EcBlockNote = Note("");
        EcBlockNote.Visibility = Visibility.Collapsed;
        CurveBlock = new();
        FixSwitch = new() { Style = layout.Style("SwitchButton"), ToolTip = Loc.TKey("X0127") };
        FixSwitch.Click += Fix_Click;
        BindModeBox = new() { Style = layout.Style("CardTag") };
        BindModeTag = Note(Loc.TKey("X0126"));
        CurveStateBox = new() { Style = layout.Style("CardTag") };
        CurveStateTag = Note(Loc.TKey("X0011"));
        CurveOffNote = Note(Loc.TKey("X0125"));
        CurveOffNote.Visibility = Visibility.Collapsed;
        CurveResetButton = new() { Style = layout.Style("MiniButtonDanger"), Content = Loc.T("恢复风扇出厂"), ToolTip = Loc.TKey("X0123") };
        CurveResetButton.Click += CurveReset_Click;
        CurveToolsRow = new();
        SrcCpu = new() { Style = layout.Style("MiniCard"), Content = Loc.TKey("X0120"), ToolTip = Loc.TKey("X0119") };
        SrcCpu.Click += Kind_Click;
        SrcGpu = new() { Style = layout.Style("MiniCard"), Content = Loc.TKey("X0118"), ToolTip = Loc.TKey("X0117") };
        SrcGpu.Click += Kind_Click;
        SrcSys = new() { Style = layout.Style("MiniCard"), Content = Loc.TKey("X0116"), ToolTip = Loc.TKey("X0115"), Visibility = Visibility.Collapsed };
        SrcSys.Click += Kind_Click;
        BindAllButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0113"), ToolTip = Loc.TKey("X0112") };
        BindAllButton.Click += BindAll_Click;
        SlotsHost = new();
        AlarmBar = new() { Visibility = Visibility.Collapsed };
        AlarmText = Note("");
        PointsHost = new();
        _pointActions = new DockPanel { Margin = new Thickness(0,7,0,0) };
        PointsHost.SizeChanged += (_,_) =>
        {
            var width = Math.Floor(PointsHost.ActualWidth/2);
            if (width > 0 && PointsHost.ItemWidth != width) PointsHost.ItemWidth = width;
        };
        Editor = new();
    }

    private Border BuildGateBar(ConsoleLayout layout)
    {
        CurveGate.Children.Add(Value(Loc.T("自定义风扇")));
        CurveGate.Children.Add(CurveSwitch);
        HurricaneBox.Child = HurricaneTag;
        var icon = UiKit.Icon(Icons.Fan,19);
        icon.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"AccBrush");
        CurveGate.Children.Insert(0,icon);
        CurveSwitch.Margin = new Thickness(6,0,8,0);
        FanModeTag.Margin = new Thickness(6,2,6,2);
        FanModeTag.SetResourceReference(ForegroundProperty,"AccBrush");
        var mode = new Border { Child=FanModeTag,VerticalAlignment=VerticalAlignment.Center };
        mode.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
        mode.SetResourceReference(Border.BackgroundProperty,"Panel2Brush");
        _fanCount = Value();
        _fanCount.VerticalAlignment = VerticalAlignment.Center;
        _fanCount.SetResourceReference(ForegroundProperty,"AccBrush");
        CurveOffNote.VerticalAlignment = VerticalAlignment.Center;
        CurveOffNote.TextAlignment = TextAlignment.Center;
        var gateRow = new DockPanel { MinHeight=31 };
        DockPanel.SetDock(_fanCount,Dock.Right);
        gateRow.Children.Add(_fanCount);
        gateRow.Children.Add(Inline(CurveGate,mode,HurricaneBox));
        gateRow.Children.Add(CurveOffNote);
        gateRow.Margin = CardPadding;
        var gate = new Border { Child = EcBlockUi.Shade(gateRow,CurveGate,fullCard:true), Style = layout.Style("ConsolePanel"),
            BorderThickness = new Thickness(1), Margin = CardMargin };
        return gate;
    }

    private Border BuildFanSection(ConsoleLayout layout)
    {
        _rotors = [new Rotor("CPU","CpuMeterBrush"),new Rotor("GPU","GpuMeterBrush"),new Rotor("SYS","OkBrush")];
        FansHost.Orientation = Orientation.Vertical;
        foreach (var rotor in _rotors) FansHost.Children.Add(rotor);
        RenderRotors();
        PchBlock.Orientation = Orientation.Vertical;
        PchText.FontWeight = FontWeights.Bold;
        PchText.SetResourceReference(ForegroundProperty,"TxtBrush");
        PchBlock.Children.Add(Pair(Note(Loc.T("PCH 温度")),PchText));
        // 散热器温度：EC RAM 直读（机型档案声明 ec.ecram_read 偏移才有），读不到整行隐藏
        var heatLabel = Note(Loc.T("散热器温度"));
        _heatRow = Pair(heatLabel,HeatText);
        HeatText.FontWeight = FontWeights.Bold;
        HeatText.SetResourceReference(ForegroundProperty,"TxtBrush");
        PchBlock.Children.Add(_heatRow);
        FanSliders.Margin = new Thickness(0,0,0,1);
        LeftBlock.Children.Add(FansHost);
        Grid Speed(string name,Slider slider,TextBlock value)
        {
            var label = Note(name+" "+Loc.T("目标"));
            label.FontSize = 12;
            var target = Inline(value,Note("%"));
            target.HorizontalAlignment = HorizontalAlignment.Right;
            slider.Margin = new Thickness(0,0,5,0);
            var line = Row((1,label),(2.13,slider),(.75,target));
            line.ColumnDefinitions[0].MinWidth = Loc.IsEnglish ? 71 : 59;
            line.ColumnDefinitions[2].MinWidth = 39;
            line.MinHeight = 34;
            return line;
        }
        FanSliders.Children.Add(Speed("CPU",Fan1Slider,Fan1Value));
        FanSliders.Children.Add(Speed("GPU",Fan2Slider,Fan2Value));
        Fan3Row.Children.Add(Speed("SYS",Fan3Slider,Fan3Value));
        FanSliders.Children.Add(Fan3Row);
        var actions = Loc.IsEnglish
            ? Column(FanApplyButton,Row((1,FanMaxButton),(1,FanMinButton)))
            : (FrameworkElement)Row((.8,FanApplyButton),(1.25,FanMaxButton),(1.25,FanMinButton));
        FanApplyButton.Content = Loc.T("应用");
        FanMinButton.Content = Loc.T("最小转速");
        foreach (var button in new[] { FanApplyButton, FanMaxButton, FanMinButton })
        {
            button.FontSize = 12;
            button.Height = ActionHeight;
            button.Padding = new Thickness(1,0,1,0);
            button.Margin = new Thickness(3,2,3,2);
        }
        LockPanel.Content = Column(EcBlockUi.Shade(Column(Pair(Note(Loc.T("手动控制")),ManualSwitch),FanSliders),ManualSwitch),actions);
        actions.Margin = new Thickness(-3,10,-3,0);
        var fan = layout.Section(Loc.T("风扇控制"),Icons.Fan,null,LeftBlock,EcBlockUi.Shade(LockPanel,LockPanel),PchBlock,GuardText);
        return fan;
    }

    private Border BuildEditorSection(ConsoleLayout layout)
    {
        BindModeBox.Child = BindModeTag;
        CurveStateBox.Child = CurveStateTag;
        AlarmBar.Child = AlarmText;
        Editor.Height = 284;
        CurveToolsRow.Margin = new Thickness(0,8,0,0);
        foreach (var tab in new[] { SrcCpu,SrcGpu,SrcSys })
        {
            tab.Content = tab == SrcCpu ? "CPU" : tab == SrcGpu ? "GPU" : "SYS";
            tab.HorizontalContentAlignment = HorizontalAlignment.Center;
            tab.MinWidth = 42;
            tab.Height = 28;
            tab.FontSize = 12;
            tab.Padding = new Thickness(8,3,8,3);
        }
        SlotsHost.Margin = new Thickness(0,9,0,0);
        PointsHost.ItemHeight = 38;
        BindAllButton.HorizontalAlignment = HorizontalAlignment.Left;
        PointsHost.Margin = new Thickness(0,5,0,8);
        CurveOffNote.Margin = new Thickness(10,0,0,0);
        CurveOffNote.FontSize = 12;
        FixSwitch.Margin = new Thickness(6,0,0,0);
        var source = Inline(Note(Loc.T("固定曲线")),FixSwitch);
        BindModeBox.Margin = new Thickness(7,0,0,0);
        var controls = new DockPanel { Children = { source,BindModeBox }, LastChildFill=false, MinHeight=31 };
        controls.Margin = new Thickness(0,6,0,6);
        BindModeTag.Margin = CurveStateTag.Margin = new Thickness(0);
        BindModeBox.VerticalAlignment = VerticalAlignment.Center;
        BindAllButton.Height = ActionHeight;
        BindAllButton.FontSize = 12;
        BindAllButton.Padding = CurveResetButton.Padding = new Thickness(8,0,8,0);
        CurveBlock.Children.Add(Column(controls,AlarmBar,Editor,_pointActions,PointsHost,BindAllButton));
        _pointActions.SetBinding(IsEnabledProperty,new Binding("IsEnabled") { Source=PointsHost });
        _curveLabel = Value();
        _curveLabel.SetResourceReference(ForegroundProperty,"AccBrush");
        var editTools = Inline(_curveLabel);
        BindAllButton.HorizontalAlignment = CurveResetButton.HorizontalAlignment = HorizontalAlignment.Left;
        CurveResetButton.Margin = new Thickness(0,6,0,0);
        CurveResetButton.Height = ActionHeight;
        CurveResetButton.FontSize = 12;
        var editor = layout.Section(Loc.T("曲线编辑器"),Icons.Curve,editTools,CurveBlock);
        EcBlockUi.ShadeCard(editor,Editor);
        editTools.SetBinding(IsEnabledProperty,new Binding(nameof(IsEnabled)) { Source = CurveBlock });
        return editor;
    }

    private Border BuildSlotsSection(ConsoleLayout layout)
    {
        CurveToolsRow.Children.Add(Inline(SrcCpu,SrcGpu,SrcSys));
        var slots = layout.Section(Loc.T("曲线档案"),Icons.Curve,null,CurveToolsRow,SlotsHost);
        EcBlockUi.ShadeCard(slots,SlotsHost);
        slots.MinHeight = 355;
        slots.SetBinding(VisibilityProperty,new Binding("Visibility") { Source = CurveBlock });
        slots.SetBinding(IsEnabledProperty,new Binding("IsEnabled") { Source = CurveBlock });
        return slots;
    }
}
