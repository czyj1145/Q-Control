using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using QControl.App.Http.Contract;
using QControl.Core.History;

namespace QControl.App.Ui.Controls;

/// <summary>
/// 历史曲线：折线 + 悬停提示。
///
/// 六条线共用一张图，各自有满量程（温度 100°C / 风扇由 <see cref="SetRpmScale"/> 传入 /
/// 功耗 180W），所以**不能**用统一坐标轴 —— 每条的取值都先除自己的 max，再映射到同一块画布高度。
///
/// ⚠️ 风扇刻度必须与散热页的 <see cref="FanDial"/> 同源（`/api/status.fan_rpm_scale`），
///    否则同一路转速在圈上按 5000 画、在曲线上按写死的 6000 画，图例还明写着 6000RPM。
///
/// ⚠️ 六条 = CPU 温度 / GPU 温度 / **CPU 风扇 / GPU 风扇** / CPU 功耗 / GPU 功耗。
///    风扇是两条：`fan` = fan1 = CPU 风扇、`fan2` = GPU 风扇 —— 只画一条的话
///    看不出画的是哪一个。
///
/// 几处必须照做的细节（别凭感觉调）：
///   · 网格 y = 10 + i*(H-30)/rows，rows = H&lt;120 ? 2 : 4；
///   · X 按**真实时间戳**映射（见 <see cref="Axis"/>），不再是 i/(N-1) 均匀铺开；
///     只有 ts 全缺/全相同时才退回索引轴；
///   · 画之前先过 <see cref="HistoryDrawSmoother"/>：分桶均值 + 轻 EMA 只作用于画布，
///     悬停提示与 CSV 仍读原始点；缺数据的段按原始点逐点画，断线语义不丢；
///   · 缺数据的点 **断开**（独显直连时没有 GPU 温度，连线跨过去就是假数据）；
///   · 悬停钉的是采样点的**绝对时间戳**，不是下标也不是相对偏移 —— 窗口按时间裁剪、
///     点数随采样间隔（1.0~1.9 秒）变，两种下标每帧都会指向别的采样点；
///   · 提示框默认放右、放不下翻左、再夹进画布。
///
/// ⚠️ 为什么不用 LiveCharts/ScottPlot：一个折线图不值得再进一个 NuGet 依赖（项目零依赖），
///    而且这图要的"暗/亮两套配色 + 中文提示框"用原生 DrawingContext 就够。
/// ⚠️ 必须自己画一块透明底矩形，否则 FrameworkElement 没有背景、鼠标事件打不进来（悬停会失效）。
/// </summary>
internal sealed class HistoryChart : FrameworkElement
{
    /// <summary>
    /// 一条线：取值器 + 满量程 + 暗/亮两套颜色 + 提示框里的名字与格式。
    ///
    /// <paramref name="Dash"/> 只给 GPU 风扇用：本机两个风扇常年只差几十 RPM，
    /// 两条实线会完全叠在一起、看不出有两条。画成虚线（4 实 3 空）后，重合处
    /// 是"绿底上透出青点"，才真的能看出是两路。⚠️ 两路的 dash 参数必须一致（4 实 3 空）。
    /// </summary>
    private sealed record Series(
        string Key,
        double Max,
        Color Dark,
        Color Light,
        string Label,
        Func<double, string> Format,
        Func<HistorySample, double?> Pick,
        double[]? Dash = null);

    // 顺序 = 图例顺序 = 提示框行顺序
    private readonly Series[] SeriesList =
    [
        new("cpu_t", 100, Hex("#4dd6ff"), Hex("#0f86cc"), Loc.T("CPU 温度"),
            v => Math.Round(v) + " °C", p => RoundLong(p.CpuT)),
        new("gpu_t", 100, Hex("#7c5cff"), Hex("#6a45f0"), Loc.T("GPU 温度"),
            v => Math.Round(v) + " °C", p => RoundLong(p.GpuT)),
        // ⚠️ 「风扇」改叫「CPU 风扇」：散热页两个图案、曲线编辑器两条曲线都按
        //    CPU/GPU 分路（UFA1/UFA2），这里写「风扇」是唯一没跟上的一处。
        //    色号与 UiPalette.Ok / 图例 OkBrush 同源（暗 #39d98a / 亮 #12a05c）。
        new("fan", 5000, Hex("#39d98a"), Hex("#12a05c"), Loc.T("CPU 风扇"),
            v => Math.Round(v) + " RPM", p => RoundLong(p.Fan)),
        new("fan2", 5000, Hex("#2dd4bf"), Hex("#0f8f86"), Loc.T("GPU 风扇"),
            v => Math.Round(v) + " RPM", p => RoundLong(p.Fan2), Dash: [4, 3]),
        new("cpu_p", 180, Hex("#ff5c6c"), Hex("#d63a4c"), Loc.T("CPU 功耗"),
            v => v.ToString("F1", CultureInfo.InvariantCulture) + " W", p => p.CpuP),
        new("gpu_p", 180, Hex("#ffb547"), Hex("#b0700a"), Loc.T("GPU 功耗"),
            v => v.ToString("F1", CultureInfo.InvariantCulture) + " W", p => p.GpuP),
    ];

    private static readonly Typeface Face =
        new(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal,
            FontWeights.Medium, FontStretches.Normal);

    private readonly List<HistorySample> _samples = [];
    private readonly List<HistorySample> _smoothed = [];
    private readonly StreamGeometry?[] _curves;
    private Size _plotSize;
    private IReadOnlyList<HistoryPointsItemDto>? _points;
    // 悬停锚点 = 采样点的绝对时间戳（秒）。不能用「距最新点第 N 个」：缓冲按时间裁剪、
    // 点数随采样间隔抖动，偏移不变时每帧指向的是不同的采样点 —— 表现为白线往右爬、
    // 「N 秒前」却不动、读数乱跳（2026-12-03 实机复现）。
    private double? _hoverT;
    private Point _hoverAt;
    private bool _light;
    private int _rpmMax = 5000;          // 与 FanDial / fan_rpm_scale 同源；默认 5000

    /// <summary>
    /// 被用户点掉的线（图例里点一下隐藏，再点显示）。
    /// 为什么要这个（2026-11-03）：六条线共用一张图，空闲时它们各自占一条水平线，
    /// 想看某一条的细节得先在脑子里把另外五条过滤掉。图例本来就是给"某条线"用的入口。
    /// 状态放在这里而不是 XAML：换页/换主题都会重建视图，而"我刚把功耗线关掉了"应该跟着会话活。
    /// </summary>
    private readonly HashSet<string> _hidden = new(StringComparer.Ordinal);

    public HistoryChart()
    {
        _seriesPens = new Pen?[SeriesList.Length];
        _curves = new StreamGeometry?[SeriesList.Length];
        Unloaded += (_, _) =>
        {
            // 切页后视图可能仍被缓存，释放长时间窗的两块大数组。
            Array.Clear(_curves);
            _samples.Clear();
            _smoothed.Clear();
            _samples.Capacity = _smoothed.Capacity = 0;
        };
    }

    /// <summary>切换一条线的显隐，返回切换后是否可见（调用方拿它渲染图例的透明度）。</summary>
    public bool ToggleSeries(string key)
    {
        if (!_hidden.Remove(key)) _hidden.Add(key);
        Array.Clear(_curves);
        InvalidateVisual();
        return !_hidden.Contains(key);
    }

    public void SetData(IReadOnlyList<HistoryPointsItemDto>? points)
    {
        if (ReferenceEquals(_points, points)) return;
        Array.Clear(_curves);
        _points = points;
        // 锚点被 150 秒窗口挤出去 ⇒ 不再画。留着它会让提示框永远指着图上最左边那个点，
        // 却拿着窗口外的旧读数。
        if (points is null || points.Count == 0)
            _hoverT = null;
        else if (_hoverT is double t && points[0].T is double t0 && t < t0)
            _hoverT = null;
        InvalidateVisual();
    }

    public void SetLight(bool light)
    {
        if (_light == light) return;
        _light = light;
        InvalidateVisual();
    }

    /// <summary>风扇曲线的满量程，随 `/api/status.fan_rpm_scale` 更新（与散热页圆环同一把尺）。</summary>
    public void SetRpmScale(int scale)
    {
        var v = Math.Clamp(scale, 3000, 9000);
        if (v == _rpmMax) return;
        _rpmMax = v;
        Array.Clear(_curves);
        InvalidateVisual();
    }

    // ---------------------------------------------------------------- 绘制

    private readonly Pen?[] _seriesPens;
    private DrawingGroup? _grid, _scale;
    private (Size, double, Color, Color, bool, int) _drawingKey;

    private static void DrawGrid(DrawingContext dc, UiPalette pal, double dpi, double w, double h)
    {
        var gridPen = MakePen(pal.Line, 1);
        // 左边留出温度刻度的位置（「100°C」这一格最宽）。原来是 30，只够画网格。
        var pad = PlotPad(w);

        var rows = h < 120 ? 2 : 4;
        for (var i = 0; i <= rows; i++)
        {
            var y = 10 + i * (h - 30) / rows;
            // 右边也用 pad：原来右边只留 10，左边 40 全给刻度，曲线整体偏右、两边的
            // 留白一眼就不一样宽。留白对称之后图才看着是"框在中间"的。
            dc.DrawLine(gridPen, new Point(pad, y), new Point(w - pad, y));

            // 温度刻度：这张图六条线各按自己的满量程归一（100°C / 观察到的转速峰值 / 180W），
            // 一根轴标不了三个量纲 —— 温度是主线（也正好是满量程 100），标它。
            // 只有顶格带单位，其余只写数字：五格都写 °C 是纯噪音。
            // ⚠️ 转速与功耗仍然只能靠悬停读数，别以为这里标了温度就"整张图能读数了"。
            var temp = Math.Round(100.0 * (1 - (double)i / rows));
            var label = i == 0
                ? temp.ToString("F0", CultureInfo.InvariantCulture) + "°C"
                : temp.ToString("F0", CultureInfo.InvariantCulture);
            var lt = MakeText(label, 9.5, MakeSolid(pal.Dim), dpi);
            dc.DrawText(lt, new Point(pad - 6 - lt.Width, y - lt.Height / 2));
        }
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 40 || h < 30) return;

        // 透明底：让这个元素能吃到鼠标（悬停取数是这张图的一半功能）
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, w, h));

        var pal = UiTheme.Palette;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var pad = PlotPad(w);
        var key = (RenderSize, dpi, pal.Line, pal.Dim, _light, _rpmMax);
        if (_grid is null || _drawingKey != key)
        {
            _drawingKey = key;
            _grid = new DrawingGroup();
            using (var layer = _grid.Open()) DrawGrid(layer, pal, dpi, w, h);
            _grid.Freeze();
            _scale = null;
            Array.Clear(_seriesPens);
        }
        dc.DrawDrawing(_grid);

        var points = _points;
        if (points is null || points.Count < 2)
        {
            DrawHint(dc, pal, dpi, w, h, Loc.T("等一秒，曲线就有第二个点了"));
            return;
        }

        // 曲线只取决于数据、尺寸和量程。悬停重绘复用 WPF 已持有的冻结几何。
        if (_plotSize != RenderSize)
        {
            Array.Clear(_curves);
            _plotSize = RenderSize;
        }
        var ax = BuildAxis(points);
        IReadOnlyList<HistorySample>? draw = null;
        for (var j = 0; j < SeriesList.Length; j++)
        {
            var s = SeriesList[j];
            if (_hidden.Contains(s.Key)) continue;
            var geo = _curves[j] ??= BuildCurve(s);
            dc.DrawGeometry(null, _seriesPens[j] ??= MakePen(SeriesColor(s), 1.8, s.Dash), geo);
        }
        if (_scale is null)
        {
            _scale = new DrawingGroup();
            using (var layer = _scale.Open()) DrawScaleNote(layer, pal, dpi, w);
            _scale.Freeze();
        }
        dc.DrawDrawing(_scale);
        DrawHover(dc, pal, dpi, w, h, pad, points);

        StreamGeometry BuildCurve(Series s)
        {
            // 1200 秒窗口在插电 0.5 秒采样下约 2400 点：六条线全画会糊成一片、还拖慢每半秒一帧。
            // 绘制按横坐标密度抽样到约 1.5px 一个点，并在 Core 里做分桶均值 + 轻 EMA；
            // 悬停提示与窗口平均值仍用全量原始缓冲（平滑值只用于画布）。
            draw ??= DrawPoints(points, w - pad * 2);
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                var started = false;
                for (var i = 0; i < draw.Count; i++)
                {
                    var v = s.Pick(draw[i]);
                    if (v is null) { started = false; continue; }        // 缺数据 ⇒ 断线
                    // 时间轴坏掉时平滑器原样返回，draw 的序号仍对应原始点；按序号画才不会挤成一竖线。
                    var x = ax.UseTime
                        ? XAtT(draw[i].T, ax, w, pad)
                        : pad + (double)i / (draw.Count - 1) * (w - pad * 2);
                    var pt = new Point(x, YAt(h, v.Value, MaxFor(s)));
                    if (!started)
                    {
                        ctx.BeginFigure(pt, isFilled: false, isClosed: false);
                        started = true;
                    }
                    else
                    {
                        ctx.LineTo(pt, isStroked: true, isSmoothJoin: false);
                    }
                }
            }
            geo.Freeze();
            return geo;
        }
    }

    /// <summary>
    /// 满量程说明（原本是左上角一行灰字「100°C / 6000RPM / 180W」，转速现已跟随观察刻度）。
    ///
    /// 2026-11-03 改：① 挪到**右上角**，把左上角让给温度刻度；② 三段各用自己那条线的颜色
    /// —— 灰字读不出"哪个量程属于哪条线"，而这正是六线同图最需要说清的一件事。
    /// 分隔符用暗色，别让"/"抢走注意力。
    /// </summary>
    private void DrawScaleNote(DrawingContext dc, UiPalette pal, double dpi, double w)
    {
        // 温度 / 转速 / 功耗各取一条代表线，颜色与图例、曲线同源（别在这里写死色号）
        var parts = new[]
        {
            ("100°C", SeriesColor(SeriesList[0])),
            (_rpmMax + "RPM", SeriesColor(SeriesList[2])),
            ("180W", SeriesColor(SeriesList[4])),
        };

        const double y = 8;
        var texts = parts.Select(p => MakeText(p.Item1, 10, MakeSolid(p.Item2), dpi)).ToList();
        var sep = MakeText(" / ", 10, MakeSolid(pal.Dim), dpi);
        var total = texts.Sum(t => t.Width) + sep.Width * (texts.Count - 1);

        // 右端与绘图区右边界对齐（w - PlotPad），不贴卡片边：左边刻度是右对齐到 pad，
        // 这边寄在 w-pad 收尾，整张图左右两条边才对得上。
        var x = Math.Max(4, w - PlotPad(w) - total);
        for (var i = 0; i < texts.Count; i++)
        {
            if (i > 0)
            {
                dc.DrawText(sep, new Point(x, y));
                x += sep.Width;
            }
            dc.DrawText(texts[i], new Point(x, y));
            x += texts[i].Width;
        }
    }

    private void DrawHover(DrawingContext dc, UiPalette pal, double dpi, double w, double h,
                           double pad, IReadOnlyList<HistoryPointsItemDto> points)
    {
        if (_hoverT is not double anchor) return;
        var n = points.Count;
        // 按绝对时间戳找回那一个采样点（墙钟回拨让 T 不单调时取最接近的）。
        // 这里必须按 T、不能按偏移或下标：数据每秒换一份，后两者都会指向别的时刻。
        var index = -1;
        var bestD = double.MaxValue;
        for (var i = 0; i < n; i++)
        {
            if (points[i].T is not double t) continue;
            var d = Math.Abs(t - anchor);
            if (d < bestD) { bestD = d; index = i; }
        }
        if (index < 0) return;
        var point = ToSample(points[index]);
        var x = XAt(index, points, BuildAxis(points), w, pad);

        // 竖线：细、暗，贯穿全高（跟曲线区分开）
        dc.DrawLine(MakePen(Color.FromArgb(0x52, pal.Txt.R, pal.Txt.G, pal.Txt.B), 1),
                    new Point(x, 8), new Point(x, h - 20));

        var edge = MakePen(pal.CardBottom, 1.5);
        foreach (var s in SeriesList)
        {
            if (_hidden.Contains(s.Key)) continue;      // 关掉的线：点上也不画
            var v = s.Pick(point);
            if (v is null) continue;
            dc.DrawEllipse(MakeSolid(SeriesColor(s)), edge, new Point(x, YAt(h, v.Value, MaxFor(s))), 3, 3);
        }

        var age = (int)Math.Max(0, Math.Round((points[n - 1].T ?? 0) - point.T));
        var rows = new List<(string Text, Brush Brush)> { (age + Loc.T(" 秒前"), MakeSolid(pal.Dim)) };
        foreach (var s in SeriesList)
        {
            if (_hidden.Contains(s.Key)) continue;      // 提示框里也照着隐藏，免得"图上看不见却有数"
            var v = s.Pick(point);
            rows.Add(($"{s.Label} {(v is null ? "—" : s.Format(v.Value))}", MakeSolid(SeriesColor(s))));
        }

        var sizes = rows.Select(r => MakeText(r.Text, 11, r.Brush, dpi)).ToList();
        var width = sizes.Max(t => t.Width) + 16;
        var height = rows.Count * 15 + 10;

        var bx = x + 12;
        if (bx + width > w - 4) bx = x - 12 - width;
        bx = Math.Max(4, Math.Min(w - width - 4, bx));
        var by = Math.Max(4, Math.Min(h - height - 4, _hoverAt.Y - height / 2));

        dc.DrawRoundedRectangle(MakeSolid(pal.Panel), MakePen(pal.Line, 1),
                                new Rect(bx, by, width, height), 6, 6);
        for (var i = 0; i < sizes.Count; i++)
        {
            // 第一行（"N 秒前"）字号小一档，与 JS 里 10px/11px 的混排一致
            var line = i == 0 ? MakeText(rows[i].Text, 10, rows[i].Brush, dpi) : sizes[i];
            dc.DrawText(line, new Point(bx + 8, by + 6 + i * 15));
        }
    }

    /// <summary>
    /// 绘图区左右内边距（两边同宽）—— 左边留给温度刻度（「100°C」这一格最宽），
    /// 右边留同样的呼吸位，否则曲线会整块偏右：左边 40 塞刻度、右边只留 10，
    /// 一眼就能看出两边不对称（2026-12-03 修的就是这个）。
    ///
    /// ⚠️ **绘制与命中测试必须同源**（2026-11-03 修）：加刻度那一次只改了 <see cref="OnRender"/>
    ///    里的 30/0.08 → 40/0.10，<see cref="OnMouseMove"/> 反查下标时还在用旧值 ⇒ 同一根横轴
    ///    在两处差 10px（≈ 两个采样点），鼠标指着某一点，高亮的却是它左边那一两个
    ///    （图上表现为「悬停读数比实际位置早几秒」，越靠左越明显）。
    ///    这类"画一遍、再反算一遍"的坐标常量只许有一个出口 —— 与 CurveEditor.Axes() 同规矩。
    /// ⚠️ 36 是量出来的：9.5px 下「100°C」约 25 DIP，刻度右对齐在 pad-6，正好在 5 左右起笔。
    ///    再小就压到卡片边上了。
    /// </summary>
    private static double PlotPad(double w) => Math.Min(36, w * 0.12);

    private static void DrawHint(DrawingContext dc, UiPalette pal, double dpi, double w, double h, string text)
    {
        var t = MakeText(text, 11, MakeSolid(pal.Dim), dpi);
        dc.DrawText(t, new Point((w - t.Width) / 2, (h - t.Height) / 2));
    }

    // ---------------------------------------------------------------- 鼠标

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var points = _points;
        if (points is null || points.Count < 2) return;

        var pos = e.GetPosition(this);
        var w = ActualWidth;
        var h = ActualHeight;
        var pad = PlotPad(w);       // ⚠️ 必须与 OnRender 同一份（见 PlotPad 的说明）

        // 绘图区之外（刻度留白 / 上下边）不算悬停：鼠标已经离开曲线，
        // 提示框就不该留在图上跟着数据滚动。
        if (pos.X < pad || pos.X > w - pad || pos.Y < 8 || pos.Y > h - 20)
        {
            ClearHover();
            return;
        }

        // 反查：找横坐标离鼠标最近的那个点。
        // 按时间映射之后 i 与 x 不再等比（间隔在 1.0~1.9 秒之间抖），
        // 所以不能用 (pos.X - pad)/span*(N-1) 反算下标 —— 那会指到隔壁点上。
        // 150 个点的线性扫描只在鼠标移动时跑，不值得上二分。
        var ax = BuildAxis(points);
        var best = 0;
        var bestDx = double.MaxValue;
        for (var i = 0; i < points.Count; i++)
        {
            var dx = Math.Abs(XAt(i, points, ax, w, pad) - pos.X);
            if (dx < bestDx) { bestDx = dx; best = i; }
        }

        // 钉绝对时间戳，而不是「距最新第 N 个」：后者在缓冲增长/裁剪时每帧换点，
        // 白线会往右爬、秒数却不动（见字段说明）。
        _hoverT = points[best].T;
        _hoverAt = pos;
        InvalidateVisual();
    }

    private void ClearHover()
    {
        if (_hoverT is null) return;
        _hoverT = null;
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        ClearHover();
    }

    // ---------------------------------------------------------------- 小工具

    /// <summary>
    /// 画布用的点：每帧最多约「每 1.5px 一个」，完整段按绝对时间分桶取均值并轻平滑。
    ///
    /// 为什么不在 Core 里直接吃 DTO：契约 DTO 是生成物（温度/转速是 long?），
    /// 平滑要按 double 算再四舍五入回去；Core 只认自己的 <see cref="HistorySample"/>，
    /// 这段映射留在 UI 层，Core 的纯逻辑就能被测试工程钉住。
    ///
    /// ⚠️ 时间轴坏掉（ts 全缺/全相同/墙钟回拨）时退回按索引抽样，平滑器原样返回原始点；
    ///    这种帧本来就没有稳定时间桶，硬平滑只会把点挤成一竖线。
    /// ⚠️ 悬停与窗口平均值仍走全量 <see cref="_points"/>，这里只影响"画哪些点、画什么值"。
    /// </summary>
    private IReadOnlyList<HistorySample> DrawPoints(IReadOnlyList<HistoryPointsItemDto> p, double plotW)
    {
        var maxDraw = Math.Max(120, (int)(plotW / 1.5));
        var span = (p[^1].T ?? 0) - (p[0].T ?? 0);
        _samples.Clear();
        // 从长窗口切回短窗口时回收大数组，预留一倍余量吸收采样间隔抖动。
        if (_samples.Capacity >= 1024 && p.Count < _samples.Capacity / 4)
        {
            _samples.Capacity = p.Count * 2;
            _smoothed.Clear();
            if (_smoothed.Capacity > _samples.Capacity) _smoothed.Capacity = _samples.Capacity;
        }
        if (!double.IsFinite(span) || span <= 0)
        {
            var step = Math.Max(1, (int)Math.Ceiling(p.Count / (double)maxDraw));
            for (var i = 0; i < p.Count; i += step) _samples.Add(ToSample(p[i]));
            if ((p.Count - 1) % step != 0) _samples.Add(ToSample(p[^1]));
            return _samples;
        }

        // 长时间窗每帧有两千多个点，两块值类型缓冲跟随图表复用，避免反复分配大数组。
        for (var i = 0; i < p.Count; i++) _samples.Add(ToSample(p[i]));
        return HistoryDrawSmoother.Smooth(_samples, maxDraw, _smoothed);
    }

    private static HistorySample ToSample(HistoryPointsItemDto p) => new(
        p.T ?? 0, p.CpuT, p.GpuT, p.CpuP, p.GpuP, p.Fan, p.Fan2);
    // DTO 的温度/转速是 long?，桶均值算出来是 double?；按四舍五入落回整数，别截断偏 1℃。
    private static long? RoundLong(double? v)
        => v is null ? null : (long)Math.Round(v.Value, MidpointRounding.AwayFromZero);

    /// <summary>
    /// 本帧横轴的**时间域**：首点 ts、跨度、是否真的按时间画。
    ///
    /// ⚠️ 2026-11-01 改（用户报"卡片说最近 150 秒，悬停却查到 154 秒前"）：
    ///    以前 X(i) = pad + i/(N-1)*(W-pad-10)，把"150 个点"当成"150 秒"画。
    ///    采样间隔实际在 1.0~1.9 秒之间抖（EC 0.45s 节流那一拍必然超时），
    ///    于是 1.9 秒的间隔被画得和 1 秒一样宽，图上时间与悬停的「N 秒前」互相矛盾。
    ///    现在缓冲按时间窗裁剪（<see cref="AppState.HistoryWindowSec"/>，默认 150 秒、可在系统页调），
    ///    横轴按 T 的比例铺：左端 = 窗口起点，右端 = 最新点，两边严格对得上。
    /// </summary>
    private readonly record struct Axis(double T0, double Span, bool UseTime);

    private static Axis BuildAxis(IReadOnlyList<HistoryPointsItemDto> p)
    {
        var t0 = p[0].T ?? 0;
        var span = (p[^1].T ?? 0) - t0;
        // ts 全缺 / 全都一样 ⇒ 退回索引轴，否则除零
        return new Axis(t0, span, span > 0.5);
    }

    private static double XAt(int i, IReadOnlyList<HistoryPointsItemDto> p, Axis ax, double w, double pad)
    {
        var ratio = ax.UseTime ? ((p[i].T ?? ax.T0) - ax.T0) / ax.Span : (double)i / (p.Count - 1);
        // 钳 0..1：墙钟回拨会让 T 比前一点还小，不钳曲线就会往回折出一段竖线
        // 右端止于 w - pad（与左边同宽），曲线正中间，不再贴到卡片右边。
        return pad + Math.Clamp(ratio, 0, 1) * (w - pad * 2);
    }

    /// <summary>平滑后的点已经没有原始下标，按时间戳画；只给时间轴正常时用。</summary>
    private static double XAtT(double t, Axis ax, double w, double pad)
        => pad + Math.Clamp((t - ax.T0) / ax.Span, 0, 1) * (w - pad * 2);

    /// <summary>两路风扇共用观察出来的刻度，其余线用各自写死的满量程。</summary>
    private double MaxFor(Series s) => s.Key is "fan" or "fan2" ? _rpmMax : s.Max;

    /// <summary>与 JS 的 histY 同一份映射：v/max 夹到 0..1，10px 是顶、H-20 是底。</summary>
    private static double YAt(double h, double v, double max)
        => 10 + (1 - Math.Min(1, Math.Max(0, v / max))) * (h - 30);

    private static Color Hex(string s) => (Color)ColorConverter.ConvertFromString(s)!;

    private Color SeriesColor(Series s) => _light ? s.Light : s.Dark;

    private static SolidColorBrush MakeSolid(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Pen MakePen(Color c, double thickness, double[]? dash = null)
        => MakePen(MakeSolid(c), thickness, dash);

    private static Pen MakePen(Brush brush, double thickness, double[]? dash = null)
    {
        var pen = new Pen(brush, thickness);
        // DashStyle 的单位是**笔宽的倍数**：想要 4px 实 / 3px 空，得先除掉线宽。
        // ⚠️ 必须在 Freeze 之前设 —— 冻结后任何属性都改不动了。
        if (dash is { Length: > 0 })
        {
            var scale = thickness > 0 ? thickness : 1;
            pen.DashStyle = new DashStyle(dash.Select(d => d / scale).ToList(), 0);
        }
        pen.Freeze();
        return pen;
    }

    private static FormattedText MakeText(string s, double size, Brush brush, double dpi)
        => new(s, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, Face, size, brush, dpi);
}
