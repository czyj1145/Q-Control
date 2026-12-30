using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using QControl.App.Http.Contract;

namespace QControl.App.Ui.Views;

internal sealed class TrendSurface : FrameworkElement
{
    private static readonly string[] Units = ["°C", "W", "%"];
    private readonly string[] _names = [Loc.IsEnglish ? "Temp" : Loc.T("温度"),Loc.T("功耗"),Loc.T("占用")];
    private readonly string[] _columns = [Loc.T("当前"),Loc.T("最低"),Loc.T("均值"),Loc.T("峰值")];
    private static readonly string[] ColorKeys = ["ConsoleRose", "ConsoleSky", "WarnBrush", "ConsoleViolet", "OkBrush", "AccBrush"];
    private readonly Pen[] _lines = new Pen[6];
    private readonly Brush[] _fills = new Brush[6];
    private readonly StreamGeometry?[] _paths = new StreamGeometry?[6];
    private Pen? _separator;
    private DrawingGroup? _grid;
    // 历史快照发布后不再修改。只保存可见区起点，绘图和悬停都读取同一份原始数据。
    private List<HistoryPointsItemDto>? _points;
    private int _start;
    private ReadOnlySpan<HistoryPointsItemDto> VisiblePoints => CollectionsMarshal.AsSpan(_points)[_start..];
    private readonly double[] _limits = [100,180,100];
    private readonly string[,] _stats = new string[6,3];
    private int _period = QControl.Core.History.HistoryWindow.DefaultSec;
    private double[] _positions = [];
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
        _grid = null;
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
        Rebuild(default);
    }

    internal void Update(HistoryDto? history)
    {
        if (ReferenceEquals(_points,history?.Points)) return;
        var previous = VisiblePoints;
        _points = history?.Points;
        Rebuild(previous);
    }

    private static double? Read(HistoryPointsItemDto point,int series) => series switch
    {
        0 => point.CpuT, 1 => point.GpuT, 2 => point.CpuP, 3 => point.GpuP,
        4 => point.CpuUsage, _ => point.GpuUsage
    };

    private void Rebuild(ReadOnlySpan<HistoryPointsItemDto> previous)
    {
        // 插电和电池供电的采样间隔不同，按时间戳裁剪和定位。
        ReadOnlySpan<HistoryPointsItemDto> points = CollectionsMarshal.AsSpan(_points);
        _start = 0;
        var end = points.IsEmpty ? null : points[^1].T;
        if (end is double last)
            while (_start < points.Length && points[_start].T < last - _period) _start++;
        points = points[_start..];
        int count = points.Length;
        var first = points.IsEmpty ? null : points[0].T;
        var span = end - first;
        bool timed = span > 0;
        for (int i = 1; timed && i < count - 1; i++)
            timed = points[i].T.HasValue;
        _duration = timed ? span.GetValueOrDefault() : Math.Max(0,count-1);
        // 新增采样不一定改变每条曲线。只在所有横坐标相同时逐路比较，复用已有的冻结路径。
        bool samePositions = count > 0 && previous.Length == count;
        if (_positions.Length < count)
            _positions = new double[(count + 31) & ~31];
        for (int i=0;i<count;i++)
        {
            var x = timed ? Math.Clamp((points[i].T - first).GetValueOrDefault() / _duration,0,1)
                : (double)i/Math.Max(1,count-1);
            if (_positions[i] != x) samePositions = false;
            _positions[i] = x;
        }
        for (var series=0;series<6;series++)
        {
            bool unchanged = samePositions && _paths[series] != null;
            double min = double.PositiveInfinity, max = double.NegativeInfinity, sum = 0;
            int n = 0;
            for (int i=0;i<count;i++)
            {
                var sample = Read(points[i],series);
                if (unchanged && sample != Read(previous[i],series)) unchanged = false;
                if (sample is not double v || !double.IsFinite(v)) continue;
                min = Math.Min(min,v);
                max = Math.Max(max,v);
                sum += v;
                n++;
            }
            if (unchanged) continue;
            _paths[series] = null;
            _stats[series,0] = Reading(min,series);
            _stats[series,1] = Reading(n == 0 ? null : sum/n,series);
            _stats[series,2] = Reading(max,series);
        }
        InvalidatePlot();
    }

    internal static string Reading(double? value,int series) =>
        value is double v && double.IsFinite(v) ? $"{v:0}{Units[series/2]}" : "";
    private double PlotRight => ActualWidth - Math.Clamp(ActualWidth*.32,244,260);
    private double Left => ActualWidth < 640 ? 39 : 48;
    private const double Top = 25;

    private int SelectedIndex()
    {
        int count = VisiblePoints.Length;
        int selected = count-1;
        if (_cursor is double cursor && selected > 0)
            for (int i=0;i<count;i++)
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

    // 填充和描边共用一条路径。每段单独回到基线，避免跨过缺失读数连线。
    private StreamGeometry BuildPath(int series, double width, double y, double height)
    {
        var points = VisiblePoints;
        var left = Left;
        var baseline = y + height - 5;
        var limit = _limits[series / 2];
        var path = new StreamGeometry();
        using (var pen = path.Open())
        {
            double? lastX = null;
            for (int i = 0; i < points.Length; i++)
            {
                if (Read(points[i], series) is not double value || !double.IsFinite(value))
                {
                    if (lastX.HasValue) pen.LineTo(new Point(lastX.Value, baseline), false, false);
                    lastX = null;
                    continue;
                }
                var x = left + width * _positions[i];
                if (!lastX.HasValue) pen.BeginFigure(new Point(x, baseline), true, false);
                double py = baseline - (height - 10) * Math.Clamp(value / limit, 0, 1);
                pen.LineTo(new Point(x, py), lastX.HasValue, false);

                // 水平连续段只送首尾两个顶点。统计和悬停仍使用完整采样，缺测或时间倒退即断开合并。
                int start = i;
                while (i + 1 < points.Length && _positions[i + 1] >= _positions[i] &&
                    Read(points[i + 1], series) == value) i++;
                if (i != start)
                {
                    x = left + width * _positions[i];
                    pen.LineTo(new Point(x, py), true, false);
                }
                lastX = x;
            }
            if (lastX.HasValue) pen.LineTo(new Point(lastX.Value, baseline), false, false);
        }
        path.Freeze();
        return path;
    }

    private void DrawSeries(DrawingContext layer, int series, double width, double y, double height)
    {
        var path = _paths[series] ??= BuildPath(series, width, y, height);
        layer.DrawGeometry(_fills[series], null, path);
        if (_separator != null && series % 2 == 1)
        {
            layer.PushOpacity(.45);
            layer.DrawGeometry(null, _separator, path);
            layer.Pop();
        }
        layer.DrawGeometry(null, _lines[series], path);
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
        if (_plotSize != RenderSize || _plotDpi != dpi)
        {
            Array.Clear(_paths);
            _labels.Clear();
            _grid = _plot = null;
            _plotSize = RenderSize;
            _plotDpi = dpi;
        }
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
        // 网格、图例和笔刷只依赖布局、DPI 和主题。时间范围及统计值随采样更新。
        if (_grid == null)
        {
            var grid = new Pen((Brush)FindResource("LineBrush"),1);
            var compact = h < 80 || width < 360;
            _separator = compact ? new Pen((Brush)FindResource("PanelBrush"),2.8) : null;
            for (int series = 0; series < ColorKeys.Length; series++)
            {
                var color = (SolidColorBrush)FindResource(ColorKeys[series]);
                _lines[series] = new Pen(color,compact ? 1.5 : 1.7) { LineJoin = PenLineJoin.Round };
                var tint = color.Color;
                _fills[series] = new LinearGradientBrush(Color.FromArgb(compact ? (byte)25 : (byte)58,tint.R,tint.G,tint.B),
                    Color.FromArgb(0,tint.R,tint.G,tint.B),90);
                _fills[series].Freeze();
            }
            var background = new DrawingGroup();
            using var layer = background.Open();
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
                Text(layer,_names[band],1,y+h/2-7,_lines[band*2].Brush,false,true);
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
                    var cy = y+h*(.35+.30*channel);
                    layer.DrawEllipse(_lines[series].Brush,null,new Point(right+12,cy),4,4);
                    Text(layer,channel==0?"CPU":"GPU",right+24,cy-7,ink,false,true);
                }
            }
            _grid = background;
        }
        dc.DrawDrawing(_grid);
        var points = VisiblePoints;
        if (_plot == null)
        {
            var plot = new DrawingGroup();
            using var layer = plot.Open();
            var length = (int)Math.Round(_duration);
            Text(layer,$"−{length}s",Left,0,muted);
            Text(layer,$"−{length/2}s",Left+width/2,0,muted);
            for (int band=0;band<3 && !points.IsEmpty;band++)
            {
                var y = Top+h*band;
                for (int channel=0;channel<2;channel++)
                {
                    var series = band*2+channel;
                    var cy = y+h*(.35+.30*channel);
                    for (int col=1;col<4;col++)
                        Cell(layer,_stats[series,col-1],col,cy-7,muted);
                    DrawSeries(layer, series, width, y, h);
                }
            }
            _plot = plot;
        }
        dc.DrawDrawing(_plot);
        var selected = _drawnIndex = SelectedIndex();
        Cell(dc,_cursor.HasValue ? Loc.T("选中") : _columns[0],0,0,muted);
        for (int series=0; selected >= 0 && series<6; series++)
        {
            if (Read(points[selected],series) is not double value || !double.IsFinite(value)) continue;
            int band = series/2, channel = series%2;
            double y = Top+h*band;
            var reading = Reading(value,series);
            Cell(dc,reading,0,y+h*(.35+.30*channel)-7,ink,true);
            var point = new Point(Left+width*_positions[selected],y+h-5-(h-10)*Math.Clamp(value/_limits[band],0,1));
            dc.DrawEllipse(_lines[series].Brush,null,point,2.6,2.6);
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
