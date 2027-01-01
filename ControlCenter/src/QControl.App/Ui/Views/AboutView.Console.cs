using System.Windows;
using System.Windows.Controls;
using QControl.App.Http.Contract;
using static QControl.App.Ui.Views.ConsoleLayout;

namespace QControl.App.Ui.Views;

public partial class AboutView
{
    internal ScrollViewer Scroll = null!;
    internal Border UpdateRow = null!;
    internal Button UpdateButton = null!;
    internal Button UpdateAltButton = null!;
    internal System.Windows.Shapes.Ellipse UpdateDot = null!;
    internal TextBlock VerValue = null!;
    internal TextBlock UpdateTitle = null!;
    internal TextBlock UpdateDesc = null!;
    internal Button GithubButton = null!;
    internal Button GiteeButton = null!;
    internal Button BiliButton = null!;
    internal TextBlock RuntimeTag = null!;
    internal StackPanel InfoKv = null!;
    internal Border AdoptTagBox = null!;
    internal TextBlock AdoptTag = null!;
    internal TextBlock AdoptDesc = null!;
    internal Button AdoptStopButton = null!;
    internal Button AdoptRestartButton = null!;
    internal Button AdoptEnableButton = null!;
    internal Button AdoptSaveButton = null!;
    internal Button AdoptReadonlyButton = null!;
    internal Button AdoptCopyButton = null!;
    internal Button AdoptSubmitButton = null!;
    internal Button AdoptLocateButton = null!;
    internal TextBlock AdoptState = null!;
    internal TextBlock AdoptHint = null!;
    internal StackPanel AdoptProgressBox = null!;
    internal Grid AdoptSegGrid = null!;
    internal Border AdoptSeg1 = null!;
    internal Border AdoptSeg2 = null!;
    internal Border AdoptSeg3 = null!;
    internal Border AdoptSeg4 = null!;
    internal TextBlock AdoptProgressText = null!;
    internal Button AdoptVendorButton = null!;
    internal TextBlock AdoptPrivacy = null!;
    internal Border GuardTagBox = null!;
    internal TextBlock GuardTag = null!;
    internal Button GuardAckButton = null!;
    internal StackPanel GuardKv = null!;
    internal Border LogTagBox = null!;
    internal TextBlock LogTag = null!;
    internal Controls.SwitchButton LogSwitch = null!;
    internal TextBlock LogSwitchHint = null!;
    internal Button OpenButton = null!;
    internal TextBlock LogPath = null!;
    internal Border CrashRow = null!;
    internal Button CrashOpenButton = null!;
    internal TextBlock CrashPath = null!;
    internal Border CapBox = null!;
    internal Button CapButton = null!;
    internal System.Windows.Shapes.Ellipse CapDot = null!;
    internal TextBlock CapState = null!;
    internal TextBlock CapHint = null!;
    internal Border AutoBox = null!;
    internal Controls.SwitchButton AutoSwitch = null!;
    internal System.Windows.Shapes.Ellipse AutoDot = null!;
    internal TextBlock AutoState = null!;
    internal TextBlock AutoHint = null!;
    internal Slider AutoTempSlider = null!;
    internal TextBlock AutoTempValue = null!;
    internal Border CapLast = null!;
    internal TextBlock CapLastText = null!;
    internal Button ClearButton = null!;
    internal TextBlock LogUsage = null!;
    internal TextBlock LogSize = null!;
    internal ScrollViewer TailScroll = null!;
    internal TextBlock LogTail = null!;

    private TextBlock? _profileName, _profileInfo, _profileId, _product, _verification;
    private KvRow[]? _diagnosticRows;

    private static void TintReading(KvRow row, string brush)
    {
        if (Equals(row.Value.Tag,brush)) return;
        row.Value.Tag = brush;
        row.Value.SetResourceReference(TextBlock.ForegroundProperty,brush);
    }

    internal void UpdateProfile(StatusDto? status)
    {
        if (_profileName == null || _profileInfo == null) return;
        var device = status?.Device;
        _profileName.Text = Loc.T(device?.Name);
        if (_diagnosticRows is {} rows)
        {
            var ec = device is { MachineTrusted:true, Caps.EcRead:true } ? status?.Ec : null;
            rows[0].Set(status?.Env?.Mode?.ToUpperInvariant());
            rows[1].Set(status?.Env?.Admin switch { true => Loc.T("是"), false => Loc.T("否"), _ => null });
            rows[2].Set(status?.Ec?.CpuTempSrc?.ToUpperInvariant());
            rows[3].Set(status?.Gpu?.Available switch { true => Loc.T("可用"), false => Loc.T("不可用"), _ => null });
            var yielded = ec?.Contended == true;
            var unavailable = status?.EcAvailable == false;
            rows[4].Set(device?.MachineTrusted == false ? Loc.T("未适配") :
                device?.Caps?.EcRead == false ? Loc.T("未标定") :
                yielded ? Loc.T("已让出给原厂软件") : ec?.LinkState switch
            {
                "ok" => unavailable ? Loc.T("不可用") : Loc.T("正常"),
                "retrying" => Loc.T("等待恢复"), "open" => Loc.T("暂停写入"), _ => null
            });
            rows[5].Set(ec?.LinkFails?.ToString());
            rows[6].Set(!yielded && ec is { LinkState:"open", LinkRetryInS: > 0 } ? $"{ec.LinkRetryInS} s" : null);
            rows[7].Set(ec?.LinkLastError);
            rows[8].Set(ec == null ? null : yielded ? Loc.T("已暂停") : status?.EcAvailable switch
            {
                true => Loc.T("可用"), false => Loc.T("不可用"), _ => null
            });
            rows[9].Set(status?.EcWrites switch
            {
                true => Loc.T("已开启"), false => Loc.T("已关闭"), _ => null
            });
            TintReading(rows[3],status?.Gpu?.Available == true ? "OkBrush" : "DimBrush");
            TintReading(rows[4],yielded || device?.MachineTrusted != true || device.Caps?.EcRead != true
                ? "WarnBrush" : ec?.LinkState == "open" ? "HotBrush"
                : ec?.LinkState == "ok" && !unavailable ? "OkBrush" : "WarnBrush");
            TintReading(rows[5],ec?.LinkFails > 0 ? "WarnBrush" : "OkBrush");
            TintReading(rows[8],yielded ? "WarnBrush" : unavailable ? "HotBrush" : "OkBrush");
            TintReading(rows[9],status?.EcWrites == true ? "AccBrush" : "DimBrush");
        }
        _profileId!.Text = device?.Id;
        _profileId.ToolTip = device?.Id;
        _profileId.Parent.SetValue(VisibilityProperty,string.IsNullOrWhiteSpace(device?.Id) ? Visibility.Collapsed : Visibility.Visible);
        _verification!.Text = device?.MachineTrusted switch
        {
            true => Loc.T("已验证"), false => Loc.T("未适配"), _ => ""
        };
        _verification.SetResourceReference(TextBlock.ForegroundProperty,device?.MachineTrusted == true ? "OkBrush" : "HotBrush");
    }

    private void InitializeConsole(ConsoleLayout layout, bool aboutOnly)
    {
        CreateControls(layout);
        var about = BuildAboutSection(layout);
        if (aboutOnly)
        {
            Scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            Scroll.Content = about;
            return;
        }
        Scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        var guard = BuildGuardSection(layout);
        var runtime = BuildRuntimeSection(layout);
        var adoption = BuildAdoptionSection(layout);
        var logs = BuildLogsSection(layout);
        var cards = BuildDiagnosticCards(layout);
        layout.Mount(Column(Row((1.45,runtime),(1,guard)),adoption,logs,cards));
    }

    private void CreateControls(ConsoleLayout layout)
    {
        Scroll = layout.Scroll;
        UpdateRow = new();
        UpdateButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0110"), ToolTip = Loc.TKey("X0109") };
        UpdateButton.Click += Update_Click;
        UpdateAltButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0108"), ToolTip = Loc.TKey("X0107"), Visibility = Visibility.Collapsed };
        UpdateAltButton.Click += UpdateAlt_Click;
        UpdateDot = new() { Width = 7, Height = 7 };
        VerValue = Note("—");
        UpdateTitle = Note("");
        UpdateDesc = Note(Loc.TKey("X0011"));
        GithubButton = new() { Style = layout.Style("MiniButton") };
        GithubButton.Click += Link_Click;
        GiteeButton = new() { Style = layout.Style("MiniButton") };
        GiteeButton.Click += Link_Click;
        BiliButton = new() { Style = layout.Style("MiniButton") };
        BiliButton.Click += Link_Click;
        RuntimeTag = Note(Loc.TKey("X0011"));
        InfoKv = new();
        AdoptTagBox = new() { Style = layout.Style("CardTag") };
        AdoptTag = Note(Loc.TKey("X0011"));
        AdoptDesc = Note("");
        AdoptStopButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0037"), ToolTip = Loc.TKey("X0101"), Visibility = Visibility.Collapsed };
        AdoptStopButton.Click += AdoptStop_Click;
        AdoptRestartButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0100"), ToolTip = Loc.TKey("X0099"), Visibility = Visibility.Collapsed };
        AdoptRestartButton.Click += AdoptRestart_Click;
        AdoptEnableButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0098"), ToolTip = Loc.TKey("X0097"), Visibility = Visibility.Collapsed };
        AdoptEnableButton.Click += AdoptEnable_Click;
        AdoptSaveButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0096"), ToolTip = Loc.TKey("X0095") };
        AdoptSaveButton.Click += AdoptSave_Click;
        AdoptReadonlyButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0094"), ToolTip = Loc.TKey("X0093") };
        AdoptReadonlyButton.Click += AdoptReadonly_Click;
        AdoptCopyButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0092"), ToolTip = Loc.TKey("X0091"), IsEnabled = false };
        AdoptCopyButton.Click += AdoptCopy_Click;
        AdoptSubmitButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0090"), ToolTip = Loc.TKey("X0089"), Visibility = Visibility.Collapsed };
        AdoptSubmitButton.Click += AdoptSubmit_Click;
        AdoptLocateButton = new() { Style = layout.Style("MiniButton"), Content = Loc.T("定位采集包"), ToolTip = Loc.T("在资源管理器中选中最近一次采集包（logs\\adopt-*.json）"), Visibility = Visibility.Collapsed };
        AdoptLocateButton.Click += AdoptLocate_Click;
        AdoptState = Note(Loc.T("待采集"));
        AdoptHint = Note(Loc.TKey("X0087"));
        AdoptProgressBox = new();
        AdoptSegGrid = new();
        AdoptSeg1 = new() { ToolTip = Loc.TKey("X0239") };
        AdoptSeg2 = new() { ToolTip = Loc.TKey("X0240") };
        AdoptSeg3 = new() { ToolTip = Loc.TKey("X0241") };
        AdoptSeg4 = new() { ToolTip = Loc.TKey("X0242") };
        AdoptProgressText = Note("");
        AdoptVendorButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0080"), ToolTip = Loc.TKey("X0079"), Visibility = Visibility.Collapsed };
        AdoptVendorButton.Click += AdoptVendorButton_Click;
        AdoptPrivacy = Note(Loc.T("完整采集会短暂切换性能档和背光并恢复。只读采集不写 EC。报告已脱敏。"));
        AdoptPrivacy.ToolTip = Loc.TKey("X0078");
        GuardTagBox = new() { Style = layout.Style("CardTag") };
        GuardTag = Note(Loc.TKey("X0011"));
        GuardAckButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0076"), ToolTip = Loc.TKey("X0075") };
        GuardAckButton.Click += GuardAck_Click;
        GuardKv = new();
        LogTagBox = new() { Style = layout.Style("CardTag") };
        LogTag = Note(Loc.TKey("X0011"));
        LogSwitch = new() { Style = layout.Style("SwitchButton") };
        LogSwitch.Click += LogSwitch_Click;
        LogSwitchHint = Note(Loc.TKey("X0011"));
        OpenButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0072"), ToolTip = Loc.TKey("X0071") };
        OpenButton.Click += Open_Click;
        LogPath = Note(Loc.TKey("X0011"));
        CrashRow = new() { Visibility = Visibility.Collapsed };
        CrashOpenButton = new() { Style = layout.Style("MiniButton"), Content = Loc.TKey("X0069"), ToolTip = Loc.TKey("X0068") };
        CrashOpenButton.Click += CrashOpen_Click;
        CrashPath = Note("");
        CapBox = new();
        CapButton = new() { Style = layout.Style("MiniButtonAccent"), Content = Loc.TKey("X0066") };
        CapButton.Click += Cap_Click;
        CapDot = new() { Width = 7, Height = 7 };
        CapState = Note(Loc.TKey("X0065"));
        CapHint = Note(Loc.TKey("X0011"));
        AutoBox = new();
        AutoSwitch = new() { Style = layout.Style("SwitchButton") };
        AutoSwitch.Click += Auto_Click;
        AutoDot = new() { Width = 7, Height = 7 };
        AutoState = Note(Loc.TKey("X0064"));
        AutoHint = Note(Loc.TKey("X0011"));
        AutoTempSlider = new() { Style = layout.Style("RangeSlider"), IsMoveToPointEnabled = true, ToolTip = Loc.TKey("X0062"), Minimum = 60, Maximum = 110, TickFrequency = 1, SmallChange = 1, LargeChange = 5, IsSnapToTickEnabled = true };
        AutoTempValue = Note("90");
        CapLast = new() { Visibility = Visibility.Collapsed };
        CapLastText = Note("");
        ClearButton = new() { Style = layout.Style("MiniButtonDanger"), Content = Loc.TKey("X0061"), ToolTip = Loc.TKey("X0060") };
        ClearButton.Click += Clear_Click;
        LogUsage = Note(Loc.TKey("X0011"));
        LogSize = Note("");
        TailScroll = new();
        LogTail = Note(Loc.TKey("X0011"));
    }

    private Border BuildAboutSection(ConsoleLayout layout)
    {
        var product = Value("Q-Control");
        product.FontWeight = FontWeights.Bold;
        product.FontSize = 18;
        var identity = Inline(new Image
        {
            Source = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/QControl;component/Assets/qcontrol-mark.png")),
            Width = 44, Height = 44, Margin = new Thickness(0,0,9,0)
        },Column(product,Note(Loc.T("作者") + "  czyj1145")));
        var links = new WrapPanel { Margin = new Thickness(0,8,0,6), Children = { GithubButton,GiteeButton,BiliButton } };
        foreach (var link in new[] { GithubButton,GiteeButton,BiliButton })
        {
            link.Padding = new Thickness(7,3,7,3);
            link.FontSize = 13;
            link.Height = ActionHeight;
        }
        GiteeButton.Margin = new Thickness(ActionGap,0,ActionGap,0);
        UpdateButton.Height = ActionHeight;
        UpdateRow.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
        UpdateRow.SetResourceReference(Border.BackgroundProperty,"Panel2Brush");
        UpdateRow.Padding = new Thickness(10,7,10,7);
        UpdateTitle.Margin = new Thickness(4,1,0,2);
        UpdateDesc.Margin = new Thickness(0,2,0,2);
        UpdateRow.Margin = new Thickness(0,10,0,0);
        UpdateRow.Child = Pair(Column(Inline(UpdateDot,UpdateTitle),UpdateDesc),Inline(UpdateAltButton,UpdateButton));
        return layout.Section(Loc.T("关于"),Icons.User,VerValue,identity,links,UpdateRow);
    }

    private Border BuildGuardSection(ConsoleLayout layout)
    {
        GuardTag.Margin = new Thickness(0);
        GuardTag.FontSize = 12;
        GuardTagBox.Child = GuardTag;
        GuardAckButton.Height = 24;
        GuardAckButton.FontSize = 12;
        GuardAckButton.Padding = new Thickness(7,2,7,2);
        var guard = layout.Section(Loc.T("硬件防护"),Icons.Shield,Inline(GuardTagBox,GuardAckButton),GuardKv);
        GuardKv.Margin = new Thickness(0,8,0,0);
        return guard;
    }

    private Border BuildRuntimeSection(ConsoleLayout layout)
    {
        _profileName = Value();
        _profileInfo = Note("");
        _profileId = Value();
        _product = MakeInfoRow(Loc.T("机型"));
        _verification = Value();
        _profileName.Margin = _profileId.Margin = _product.Margin = new Thickness(0);
        _profileInfo.Margin = new Thickness(0,5,0,8);
        _product.TextWrapping = _profileId.TextWrapping = TextWrapping.NoWrap;
        _product.TextTrimming = _profileId.TextTrimming = TextTrimming.CharacterEllipsis;
        var fields = Pair(Note(Loc.T("档案 ID")),_profileId);
        var profile = Well(Column(Pair(Note(Loc.T("机型档案")),_verification),_profileName,_profileInfo,fields));
        var runtime = layout.Section(Loc.T("运行与档案状态"),Icons.Sys,RuntimeTag,Row((1,profile),(1,Well(InfoKv))));
        return runtime;
    }

    private Border BuildAdoptionSection(ConsoleLayout layout)
    {
        AdoptTagBox.Child = AdoptTag;
        var commands = new WrapPanel();
        foreach (var button in new[] { AdoptStopButton,AdoptRestartButton,AdoptEnableButton,AdoptReadonlyButton,
                     AdoptSaveButton,AdoptCopyButton,AdoptSubmitButton,AdoptLocateButton,AdoptVendorButton })
        {
            button.Margin = new Thickness(7,3,0,3);
            button.MinHeight = 36;
            button.FontSize = 14;
            commands.Children.Add(button);
        }
        AdoptSegGrid.Margin = new Thickness(0,6,0,5);
        AdoptSegGrid.Height = 4;
        foreach (var part in new[] { AdoptSeg1,AdoptSeg2,AdoptSeg3,AdoptSeg4 })
        {
            part.SetResourceReference(Border.CornerRadiusProperty,"SmallRadius");
            AdoptSegGrid.Children.Add(part);
        }
        AdoptProgressBox.Children.Add(AdoptSegGrid);
        AdoptProgressBox.Children.Add(AdoptProgressText);
        foreach (var note in new[] { AdoptState,AdoptHint,AdoptPrivacy })
        {
            note.Margin = new Thickness(0,3,0,3);
            note.FontSize = 12;
        }
        commands.HorizontalAlignment = HorizontalAlignment.Right;
        // 按钮行独占整卡宽度：命令最多 5~7 颗，塞在右侧 40% 的窄列里会被 WrapPanel
        // 挤到下一行（新增「定位采集包」后必现）。说明在前、按钮在后右对齐。
        var adoption = layout.Section(Loc.T("机型适配采集包"),Icons.Hardware,AdoptTagBox,
            Column(AdoptDesc,commands),Pair(AdoptHint,AdoptState),AdoptProgressBox,AdoptPrivacy);
        return adoption;
    }

    private Border BuildLogsSection(ConsoleLayout layout)
    {
        LogTagBox.Child = LogTag;
        CapButton.Height = ClearButton.Height = 36;
        CapButton.FontSize = ClearButton.FontSize = 14;
        AutoTempSlider.MaxWidth = 158;
        AutoTempSlider.HorizontalAlignment = HorizontalAlignment.Stretch;
        CapBox.Child = Column(Pair(Inline(CapDot,CapState),CapButton),CapHint);
        AutoBox.Child = Column(Pair(Inline(AutoDot,AutoState),AutoSwitch),AutoHint,
            Row((1.7,Note(Loc.T("触发温度"))),(1,AutoTempSlider),(.5,AutoTempValue)));
        CapLast.Child = CapLastText;
        CrashRow.Child = CrashOpenButton;
        CrashOpenButton.SetBinding(ToolTipProperty,new System.Windows.Data.Binding("Text") { Source=CrashPath });
        OpenButton.Height = CrashOpenButton.Height = ActionHeight;
        CrashRow.Margin = new Thickness(7,0,0,0);
        TailScroll.Content = LogTail;
        TailScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        TailScroll.MaxHeight = 165;
        LogTail.FontFamily = new System.Windows.Media.FontFamily("Consolas, Microsoft YaHei UI");
        LogTail.SetResourceReference(ForegroundProperty,"TxtBrush");
        var tail = Well(TailScroll);
        tail.MinHeight = 70;
        tail.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
        tail.SetResourceReference(Border.BackgroundProperty,"BgBrush");
        var directories = Pair(Inline(Value(Loc.T("最近日志")),LogSize),Inline(OpenButton,CrashRow));
        directories.MinHeight = 43;
        LogPath.FontSize = 11;
        LogPath.Margin = new Thickness(0);
        ClearButton.Content = Loc.T("清理日志…");
        ClearButton.MinWidth = 86;
        ClearButton.Margin = new Thickness(0,0,12,0);
        LogUsage.VerticalAlignment = VerticalAlignment.Center;
        var cleanup = new DockPanel { Children = { ClearButton,LogUsage } };
        var logs = layout.Section(Loc.T("日志与现场记录"),Icons.Log,LogTagBox,
            Pair(Column(Value(Loc.T("写入运行日志")),LogSwitchHint),LogSwitch),
            Row((1,Well(CapBox)),(1,Well(AutoBox))),CapLast,directories,LogPath,tail,cleanup);
        return logs;
    }

    private Grid BuildDiagnosticCards(ConsoleLayout layout)
    {
        // 使用已有状态快照，不因打开诊断页向硬件发送额外命令。
        var environment = new StackPanel();
        var memory = new StackPanel();
        var reportRows = new List<(StackPanel Section,string Label,KvRow Row)>();
        KvRow Diagnostic(StackPanel parent,string label,string? hint = null)
        {
            var value = Value();
            var caption = Note(Loc.T(label));
            caption.Margin = new Thickness(0);
            caption.VerticalAlignment = VerticalAlignment.Center;
            var root = new Border { Child = parent == memory ? Pair(caption,value) : Row((1,caption),(1.8,value)), Visibility = Visibility.Collapsed,
                MinHeight=36 };
            root.SetResourceReference(Border.BorderBrushProperty,"LineBrush");
            if (hint != null)
            {
                root.Background = System.Windows.Media.Brushes.Transparent;
                root.ToolTip = new TextBlock { Text = Loc.T(hint), MaxWidth = 320, TextWrapping = TextWrapping.Wrap };
            }
            root.IsVisibleChanged += (_,_) =>
            {
                var first = true;
                foreach (Border line in parent.Children)
                {
                    if (line.Visibility != Visibility.Visible) continue;
                    line.BorderThickness = new Thickness(0,first ? 0 : 1,0,0);
                    first = false;
                }
            };
            value.VerticalAlignment = VerticalAlignment.Center;
            value.TextAlignment = TextAlignment.Right;
            parent.Children.Add(root);
            var row = new KvRow { Root = root, Value = value };
            reportRows.Add((parent,Loc.T(label),row));
            return row;
        }
        _diagnosticRows = [Diagnostic(environment,"通信方式"),Diagnostic(environment,"管理员权限"),
            Diagnostic(environment,"处理器温度来源"),Diagnostic(environment,"显卡监测"),
            Diagnostic(environment,"链路状态"),Diagnostic(environment,"连续失败次数"),
            Diagnostic(environment,"下次探测"),Diagnostic(environment,"最近错误"),
            Diagnostic(environment,"通信通道"),Diagnostic(environment,"写入总闸")];
        var combined = Diagnostic(memory,"前后台合计",
            "界面、后台及运行中的风扇恢复进程的私有工作集之和，接近任务管理器中 Q-Control 进程组的内存。采样时刻不同，数值可能略有差异。");
        var privateWorking = Diagnostic(memory,"前台私有工作集",
            "界面进程独占的物理内存。最接近任务管理器“进程”页中该进程的“内存”，不含后台进程。");
        var backendWorking = Diagnostic(memory,"后台私有工作集",
            "后台主进程和运行中的风扇恢复进程的私有工作集之和。");
        var working = Diagnostic(memory,"前台工作集",
            "界面进程当前使用的物理内存，包括私有工作集和可与其他进程共享的部分。");
        var privateBytes = Diagnostic(memory,"前台专用内存",
            "系统为界面进程单独承诺的内存总量，其中一部分可能不在物理内存中。");
        var heap = Diagnostic(memory,"前台托管堆",
            "界面进程中 .NET 对象占用的估算内存，可能包含尚未回收的对象。不含原生资源。");
        var threads = Diagnostic(memory,"前台线程数",
            "界面进程当前拥有的线程数量，包括正在运行和等待的线程。");
        var handles = Diagnostic(memory,"前台句柄数",
            "界面进程当前打开的系统对象句柄数量，包括文件、事件等。");
        TintReading(_diagnosticRows[6],"WarnBrush");
        TintReading(_diagnosticRows[7],"HotBrush");
        TintReading(combined,"OkBrush");
        TintReading(privateWorking,"AccBrush");
        TintReading(backendWorking,"Acc2Brush");
        combined.Value.FontSize = 16;
        var sample = Note("");
        sample.ToolTip = Loc.T("界面进程 ID 和本次采样时间。点击刷新诊断可重新读取。");
        int sampleId = 0;
        void ReadProcess()
        {
            using var process = System.Diagnostics.Process.GetCurrentProcess();
            var privateMb = AppState.PrivateWorkingSetMb();
            var id = ++sampleId;
            combined.Set(null);
            backendWorking.Set(null);
            if (UiBridge.Connected)
                Offload(LocalApi.BackendPrivateWorkingSet, backend =>
                {
                    if (id != sampleId || backend <= 0) return;
                    backendWorking.Set($"{backend:F1} MiB");
                    if (privateMb > 0)
                        combined.Set($"{privateMb + backend:F1} MiB");
                });
            privateWorking.Set(privateMb > 0 ? $"{privateMb:F1} MiB" : null);
            working.Set($"{process.WorkingSet64 / 1048576.0:F1} MiB");
            privateBytes.Set($"{process.PrivateMemorySize64 / 1048576.0:F1} MiB");
            heap.Set($"{GC.GetTotalMemory(false) / 1048576.0:F1} MiB");
            threads.Set(process.Threads.Count.ToString());
            handles.Set(process.HandleCount.ToString());
            sample.Text = $"PID {process.Id}  ·  {DateTime.Now:HH:mm:ss}";
        }
        Button Command(string name,RoutedEventHandler? click=null)
        {
            var button = new Button { Content=Loc.T(name), Style=layout.Style("MiniButton"),
                Height=ActionHeight,FontSize=ActionFontSize,Margin=new Thickness(0,0,ActionGap,0) };
            if (click != null) button.Click += click;
            return button;
        }
        Button CopyResults(StackPanel section) => Command("复制结果",(_,_) =>
        {
            var lines = reportRows.Where(item => item.Section == section && item.Row.Root.IsVisible)
                .Select(item => item.Label + "　" + item.Row.Value.Text);
            var report = string.Join(Environment.NewLine,lines);
            if (report.Length == 0) { Toast(Loc.T("暂无诊断结果"),false); return; }
            try { Clipboard.SetText(report); Toast(Loc.T("已复制到剪贴板"),true); }
            catch (Exception ex) { Toast(Loc.T("复制失败：") + ex.Message,false); }
        });
        var refresh = Command("刷新诊断",(_,_) => ReadProcess());
        memory.IsVisibleChanged += (_,_) => { if (memory.IsVisible) ReadProcess(); };
        // 各区按左右实际内容中较高的一侧排版，隐藏的指标不占位。
        Grid DiagnosticBody(FrameworkElement intro, FrameworkElement rows, FrameworkElement actions)
        {
            var body = new Grid();
            var panel = Well(rows);
            panel.Margin = new Thickness(0,5,0,8);
            intro.VerticalAlignment = VerticalAlignment.Center;
            Add("Intro",intro);
            Add("Readings",panel);
            Add("Actions",actions);
            return body;

            void Add(string group, FrameworkElement element)
            {
                Grid.SetRow(element,body.RowDefinitions.Count);
                body.RowDefinitions.Add(new RowDefinition { Height=GridLength.Auto, SharedSizeGroup=group });
                body.Children.Add(element);
            }
        }
        var info = Note(Loc.T("写入总闸仅表示配置，实际写入还受权限与通道状态限制。"));
        info.VerticalAlignment = VerticalAlignment.Center;
        info.Margin = new Thickness(0);
        var connection = layout.Section(Loc.T("运行环境") + " · " + Loc.T("EC 通信诊断"),Icons.Ec,null,
            DiagnosticBody(info,environment,Inline(CopyResults(environment))));
        sample.Margin = new Thickness(0);
        var processCard = layout.Section(Loc.T("进程内存"),Icons.Ram,null,
            DiagnosticBody(sample,memory,new WrapPanel { Children = { refresh,CopyResults(memory) } }));
        var cards = Row((1,connection),(1,processCard));
        Grid.SetIsSharedSizeScope(cards,true);
        return cards;
    }
}
