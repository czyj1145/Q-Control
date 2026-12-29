using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QControl.App.Http.Contract;

namespace QControl.App.Ui.Views;

internal sealed class TrendSurface : FrameworkElement
{
    private static readonly string[] Units = ["°C", "W", "%"];
    private readonly string[] _names = [Loc.IsEnglish ? "Temp" : Loc.T("温度"),Loc.T("功耗"),Loc.T("占用")];
    private readonly string[] _columns = [Loc.T("当前"),Loc.T("最低"),Loc.T("均值"),Loc.T("峰值")];
    private readonly Brush[] _colors = new Brush[6];
    private IReadOnlyList<HistoryPointsItemDto> _points = [];
    private readonly double?[][] _samples = new double?[6][];
    private readonly double[] _limits = [100,180,100];
    private readonly string[,] _stats = new string[6,3];
    private int _period = QControl.Core.History.HistoryWindow.DefaultSec;
    private double[] _positions = [];
    private int _count;
    // 每个文字位置最多保留一份绘制结果，动态读数变化时替换。
    private readonly Dictionary<Point,(string Text, Brush Brush, DrawingGroup Drawing)> _labels = new();
    private double _duration;
    private double? _cursor;
    private bool _locked;
    private int _drawnIndex = -1;
    private readonly TranslateTransform _cursorOffset = new();
    private DrawingGroup? _plot;
    private Size _plotSize;
    private double _plotDpi;
    private static readonly Typeface Font = new("Bahnschrift, Microsoft YaHei UI");
    private static readonly Typeface Strong = new(Font.FontFamily, FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

    internal void ResetPlot()
    {
        _labels.Clear();
        InvalidatePlot();
    }

    private void InvalidatePlot()
    {
        _plot = null;
        InvalidateVisual();
    }

    internal TrendSurface()
    {
        MinHeight = 206;

        ClipToBounds = true;
    }

    internal void SetPeriod(int seconds)
    {
        _period = seconds;
        _locked = false;
        _cursor = null;
        Rebuild();
    }

    internal void Update(HistoryDto? history)
    {
        if (ReferenceEquals(_points,history?.Points)) return;
        _points = history?.Points ?? [];
        Rebuild();
    }

    private static double? Read(HistoryPointsItemDto point,int series) => series switch
    {
        0 => point.CpuT, 1 => point.GpuT, 2 => point.CpuP, 3 => point.GpuP,
        4 => point.CpuUsage, _ => point.GpuUsage
    };

    private void Rebuild()
    {
        // 插电和电池供电的采样间隔不同，按时间戳裁剪和定位。
        int start = 0;
        var end = _points.LastOrDefault()?.T;
        if (end is double last)
            while (start < _points.Count && _points[start].T < last - _period) start++;
        int count = _points.Count - start;
        var first = count > 0 ? _points[start].T : null;
        var span = end - first;
        var timed = span > 0 && _points.Skip(start).All(p => p.T.HasValue);
        _duration = timed ? span.GetValueOrDefault() : Math.Max(0,count-1);
        _count = count;
        if (_positions.Length < count)
        {
            int capacity = (count + 31) & ~31;
            _positions = new double[capacity];
            for (int i=0;i<_samples.Length;i++) _samples[i] = new double?[capacity];
        }
        for (int i=0;i<count;i++)
            _positions[i] = timed ? Math.Clamp((_points[start+i].T - first).GetValueOrDefault() / _duration,0,1)
                : (double)i/Math.Max(1,count-1);
        for (var series=0;series<6;series++)
        {
            var values = _samples[series];
            double min = double.PositiveInfinity, max = double.NegativeInfinity, sum = 0;
            int n = 0;
            for (int i=0;i<count;i++)
            {
                values[i] = Read(_points[start+i],series);
                if (values[i] is not double v || !double.IsFinite(v)) continue;
                min = Math.Min(min,v);
                max = Math.Max(max,v);
                sum += v;
                n++;
            }
            _stats[series,0] = Reading(min,series);
            _stats[series,1] = Reading(n == 0 ? null : sum/n,series);
            _stats[series,2] = Reading(max,series);
        }
        InvalidatePlot();
    }

    internal static string Reading(double? value,int series) =>
        value is double v && double.IsFinite(v) ? v.ToString("0",CultureInfo.CurrentCulture) + Units[series/2] : "";
    private double PlotRight => ActualWidth - Math.Clamp(ActualWidth*.32,244,260);
    private double Left => ActualWidth < 640 ? 39 : 48;
    private const double Top = 25;

    private int SelectedIndex()
    {
        int selected = _count-1;
        if (_cursor is double cursor && selected > 0)
            for (int i=0;i<_count;i++)
                if (Math.Abs(_positions[i]-cursor) < Math.Abs(_positions[selected]-cursor)) selected = i;
        return selected;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        var x = e.GetPosition(this).X;
        Cursor = x >= Left && x <= PlotRight ? Cursors.Cross : Cursors.Arrow;
        if (_locked) return;
        var right = PlotRight;
        double? next = right > Left && x >= Left && x <= right ? (x-Left)/(right-Left) : null;
        if (_cursor == next) return;
        bool moving = _cursor.HasValue && next.HasValue;
        _cursor = next;
        // 在同一采样点的范围内移动时，只平移指示线。
        if (moving && SelectedIndex() == _drawnIndex) _cursorOffset.X = x;
        else InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        if (_locked || !_cursor.HasValue) return;
        _cursor = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        var p = e.GetPosition(this);
        if (p.X < Left || p.X > PlotRight || PlotRight <= Left) return;
        _cursor = (p.X-Left)/(PlotRight-Left);
        _locked = !_locked;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var right = PlotRight;
        if (right <= Left || ActualHeight <= Top) return;
        var width = right-Left;
        var h = (ActualHeight-Top)/3;

        var muted = (Brush)FindResource("DimBrush");
        var ink = (Brush)FindResource("TxtBrush");

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (_plotSize != RenderSize || _plotDpi != dpi) _labels.Clear();
        dc.DrawRectangle(Brushes.Transparent,null,new Rect(RenderSize));
        void Text(DrawingContext target,string value, double x,double y,Brush brush,bool alignRight=false,bool bold=false,bool center=false)
        {
            if (string.IsNullOrEmpty(value)) return;
            var slot = new Point(x,y);
            if (_labels.TryGetValue(slot,out var cached) && cached.Text == value && cached.Brush == brush)
            {
                target.DrawDrawing(cached.Drawing);
                return;
            }
            var text = new FormattedText(value,CultureInfo.CurrentUICulture,FlowDirection.LeftToRight,bold ? Strong : Font,bold ? 13 : 12,brush,dpi);
            var drawing = new DrawingGroup();
            using (var label = drawing.Open())
                label.DrawText(text,new Point(center ? x-text.Width/2 : alignRight ? x-text.Width : x,y));
            _labels[slot] = (value,brush,drawing);
            target.DrawDrawing(drawing);
        }
        var columnWidth = (ActualWidth-right-52)/4;
        double Col(int col) => right + 52 + columnWidth*(col+.5);
        void Cell(DrawingContext target,string text,int col,double y,Brush brush,bool bold=false)
            => Text(target,text,Col(col),y,brush,bold:bold,center:true);
        var length = (int)Math.Round(_duration);
        var selected = _drawnIndex = SelectedIndex();
        // 鼠标移动只重画读数和游标。采样、主题、尺寸和通道变化时重建底图。
        if (_plot == null || _plotSize != RenderSize || _plotDpi != dpi)
        {
            var grid = new Pen((Brush)FindResource("LineBrush"),1);
            // Each band stores CPU first, GPU second. Resolve again when the theme changes.
            _colors[0] = (Brush)FindResource("ConsoleRose");
            _colors[1] = (Brush)FindResource("ConsoleSky");
            _colors[2] = (Brush)FindResource("WarnBrush");
            _colors[3] = (Brush)FindResource("ConsoleViolet");
            _colors[4] = (Brush)FindResource("OkBrush");
            _colors[5] = (Brush)FindResource("AccBrush");
            var compact = h < 80 || width < 360;
            var separator = compact ? new Pen((Brush)FindResource("PanelBrush"),2.8) : null;
            var plot = new DrawingGroup();
            using var layer = plot.Open();
            Text(layer,$"−{length}s",Left,0,muted);
            Text(layer,$"−{length/2}s",Left+width/2,0,muted);
            Text(layer,Loc.T("现在"),right,0,muted,true);
            for (int col=1;col<4;col++)
            {
                var x = Math.Floor(Col(col)-columnWidth/2)+.5;
                layer.DrawLine(grid,new Point(x,1),new Point(x,ActualHeight-1));
                Cell(layer,_columns[col],col,0,muted);
            }
            for (int band=0;band<3;band++)
            {
                var y = Top+h*band;
                layer.DrawLine(grid,new Point(0,y),new Point(ActualWidth,y));
                Text(layer,_names[band],1,y+h/2-7,_colors[band*2],false,true);
                if (compact) layer.PushOpacity(.55);
                for (int step=0;step<5;step++)
                    layer.DrawLine(grid,new Point(Left+width*step/5,y),new Point(Left+width*step/5,y+h));
                int gridStep = compact ? 2 : 1;
                for (int step=gridStep;step<4;step+=gridStep)
                    layer.DrawLine(grid,new Point(Left,y+h*step/4),new Point(right,y+h*step/4));
                if (compact) layer.Pop();
                for (int channel=0;channel<2;channel++)
                {
                    var series = band*2+channel;
                    var color = _colors[series];
                    var values = _samples[series] ?? [];
                    var cy = y+h*(.35+.30*channel);
                    layer.DrawEllipse(color,null,new Point(right+12,cy),4,4);
                    Text(layer,channel==0?"CPU":"GPU",right+24,cy-7,ink,false,true);
                    if (_count == 0) continue;
                    for (int col=1;col<4;col++)
                        Cell(layer,_stats[series,col-1],col,cy-7,muted);
                    var path = new StreamGeometry();
                    var fill = new StreamGeometry();
                    using (var area = fill.Open())
                    using (var pen = path.Open())
                    {
                        bool started = false;
                        double last = Left;
                        void EndRun()
                        {
                            if (started) area.LineTo(new Point(last,y+h-5),false,false);
                            started = false;
                        }
                        for (int i=0;i<_count;i++)
                        {
                            if (values[i] is not double value || !double.IsFinite(value)) { EndRun(); continue; }
                            var p = new Point(Left+width*_positions[i],
                                y+h-5-(h-10)*Math.Clamp(value/_limits[band],0,1));
                            if (started) pen.LineTo(p,true,false);
                            else
                            {
                                pen.BeginFigure(p,false,false);
                                area.BeginFigure(new Point(p.X,y+h-5),true,true);
                            }
                            area.LineTo(p,false,false);
                            last = p.X;
                            started = true;
                        }
                        EndRun();
                    }
                    var tint = ((SolidColorBrush)color).Color;
                    layer.DrawGeometry(new LinearGradientBrush(Color.FromArgb(compact ? (byte)25 : (byte)58,tint.R,tint.G,tint.B),
                        Color.FromArgb(0,tint.R,tint.G,tint.B),90),null,fill);
                    if (separator != null && channel == 1)
                    {
                        layer.PushOpacity(.45);
                        layer.DrawGeometry(null,separator,path);
                        layer.Pop();
                    }
                    layer.DrawGeometry(null,new Pen(color,compact ? 1.5 : 1.7) { LineJoin = PenLineJoin.Round },path);
                }
            }
            _plot = plot;
            _plotSize = RenderSize;
            _plotDpi = dpi;
        }
        dc.DrawDrawing(_plot);
        Cell(dc,_cursor.HasValue ? Loc.T("选中") : _columns[0],0,0,muted);
        for (int series=0; selected >= 0 && series<6; series++)
        {
            if (_samples[series][selected] is not double value || !double.IsFinite(value)) continue;
            int band = series/2, channel = series%2;
            double y = Top+h*band;
            var reading = Reading(value,series);
            Cell(dc,reading,0,y+h*(.35+.30*channel)-7,ink,true);
            var point = new Point(Left+width*_positions[selected],y+h-5-(h-10)*Math.Clamp(value/_limits[band],0,1));
            dc.DrawEllipse(_colors[series],null,point,2.6,2.6);
        }
        if (_cursor is { } position)
        {
            _cursorOffset.X = Left+width*position;
            dc.PushTransform(_cursorOffset);
            dc.DrawLine(new Pen(muted,1),new Point(0,Top),new Point(0,ActualHeight));
            dc.Pop();
        }
    }
}
