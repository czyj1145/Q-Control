using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Media;

namespace QControl.App.Ui.Controls;

/// <summary>曲线上的一个点（温度 °C → 占空比 %）。</summary>
internal readonly record struct CurvePt(double T, int D);

/// <summary>
/// 风扇曲线画布：画曲线 + 拖点编辑。
///
/// 绘制顺序（下层压上层），别乱：
///   网格与刻度 → 转速下限虚线 → 温度保护墙（红带 + 虚线 + 标签）→ 折线 → 点 →
///   当前温度竖虚线 + 交点 → 拖动时的数值气泡。
///
/// 拖点规则：温度夹在**左右邻点之间**，保持单调 —— 否则一拖过头排序就会
/// 把索引打乱，正在拖的那个点直接"丢手"。
///
/// ⚠️ 必须自己画一块背景矩形：FrameworkElement 没有背景就不收鼠标事件。
/// ⚠️ 配色不在这里硬编码：全部读 <see cref="UiTheme.Palette"/>，换主题由宿主调
///    <see cref="RefreshTheme"/> 丢弃网格与保护墙的缓存并触发重绘。
/// </summary>
internal sealed class CurveEditor : FrameworkElement
{
    /// <summary>
    /// 画布温度下限必须和后端曲线一致：后端曲线从 30°C 起（30/40/…/100 共 8 点）。
    /// 这里若写成 40，30°C 那个点会被 ClampT 钳到 40、与已有的 40°C 点合并 ——
    /// 表现就是画布只画 7 个点、下方输入框却有 8 行，且点一次「加点」后 30°C 点被
    /// 永久合并掉（8 变 7）。改这个常量时务必回看后端 fan curve 的温度范围。
    /// </summary>
    public const double TMin = 30;
    public const double TMax = 100;

    private IReadOnlyList<CurvePt> _points = [];
    private CurvePt[] _drawnPoints = [];
    private double? _tempNow;
    private int? _dutyNow;
    private bool _running;
    private int _floor = 30;
    private double? _wall;
    private bool _protecting;
    private int? _drag;
    private int? _selected;
    private DrawingGroup? _backdrop;
    private (Plot Axes, double Dpi, UiPalette Palette, int Floor, double? Wall, bool Protecting, bool Rounded) _backdropKey;

    public CurveEditor()
    {
        // 可访问性：键盘可聚焦；方向键移动选中点，PageUp/PageDown 切换选中的点。
        Focusable = true;
        KeyboardNavigation.SetIsTabStop(this, true);
        AutomationProperties.SetName(this, "Fan curve editor");
        AutomationProperties.SetHelpText(this,
            "Left/Right: temperature, Up/Down: duty, PageUp/PageDown: select point");
    }

    /// <summary>点位被拖动。参数 true = 松手（该落盘了），false = 拖动中（只更新界面/防抖）。</summary>
    public event Action<bool>? Changed;

    private static readonly Typeface Face =
        new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal,
            FontWeights.Medium, FontStretches.Normal);

    private string _fanKind = "";

    public void SetData(IReadOnlyList<CurvePt> points, double? tempNow, int? dutyNow,
                        bool running, int floor, double? wall, bool protecting, string fanKind = "")
    {
        // 编辑器始终指向最新可编辑列表。独立比较上一次绘制的值，捕获原地编辑。
        _points = points;
        if (_fanKind == fanKind && _tempNow == tempNow && _dutyNow == dutyNow && _running == running &&
            _floor == floor && _wall == wall && _protecting == protecting &&
            _drawnPoints.Length == points.Count && _drawnPoints.SequenceEqual(points)) return;
        _fanKind = fanKind;
        _tempNow = tempNow;
        _dutyNow = dutyNow;
        _running = running;
        _floor = floor;
        _wall = wall;
        _protecting = protecting;
        InvalidateVisual();
    }

    public void RefreshTheme()
    {
        _backdrop = null;
        InvalidateVisual();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        InvalidateVisual();
    }

    /// <summary>
    /// ⚠️ 自定义 OnRender 的元素**不会**因为尺寸变化自动重画：WPF 只在属性/数据变化时
    /// 重跑 OnRender，纯 RenderSize 变化沿用上一趟画好的图形（坐标是旧的）。
    /// 表现就是"曲线画到画布外面去了 / 折线被压成一条"。这一行不能删。
    /// </summary>
    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        InvalidateVisual();
    }

    /// <summary>拖动中改的是同一份列表里的元素（调用方持有 List，见 <see cref="CurvePt"/> 是 record struct）。</summary>
    private bool Mutable => _points is List<CurvePt>;

    /// <summary>
    /// 正在拖点（鼠标已捕获、未松开）。保存响应回来、轮询覆盖本地前都要问它：
    /// 拖到一半把编辑器手里的列表换成新对象，正在拖的点会因服务端去重/排序换下标而跳走
    /// —— 这就是"还没拖完就自动保存并回弹"的半条根因。
    /// </summary>
    public bool IsDragging => _drag is not null;

    // ---------------------------------------------------------------- 坐标换算
    internal IReadOnlyList<IReadOnlyList<CurvePt>> Comparisons { get; set; } = [];

    // 新版多留一格低温区用于读图，实际编辑的下限仍由 TMin 和转速下限控制。
    // 绘制、命中与拖动共用同一份坐标变换。
    private readonly record struct Plot(double W, double H, double X0, double X1,
        double Y0, double Y1, double StartTemp, int StartDuty)
    {
        public double Temperature(double x) => StartTemp + (x - X0) / Math.Max(1, X1 - X0) * (TMax - StartTemp);
        public double Duty(double y) => StartDuty + (Y1 - y) / Math.Max(1, Y1 - Y0) * (100 - StartDuty);
    }

    private Plot Axes()
    {
        var w = Math.Max(1, ActualWidth);
        var h = Math.Max(1, ActualHeight);
        return new Plot(w,h,Math.Min(40,w*.1),w-16,38,h-36,20,_floor >= 20 ? 20 : 0);
    }

    private static double XOf(in Plot a, double t)
        => a.X0 + (Math.Round(Math.Clamp(double.IsFinite(t) ? t : TMin,a.StartTemp,TMax)) - a.StartTemp)
            / (TMax - a.StartTemp) * (a.X1 - a.X0);

    private static double YOf(in Plot a, double d)
        => a.Y1 - (ClampD(d, a.StartDuty) - a.StartDuty) / (100.0 - a.StartDuty) * (a.Y1 - a.Y0);

    private static double ClampT(double v) => double.IsFinite(v)
        ? Math.Round(Math.Max(TMin, Math.Min(TMax, v)))
        : TMin;

    private static int ClampD(double v, int floor)
        => (int)Math.Round(Math.Max(floor, Math.Min(100, double.IsFinite(v) ? v : floor)));

    // ---------------------------------------------------------------- 绘制

    // 温度和占空比频繁变化，网格刻度与保护墙只依赖布局、主题和阈值。
    private DrawingGroup BuildBackdrop(Plot a, UiPalette p, double dpi)
    {
        var drawing = new DrawingGroup();
        using var dc = drawing.Open();

        var grid = Frozen(p.Line);
        var label = Frozen(p.Dim);
        var floorBrush = Frozen(p.Ok);
        var wallBrush = Frozen(p.Hot);

        // 背景也是鼠标事件的命中区，直接跟随当前预设。
        var bg = Frozen(p.Panel);
        var frame = new Rect(0.5, 0.5, Math.Max(0, a.W - 1), Math.Max(0, a.H - 1));
        var radius = UiTheme.Rounded ? 10 : 0;
        dc.DrawRoundedRectangle(bg, new Pen(grid, 1), frame,radius,radius);

        // ---- 网格 ----
        var gridPen = new Pen(grid, 1);
        var step = 20;
        for (var t = a.StartTemp; t <= TMax; t += step)
        {
            var x = XOf(a, t);
            dc.DrawLine(gridPen, new Point(x, a.Y0), new Point(x, a.Y1));
            dc.DrawText(Text(((int)t).ToString(CultureInfo.InvariantCulture) + "°", 10, label, dpi),
                new Point(x - 8, a.H - 24));
        }
        dc.DrawText(Text(Loc.T("占空比") + " %",11,label,dpi),new Point(11,10));
        for (var d = a.StartDuty; d <= 100; d += 20)
        {
            var y = YOf(a, d);
            dc.DrawLine(gridPen, new Point(a.X0, y), new Point(a.X1, y));
            dc.DrawText(Text(d.ToString(CultureInfo.InvariantCulture), 10, label, dpi),
                new Point(10,y-7));
        }

        // ---- 转速下限：曲线不会比它更低，画出来"拖不下去"才有解释 ----
        if (_floor > 0)
        {
            var y = YOf(a, _floor);
            var pen = new Pen(floorBrush, 1) { DashStyle = new DashStyle([4, 4], 0) };
            dc.DrawLine(pen, new Point(a.X0, y), new Point(a.X1, y));
        }

        // ---- 温度保护墙：红带 + 虚线；触发时整带加深、标签改"保护中" ----
        if (_wall is { } wall && wall >= TMin && wall <= TMax)
        {
            var wx = XOf(a, wall);
            var fill = new SolidColorBrush(Color.FromArgb(
                (byte)(_protecting ? 0x2e : 0x12), p.Hot.R, p.Hot.G, p.Hot.B));
            fill.Freeze();
            dc.DrawRectangle(fill, null,
                new Rect(wx, a.Y0, Math.Max(0, a.X1 - wx), Math.Max(0, a.Y1 - a.Y0)));
            var pen = new Pen(wallBrush, 1) { DashStyle = new DashStyle([5, 3], 0) };
            dc.DrawLine(pen, new Point(wx, a.Y0), new Point(wx, a.Y1));

            var text = (_protecting ? Loc.T("保护中 ") : Loc.T("保护墙 "))
                       + ((int)wall).ToString(CultureInfo.InvariantCulture) + "°";
            var caption = Text(text + "C", 11, wallBrush, dpi);
            dc.DrawText(caption, new Point(a.X1 - caption.Width,10));
        }
        return drawing;
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (_drawnPoints.Length != _points.Count) _drawnPoints = new CurvePt[_points.Count];
        for (int i=0;i<_points.Count;i++) _drawnPoints[i] = _points[i];
        var a = Axes();
        var p = UiTheme.EffectivePalette;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var key = (a, dpi, p, _floor, _wall, _protecting, UiTheme.Rounded);
        if (_backdrop == null || _backdropKey != key)
        {
            _backdrop = BuildBackdrop(a, p, dpi);
            _backdrop.Freeze();
            _backdropKey = key;
        }
        dc.DrawDrawing(_backdrop);

        var line = p.Graphite && _fanKind is "cpu" or "gpu"
            ? (SolidColorBrush)FindResource(_fanKind == "cpu" ? "CpuMeterBrush" : "GpuMeterBrush")
            : Frozen(p.Acc);
        var point = line;
        var temp = Frozen(p.Warn);
        var dragColor = temp;

        if (Comparisons.Count > 0)
        {
            var reference = new Pen(Frozen(p.Dim),1.25) { DashStyle = new DashStyle([4,4],0) };
            dc.PushOpacity(.65);
            foreach (var curve in Comparisons)
                for (var i=1; i<curve.Count; i++)
                    dc.DrawLine(reference,
                        new Point(XOf(a,curve[i-1].T),YOf(a,curve[i-1].D)),
                        new Point(XOf(a,curve[i].T),YOf(a,curve[i].D)));
            dc.Pop();
        }

        if (_points.Count == 0)
        {
            DrawTempCross(dc, a, temp, dpi);
            return;
        }

        // ---- 折线 ----
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(new Point(XOf(a, _points[0].T), YOf(a, _points[0].D)), false, false);
            for (var i = 1; i < _points.Count; i++)
                ctx.LineTo(new Point(XOf(a, _points[i].T), YOf(a, _points[i].D)), true, false);
        }
        geo.Freeze();
        {
            var area = new StreamGeometry();
            using (var ctx = area.Open())
            {
                ctx.BeginFigure(new Point(XOf(a,_points[0].T),a.Y1),true,true);
                foreach (var sample in _points)
                    ctx.LineTo(new Point(XOf(a,sample.T),YOf(a,sample.D)),false,false);
                ctx.LineTo(new Point(XOf(a,_points[^1].T),a.Y1),false,false);
            }
            dc.DrawGeometry(new LinearGradientBrush(line.Color,Colors.Transparent,90) { Opacity = .23 },null,area);
        }
        dc.DrawGeometry(null, new Pen(line, 2.2), geo);

        // ---- 点（拖动中的那个放大 + 换色） ----
        for (var i = 0; i < _points.Count; i++)
        {
            var dragging = i == _drag;
            var brush = dragging ? dragColor : point;
            var at = new Point(XOf(a, _points[i].T), YOf(a, _points[i].D));
            DrawMarker(dc, brush, null, at, dragging ? 6 : 4);
            if (i == _selected && IsKeyboardFocused)
                DrawMarker(dc, null, new Pen(line, 1.5), at, 8);
        }

        DrawTempCross(dc, a, temp, dpi);

        // ---- 拖动时的数值气泡（跟着点走，左右夹在画布里） ----
        if (_drag is { } di && di < _points.Count)
        {
            var pt = _points[di];
            var text = ((int)pt.T).ToString(CultureInfo.InvariantCulture) + "°C → "
                       + pt.D.ToString(CultureInfo.InvariantCulture) + "%";
            var ft = Text(text, 11, dragColor, dpi);
            var w = ft.Width + 12;
            var x = XOf(a, pt.T);
            var y = YOf(a, pt.D);
            var bx = Math.Max(2, Math.Min(a.W - w - 2, x - w / 2));

            // 气泡默认挂在点上方 26px。⚠️ 但点被拖到 100% 时 y 就是 Y0(=8)，上方根本放不下：
            // 原来无条件 `y - 26` 再夹到 2，于是气泡**正好压在点上**——拖动中不透明的气泡把
            // 圆点整个盖住，用户看到的就是"拉到 100% 圆点不见了/被遮挡"（2026-10-24 报障）。
            // 顶部放不下就翻到点下方（点半径最大 6 + 6 间隙），底部再夹一次防止矮画布溢出。
            var by = y - 26;
            if (by < 2) by = y + 12;
            by = Math.Min(by, Math.Max(2, a.H - 20));

            var bgBrush = Frozen(p.Panel);

            var radius = UiTheme.Rounded ? 6 : 0;
            dc.DrawRoundedRectangle(bgBrush, new Pen(dragColor, 1), new Rect(bx, by, w, 18), radius, radius);
            dc.DrawText(ft, new Point(bx + 6, by + 2));
        }
    }

    /// <summary>当前温度竖虚线 + 交点（运行中取实测占空比，否则取曲线插值）。</summary>
    internal static void DrawMarker(DrawingContext dc, Brush? fill, Pen? pen, Point center, double radius)
    {
        if (UiTheme.Rounded)
            dc.DrawEllipse(fill, pen, center, radius, radius);
        else
            dc.DrawRectangle(fill, pen, new Rect(center.X - radius, center.Y - radius, 2 * radius, 2 * radius));
    }

    private void DrawTempCross(DrawingContext dc,
                               in Plot a,
                               Brush temp, double dpi)
    {
        if (_tempNow is not { } t) return;
        var x = XOf(a, t);
        var pen = new Pen(temp, 1) { DashStyle = new DashStyle([4, 3], 0) };
        dc.DrawLine(pen, new Point(x, a.Y0), new Point(x, a.Y1));

        var d = _running && _dutyNow is { } now ? now : DutyAt(t);
        DrawMarker(dc, temp, null, new Point(x, YOf(a, d)), 3.5);
    }

    private int DutyAt(double t)
    {
        if (_points.Count == 0) return ClampD(60, _floor);
        var sorted = _points.OrderBy(p => p.T).ToList();
        if (t <= sorted[0].T) return sorted[0].D;
        var last = sorted[^1];
        if (t >= last.T) return last.D;
        for (var i = 1; i < sorted.Count; i++)
        {
            var lo = sorted[i - 1];
            var hi = sorted[i];
            if (lo.T <= t && t <= hi.T)
            {
                var k = (t - lo.T) / Math.Max(1, hi.T - lo.T);
                return (int)Math.Round(lo.D + (hi.D - lo.D) * k);
            }
        }
        return last.D;
    }

    private static FormattedText Text(string text, double size, Brush brush, double dpi) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, brush, dpi);

    private static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    // ---------------------------------------------------------------- 拖点

    internal Point ToCanvas(CurvePt point)
    {
        var a = Axes();
        return new Point(XOf(a,point.T),YOf(a,point.D));
    }

    internal CurvePt FromCanvas(Point at, double lo, double hi)
    {
        var a = Axes();
        return new CurvePt(ClampT(Math.Max(lo, Math.Min(hi, a.Temperature(at.X)))),
            ClampD(a.Duty(at.Y), _floor));
    }

    private int Nearest(Point at)
    {
        if (_points.Count == 0) return -1;
        var best = -1;
        var bestD = 16.0;                    // 判定半径 16 CSS px（与 Web 同值）
        for (var i = 0; i < _points.Count; i++)
        {
            var d = (ToCanvas(_points[i]) - at).Length;
            if (d < bestD)
            {
                bestD = d;
                best = i;
            }
        }
        return best;
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        if (!Mutable) return;
        var index = Nearest(e.GetPosition(this));
        if (index < 0) return;               // 没点到点：不拦截（保持外层可滚动）
        _drag = index;
        _selected = index;
        Focus();
        CaptureMouse();
        Cursor = Cursors.SizeAll;
        e.Handled = true;
        InvalidateVisual();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (_drag is not { } index || !Mutable || index >= _points.Count)
        {
            Cursor = Nearest(e.GetPosition(this)) >= 0 ? Cursors.Hand : Cursors.Cross;
            return;
        }

        var at = e.GetPosition(this);

        // 温度夹在左右邻点之间（curl 式单调保护），占空比不低于转速下限
        var lo = TMin;
        var hi = TMax;
        if (index > 0) lo = Math.Max(lo, _points[index - 1].T);
        if (index < _points.Count - 1) hi = Math.Min(hi, _points[index + 1].T);

        var (t,d) = FromCanvas(at,lo,hi);

        if (Math.Abs(_points[index].T - t) < 0.0001 && _points[index].D == d) return;

        ((List<CurvePt>)_points)[index] = new CurvePt(t, d);
        InvalidateVisual();
        Changed?.Invoke(false);
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (_drag is null) return;
        _drag = null;
        ReleaseMouseCapture();
        Cursor = Cursors.Cross;
        InvalidateVisual();
        Changed?.Invoke(true);
    }

    /// <summary>
    /// 捕获被系统抢走（Alt+Tab / Win 键 / UAC 弹窗 / 任务栏预览 / 触摸板手势）时，
    /// `OnMouseLeftButtonUp` **永远不会再来** —— 不在这里收尾的话 `_drag` 会一直是那个下标：
    ///   · `IsDragging` 恒 true ⇒ `<c>CoolView</c>` 的「拖动中不跟随后端」闸门永久生效，
    ///     曲线再也不随温度/切档刷新；
    ///   · `apply_now` 再也发不出去 ⇒ 保存只落盘不生效；
    ///   · 鼠标没按下时在画布上移动也会继续改点。
    /// 当作一次松手处理（`Changed(true)` 让外层 Normalize + 落盘）。
    /// </summary>
    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        InvalidateVisual();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (!Mutable || _points.Count == 0) return;

        if (_selected is null || _selected < 0 || _selected >= _points.Count) _selected = 0;
        var i = _selected.Value;

        double dt = 0;
        var dd = 0;
        switch (e.Key)
        {
            case Key.PageUp:
                _selected = (i - 1 + _points.Count) % _points.Count;
                InvalidateVisual();
                e.Handled = true;
                return;
            case Key.PageDown:
                _selected = (i + 1) % _points.Count;
                InvalidateVisual();
                e.Handled = true;
                return;
            case Key.Left: dt = -1; break;
            case Key.Right: dt = 1; break;
            case Key.Up: dd = 5; break;
            case Key.Down: dd = -5; break;
            default: return;
        }

        var lo = i > 0 ? Math.Max(TMin, _points[i - 1].T) : TMin;
        var hi = i < _points.Count - 1 ? Math.Min(TMax, _points[i + 1].T) : TMax;
        var pt = _points[i];
        var nt = Math.Clamp(Math.Round(pt.T + dt), lo, hi);
        var nd = Math.Clamp(pt.D + dd, Math.Max(0, _floor), 100);
        if (Math.Abs(nt - pt.T) < 0.0001 && nd == pt.D)
        {
            e.Handled = true;
            return;
        }
        ((List<CurvePt>)_points)[i] = new CurvePt(nt, nd);
        InvalidateVisual();
        Changed?.Invoke(true);
        e.Handled = true;
    }

    protected override void OnLostMouseCapture(MouseEventArgs e)
    {
        base.OnLostMouseCapture(e);
        if (_drag is null) return;
        _drag = null;
        Cursor = Cursors.Cross;
        InvalidateVisual();
        Changed?.Invoke(true);
    }
}
