using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using QControl.App.Http.Contract;
using QControl.Core.Text;
using static QControl.App.Ui.Views.ConsoleLayout;

namespace QControl.App.Ui.Views;

internal sealed class ConsoleSystem : UserControl
{
    private readonly SystemBoard _board;
    internal ConsoleSystem(LocalApi api)
    {
        _board = new SystemBoard(new ConsoleLayout(this),api.MachineTrusted,api.HasState);
    }
    internal void ApplyTheme() => _board.RefreshGauge();
    internal void Update(StatusDto? status,FanCurveStateDto? fan) => _board.Show(status,fan);

    private sealed class SystemBoard
    {
        private readonly StackPanel _power = new(), _memory = new(), _cpu = new(),
            _gpu = new(), _cooling = new(), _drives = new();
        private readonly TextBlock _uptime = Note(""), _charge = Note(""), _flow = Note(""), _powerTag = Note(""),
            _disksTag = Note(""), _fanTag = Note(""), _gpuTag = Note(""), _cpuTag = Note("");
        private readonly BatteryGauge _level = new(true);
        private readonly TextBlock _sample = Note(""), _ram = Note(""), _ramPercent = Value(), _clock = Value();
        private readonly TextBlock _down = Value(), _up = Value(), _received = Value(), _sent = Value(), _traffic = Value();
        private readonly TextBlock _networkTotal = Note(Loc.T("累计流量"));
        private readonly ProgressBar _usage = new() { Height = 6 };
        private Action<StatusDiskInfoItemDto>[]? _diskUpdates;
        private readonly List<(Border Line,TextBlock Left,TextBlock Right)> _runtimeRows = [];

        internal SystemBoard(ConsoleLayout layout,bool trusted,bool connected)
        {
            _usage.SetResourceReference(Control.ForegroundProperty,"AccBrush");
            _usage.SetResourceReference(Control.TemplateProperty,"ConsoleProgress");
            _charge.FontSize = 27;
            _charge.FontWeight = FontWeights.Bold;
            _charge.Margin = new Thickness(9,0,0,0);
            _charge.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
            _flow.SetResourceReference(TextBlock.ForegroundProperty,"OkBrush");
            _flow.Margin = new Thickness(10,0,0,0);
            _flow.VerticalAlignment = VerticalAlignment.Center;
            var charge = Inline(_level,_charge,_flow);
            charge.MinHeight = 32;
            _uptime.Margin = new Thickness(0,0,8,0);
            _usage.Margin = new Thickness(0,5,0,6);
            Border Panel(string title,System.Windows.Media.Geometry icon,TextBlock tag,string tone,params FrameworkElement[] content)
            {
                tag.FontSize = 12;
                tag.TextTrimming = TextTrimming.CharacterEllipsis;
                tag.TextWrapping = TextWrapping.NoWrap;
                tag.MaxWidth = 140;
                tag.SetResourceReference(TextBlock.ForegroundProperty,tone);
                var badge = new Border { Child=tag,Style=layout.Style("ConsoleBadge") };
                badge.SetResourceReference(Border.BorderBrushProperty,tone);
                badge.SetResourceReference(Border.BackgroundProperty,tone.Replace("Brush","") + "SoftBrush");
                var section = layout.Section(Loc.T(title),icon,badge,content);
                section.SizeChanged += (_,e) =>
                {
                    if (!e.WidthChanged) return;
                    var compact = e.NewSize.Width < 300;
                    badge.SetResourceReference(Border.PaddingProperty,compact ? "CompactBadgeInset" : "BadgeInset");
                    tag.FontSize = compact ? 11 : 12;
                    tag.MaxWidth = Math.Clamp(e.NewSize.Width - 180,60,140);
                };
                return section;
            }
            var power = Panel("电池与供电",Icons.Battery,_powerTag,"OkBrush",charge,_power);
            _power.Margin = new Thickness(0,0,0,2);
            var memoryTitle = Value(Loc.T("内存"));
            var networkTitle = Value(Loc.T("网络"));
            var labels = new[] { memoryTitle,networkTitle,_ram,_ramPercent,_down,_up,_received,_sent,_networkTotal,_traffic };
            foreach (var item in labels)
            {
                item.Margin = new Thickness(0);
                item.VerticalAlignment = VerticalAlignment.Center;
            }
            _down.SetResourceReference(TextBlock.ForegroundProperty,"AccBrush");
            _up.SetResourceReference(TextBlock.ForegroundProperty,"ConsoleViolet");
            _ramPercent.SetResourceReference(TextBlock.ForegroundProperty,"AccBrush");
            FrameworkElement Metric(TextBlock left, TextBlock right,bool rule)
            {
                var pair = Pair(left,right);
                pair.MinHeight = 25;
                var line = new Border { Child=pair,BorderThickness=new Thickness(0,0,0,rule ? 1 : 0) };
                line.SetResourceReference(Border.BorderBrushProperty,"LineBrush");
                _runtimeRows.Add((line,left,right));
                return line;
            }
            var memPanel = Column(memoryTitle,Metric(_ram,_ramPercent,false),_usage,_memory);
            var netPanel = new Border { Child=Column(networkTitle,Metric(_down,_received,true),Metric(_up,_sent,true),
                Metric(_networkTotal,_traffic,false)), BorderThickness=new Thickness(1,0,0,0) };
            netPanel.SetResourceReference(Border.BorderBrushProperty,"LineBrush");
            var block = Well(Row((1,memPanel),(1,netPanel)));
            block.Margin = new Thickness(0);
            block.MinHeight = 135;
            block.SizeChanged += (_,e) =>
            {
                if (!e.WidthChanged) return;
                var narrow = e.NewSize.Width < 535;
                block.Padding = new Thickness(narrow ? 6 : 10);
                memPanel.Margin = new Thickness(0,0,narrow ? 5 : 8,0);
                netPanel.Margin = new Thickness(narrow ? 4 : 8,0,0,0);
                netPanel.Padding = new Thickness(narrow ? 6 : 12,0,0,0);
                foreach (var item in labels) item.FontSize = narrow ? 12 : 13;
                memoryTitle.FontSize = networkTitle.FontSize = 14;
            };
            _sample.Margin = new Thickness(0);
            _sample.VerticalAlignment = VerticalAlignment.Center;
            _sample.FontSize = 12;
            _sample.SetResourceReference(TextBlock.ForegroundProperty,"OkBrush");
            var sampled = new Border { Child=_sample, Style=layout.Style("ConsoleBadge"),Margin=new Thickness(12,0,0,0) };
            var footer = Inline(_uptime,_clock,sampled);
            footer.Margin = new Thickness(0,7,0,0);
            var live = Panel("运行状态与内存网络",Icons.Net,Note(Loc.T(connected ? "实时快照" : "离线快照")),"AccBrush",block,footer);
            var cpu = Panel("处理器全量指标",Icons.Cpu,_cpuTag,"AccBrush",_cpu);
            var gpu = Panel("显卡全量指标",Icons.Gpu,_gpuTag,"ConsoleViolet",_gpu);
            var fans = Panel("风扇与温控全量指标",Icons.Fan,_fanTag,"Ok2Brush",_cooling);
            var runtime = Row((1,power),(1.4,live));
            runtime.SizeChanged += (_,e) =>
            {
                if (e.WidthChanged)
                    runtime.ColumnDefinitions[1].Width = new GridLength(e.NewSize.Width < 980 ? 1.55 : 1.4,GridUnitType.Star);
            };
            var storage = Panel("存储设备与 SMART",Icons.Disk,_disksTag,"WarnBrush",_drives);
            layout.Mount(Column(runtime,Row((1,cpu),(1,gpu),(1,Ec(fans,trusted))),storage));
        }

        private static Border Well(FrameworkElement content)
        {
            var cell = new Border { Child = content, Padding = new Thickness(10,3,10,5),Margin = new Thickness(2) };
            cell.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
            cell.SetResourceReference(Border.BackgroundProperty,"Panel2Brush");
            return cell;
        }

        private void Fields(StackPanel host,params (string Label,string? Data)[] fields)
        {
            var previousCount = host.Children.Count;
            int i = 0;
            foreach (var (key,data) in fields)
            {
                if (string.IsNullOrWhiteSpace(data)) continue;
                if (host.Children.Count == i)
                {
                    var name = Note("");
                    var value = Note("");
                    name.Margin = value.Margin = new Thickness(0);
                    name.VerticalAlignment = value.VerticalAlignment = VerticalAlignment.Center;
                    value.FontWeight = FontWeights.Bold;
                    value.HorizontalAlignment = HorizontalAlignment.Right;
                    value.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
                    var row = new DockPanel { Children = { name,value } };
                    var line = new Border { Child = row, BorderThickness = new Thickness(0,0,0,1) };
                    line.SetResourceReference(Border.BorderBrushProperty,"LineBrush");
                    host.Children.Add(line);
                }
                var panel = (DockPanel)((Border)host.Children[i++]).Child;
                var label = (TextBlock)panel.Children[0];
                var reading = (TextBlock)panel.Children[1];
                if (reading.Text != data) reading.Text = data;
                if (label.Tag as string == key) continue;
                label.Tag = key;
                label.Text = Loc.T(key);
                reading.SetResourceReference(TextBlock.ForegroundProperty,key switch
                {
                    "核心温度" when host == _cpu => "AccBrush",
                    "核心温度" => "Acc2Brush",
                    "热点温度" => "WarnBrush",
                    "健康度" => "OkBrush",
                    _ => "TxtBrush"
                });
            }
            if (host.Children.Count > i) host.Children.RemoveRange(i,host.Children.Count-i);
            // 每列独立均分可用行高。传感器缺测时其余行依旧沿卡片纵向对齐。
            if (i == 0 || previousCount == i) return;
            var height = host == _power ? 134d/i : host == _memory ? 25 : 208d/i;
            foreach (Border line in host.Children)
            {
                line.MinHeight = Math.Clamp(height,24,40);
                line.BorderThickness = new Thickness(0,0,0,line == host.Children[^1] ? 0 : 1);
            }
        }

        private static string? Unit(double? n,string suffix) => n.HasValue ? $"{n:0.##}{suffix}" : null;

        private static string? Speed(long? rpm,long? duty)
        {
            if (rpm is null) return null;
            return duty is >= 0 and <= 100 ? $"{duty}%  ·  {rpm} RPM" : $"{rpm} RPM";
        }

        internal void RefreshGauge() => _level.InvalidateVisual();

        internal void Show(StatusDto? s,FanCurveStateDto? fan)
        {
            var b = s?.Battery is { Present:true } battery ? battery : null;
            _level.Display(b?.Percent);
            _powerTag.Text = b?.Plugged switch { true => Loc.T("交流供电"),false => Loc.T("电池供电"),_ => "" };
            var flow = s?.Hwmon?.Battery?.RateW;
            _charge.Text = Unit(b?.Percent,"%");
            _flow.Text = flow switch { > .5 => Loc.T("充电中"), < -.5 => Loc.T("放电中"), _ => "" };
            Fields(_power,("电池电压",Unit(b?.VoltageV," V")),
                ("剩余容量",Unit(b?.RemainWh," Wh")),("满充 / 设计容量",b is { FullWh:{} full,DesignWh:{} design }
                    ? $"{full:0.#} / {design:0.#} Wh" : null),
                ("满充容量",b?.DesignWh == null ? Unit(b?.FullWh," Wh") : null),
                ("设计容量",b?.FullWh == null ? Unit(b?.DesignWh," Wh") : null),("健康度",Unit(b?.HealthPct,"%")));
            var m = s?.Memory;
            var percent = m?.Percent ?? (m?.Total > 0 ? m.Used * 100d / m.Total : null);
            _usage.Visibility = percent == null ? Visibility.Collapsed : Visibility.Visible;
            _usage.Value = percent ?? 0;
            _ram.Text = m is { Used:{} taken,Total:>0 } ? $"{taken/1073741824d:0.#} / {m.Total/1073741824d:0.#} GB" : "";
            _ramPercent.Text = percent.HasValue ? $"{percent:0.#}%" : "";
            var vm = s?.Hwmon?.Vmem;
            Fields(_memory,("可用内存",m is { Used:{} usedBytes,Total:>0 } ? $"{(m.Total-usedBytes)/1073741824d:0.#} GB" : null),
                ("虚拟内存",vm is { UsedGb:{} usedGb,LimitGb:>0 } ? $"{usedGb:0.#} / {vm.LimitGb:0.#} GB" : Unit(vm?.UsedGb," GB")));
            var net = s?.Network;
            _down.Text = net?.RecvRate is {} down ? "↓ " + Humanize.Rate((long)down) : "";
            _up.Text = net?.SentRate is {} up ? "↑ " + Humanize.Rate((long)up) : "";
            _received.Text = net?.RecvMb is {} rx ? Loc.T("接收") + " " + Humanize.TrafficMb(rx) : "";
            _sent.Text = net?.SentMb is {} tx ? Loc.T("发送") + " " + Humanize.TrafficMb(tx) : "";
            var total = net?.RecvMb + net?.SentMb;
            _traffic.Text = total.HasValue ? Humanize.TrafficMb(total) ?? "" : net?.Rate is {} rate ? Humanize.RateInteger(rate) : "";
            _networkTotal.Text = string.IsNullOrEmpty(_traffic.Text) ? "" : Loc.T(total.HasValue ? "累计流量" : "网络速率");
            foreach (var row in _runtimeRows)
                row.Line.Visibility = row.Left.Text.Length + row.Right.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            _uptime.Text = s?.System?.UptimeS != null ? Loc.T("开机时长") : "";
            _clock.Text = s?.System?.UptimeS is long seconds && seconds is >= 0 and < 922337203685
                ? TimeSpan.FromSeconds(seconds).ToString(seconds >= 86400 ? @"d\.hh\:mm\:ss" : @"hh\:mm\:ss") : "";
            _sample.Text = s?.Ts is > 0 and < 253402300799 ? Loc.T("采样") + " " +
                DateTimeOffset.FromUnixTimeSeconds((long)s.Ts.Value).ToLocalTime().ToString("HH:mm:ss") : "";
            var ec = s?.Device is { MachineTrusted:true, Caps.EcRead:true } ? s.Ec : null;
            var gpu = s?.Gpu is { Available:true } g ? g : null;
            var cpuName = s?.Cpu?.Name ?? "";
            var cpuId = System.Text.RegularExpressions.Regex.Match(cpuName,@"(?i)\bi[3579]-[0-9]+[a-z]*\b");
            _cpuTag.Text = cpuId.Success ? cpuId.Value : cpuName;
            _gpuTag.Text = gpu?.Name?.Replace("NVIDIA ","").Replace("GeForce ","").Replace(" Laptop GPU","") ?? "";
            _gpuTag.ToolTip = gpu?.Name;
            _cpuTag.ToolTip = s?.Cpu?.Name;
            _fanTag.Text = s?.FanOemMax == true ? Loc.T("最大转速") : fan switch
            {
                { Protecting:true } => Loc.T("保护中"),
                { Running:true, Enabled:false } => Loc.T("守护接管"),
                { Enabled:true, Mode:"manual" } => Loc.T("手动控制"),
                { Enabled:true } => Loc.T("自定义风扇"),
                { Enabled:false } => Loc.T("固件控制"),
                _ => ""
            };
            Fields(_cpu,("核心温度",Unit(ec?.CpuTemp," °C")),("封装功耗",Unit(s?.Cpu?.Power," W")),
                ("处理器占用",Unit(s?.Cpu?.Usage,"%")),("核心频率",Unit(s?.Cpu?.FreqMhz/1000," GHz")),("核心电压",Unit(s?.Cpu?.Voltage," V")),
                ("核心 / 线程",s?.Cpu is { Cores:{} cores, Threads:{} threads } ? $"{cores} / {threads}" : null));
            Fields(_gpu,("核心温度",Unit(gpu?.Temp," °C")),("热点温度",Unit(gpu?.Hotspot," °C")),
                ("显卡功耗",Unit(gpu?.Power," W")),("核心占用",Unit(gpu?.Usage,"%")),("核心频率",Unit(gpu?.Clock," MHz")),
                ("显存占用",gpu is { MemUsed:{} videoUsed,MemTotal:>0 } ? $"{videoUsed/1024:F1} / {gpu.MemTotal/1024:0.#} GB" : null),
                ("显存温度",Unit(gpu?.MemTemp," °C")),("PCIe",QControl.Core.Display.PcieLink.Describe(gpu?.PcieGen,gpu?.PcieWidth)));
            var duties = CoolView.AppliedDuties(fan);
            Fields(_cooling,("CPU 风扇",Speed(ec?.Fan1Rpm,duties.Cpu)),("GPU 风扇",Speed(ec?.Fan2Rpm,duties.Gpu)),
                ("SYS 风扇",s?.Device?.Caps?.FanCount == 3 && ec?.Fan3Rpm is { ValueKind:System.Text.Json.JsonValueKind.Number } third &&
                    third.TryGetInt64(out var rpm) ? Speed(rpm,duties.Sys) : null),("PCH 温度",Unit(s?.Pch," °C")),
                ("下限 / 迟滞",fan is { MinDuty:{} lower,Hysteresis:{} delta } ? $"{lower}% / {delta:0.#} °C" : null),
                (fan?.Hysteresis == null ? "温度保护墙" : "保护墙 / 恢复点",
                    fan is { TempWall:{} wall,Hysteresis:{} gap } ? $"{wall:0.#} / {wall-gap:0.#} °C" : Unit(fan?.TempWall," °C")),
                ("最小写入间隔",Unit(fan?.MinInterval,Loc.T(" 秒"))));
            var drives = s?.DiskInfo;
            var count = drives?.Count ?? 0;
            if (_diskUpdates?.Length != count)
            {
                _drives.Children.Clear();
                _disksTag.Text = count > 0 ? Loc.T($"{count} 块硬盘") : "";
                _diskUpdates = new Action<StatusDiskInfoItemDto>[count];
                if (count == 0)
                {
                    _drives.Children.Add(Note(Loc.T("暂无存储设备数据")));
                    return;
                }
                var maxColumns = Math.Min(count,3);
                var devices = new UniformGrid { Columns=maxColumns };
                devices.SizeChanged += (_,e) =>
                {
                    if (e.WidthChanged) devices.Columns = Math.Clamp((int)(e.NewSize.Width/335),1,maxColumns);
                };
                _drives.Children.Add(devices);
                for (int i=0;i<count;i++) _diskUpdates[i] = BuildDisk(devices,count);
            }
            for (int i=0;i<count;i++) _diskUpdates[i](drives![i]);
        }

        private static Action<StatusDiskInfoItemDto> BuildDisk(UniformGrid devices,int count)
        {
            var device = Column();
            device.Margin = new Thickness(count > 1 ? 6 : 0,4,count > 1 ? 6 : 0,0);
            devices.Children.Add(device);
            var title = Note("");
            title.FontWeight = FontWeights.Bold;
            title.FontSize = 14;
            title.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
            var health = Value("");
            health.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
            var serial = Note("");
            serial.Margin = new Thickness(8,0,12,0);
            serial.VerticalAlignment = VerticalAlignment.Center;
            serial.TextWrapping = TextWrapping.NoWrap;
            serial.TextTrimming = TextTrimming.CharacterEllipsis;
            var heading = Pair(count == 1 ? Row((1.45,title),(1,serial)) : title,health);
            device.Children.Add(heading);
            var usage = Note("");
            var fraction = Value("");
            fraction.SetResourceReference(TextBlock.ForegroundProperty,"WarnBrush");
            var bar = new ProgressBar { Height=6,Margin=new Thickness(1,0,1,10) };
            bar.SetResourceReference(Control.ForegroundProperty,"WarnBrush");
            bar.SetResourceReference(Control.TemplateProperty,"ConsoleProgress");
            var usedRow = Pair(usage,fraction);
            device.Children.Add(usedRow);
            device.Children.Add(bar);
            var cells = new UniformGrid { Columns=count == 1 ? 4 : 2 };
            Action<string?> Cell(string text)
            {
                var value = Note("");
                value.Margin = new Thickness(0,0,0,4);
                bool smart = text is "累计读取" or "累计写入" or "剩余寿命" or "可用备用块";
                value.FontWeight = FontWeights.SemiBold;
                value.SetResourceReference(TextBlock.ForegroundProperty,smart ? "Ok2Brush" : "TxtBrush");
                var key = Note(Loc.T(text));
                key.Margin = new Thickness(0,3,0,2);
                var cell = Well(Column(key,value));
                cell.MinHeight = 51;
                cell.Margin = new Thickness(1,2,1,2);
                if (smart) cell.SetResourceReference(Border.BackgroundProperty,"BgBrush");
                cells.Children.Add(cell);
                return data =>
                {
                    cell.Visibility = string.IsNullOrEmpty(data) ? Visibility.Collapsed : Visibility.Visible;
                    if (value.Text != data) value.Text = data ?? "";
                };
            }
            var medium = Cell("接口 / 介质");
            var temperature = Cell("磁盘温度");
            var firmware = Cell("固件");
            var volumes = Cell("卷");
            var reads = Cell("累计读取");
            var writes = Cell("累计写入");
            var life = Cell("剩余寿命");
            var spare = Cell("可用备用块");
            device.Children.Add(cells);
            return d =>
            {
                title.Text = string.Join("   ",new[]{Loc.T(d.Label),d.Model,Unit(d.SizeGb," GB")}.Where(x=>!string.IsNullOrEmpty(x)));
                health.Text = Loc.T(d.Health);
                serial.Text = d.Serial == null ? "" : Loc.T("序列号") + "  " + d.Serial;
                heading.ToolTip = serial.ToolTip = d.Serial;
                if (d is { UsedBytes:{} used,VolumeBytes:>0 })
                {
                    var ratio = used * 100d / d.VolumeBytes.Value;
                    usage.Text = Loc.T("已使用") + $"  {used/1073741824d:0.#} / {d.VolumeBytes/1073741824d:0.#} GB";
                    fraction.Text = $"{ratio:0.#}%";
                    bar.Value = ratio;
                    usedRow.Visibility = bar.Visibility = Visibility.Visible;
                }
                else usedRow.Visibility = bar.Visibility = Visibility.Collapsed;
                medium(string.Join(" · ",new[]{Loc.T(d.Bus),Loc.T(d.Media)}.Where(x=>!string.IsNullOrEmpty(x))));
                temperature(Unit(d.Temp," °C"));
                firmware(d.Firmware);
                volumes(string.Join(" ",d.Volumes ?? []));
                reads(d.ReadsGb is {} r ? SysView.Bytes(r) : null);
                writes(d.WritesGb is {} w ? SysView.Bytes(w) : null);
                life(Unit(d.Life,"%"));
                spare(Unit(d.Spare,"%"));
            };
        }
    }
}
