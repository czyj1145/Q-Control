using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
// 隐式 using 里还有 System.IO（也有一个 Path），不显式指定就会 CS0104 歧义
using Path = System.Windows.Shapes.Path;
using ShapePath = System.Windows.Shapes.Path;

namespace QControl.App.Ui.Controls;

/// <summary>
/// 「键盘没有分区、只有独立灯珠」机型的示意图（Logo 灯 / 尾灯）。
///
/// 为什么要有它：这类机器（雷神 ZERO NLZE）的背光页没有键盘可画 —— 键盘只有一条白光、
/// 只能调亮度。原厂界面在这一块画的是**被选中的那颗灯**：Logo 是 A 面顶盖正中一枚发光徽标，
/// 尾灯是机身后侧那条灯带。这里照着画同样两幅示意图，只是用线稿 + 当前颜色的光晕
/// （不摆产品实拍图：图会过期，灯珠位置也会随 SKU 变）。
///
/// 画法沿用 <see cref="KeyboardView"/> 的口径：620×360 逻辑坐标 + Viewbox 等比缩放，
/// 底盘/端口用主题画刷（<c>KbDeckBrush</c> / <c>LineBrush</c>），只有"发光的那一部分"
/// 用可变实色画刷 —— 拖色盘时只改颜色，不重建图层。
/// </summary>
internal sealed class LightPreview : Grid
{
    private const double ViewWidth = 620;
    private const double ViewHeight = 360;

    /// <summary>被选中那颗灯的形状。</summary>
    internal enum Kind
    {
        Logo,
        Tail,
    }

    private readonly Canvas _canvas;
    private readonly Viewbox _view;

    private readonly ShapePath _lid;
    private readonly ShapePath _lidEdge;
    private readonly ShapePath _rear;
    private readonly ShapePath _rearBlock;
    private readonly ShapePath _ports;

    private readonly ShapePath _glow;
    private readonly ShapePath _core;

    private readonly SolidColorBrush _brush = new(Colors.White);
    private readonly SolidColorBrush _glowBrush = new(Colors.White);

    private Kind? _kind;
    private int _rgb = -1;

    public LightPreview()
    {
        _canvas = new Canvas { Width = ViewWidth, Height = ViewHeight };

        _lid = Theme(new RectangleGeometry(new Rect(74, 26, 472, 308), 18, 18), "KbDeckBrush", "LineBrush");
        _lidEdge = Theme(new RectangleGeometry(new Rect(96, 48, 428, 264), 12, 12), null, "LineBrush");
        _lidEdge.StrokeThickness = 1;
        _lidEdge.Opacity = 0.45;

        _rear = Theme(new RectangleGeometry(new Rect(34, 112, 552, 136), 10, 10), "KbPadBrush", "LineBrush");
        // 后侧中间那一块机身（原厂图上灯带在它两边断开的那个"脊"）
        // 中间机身块只包住那一排接口：原先上下各多伸出一截，把左右 C 形灯带遮住太多。
        // 高度从 168 收到 96（y 132..228），C 形灯的上下横边都完整露出来。
        _rearBlock = Theme(new RectangleGeometry(new Rect(250, 132, 120, 96), 6, 6), "Panel2Brush", "LineBrush");
        // 端口只是示意（这台的实物是 USB / HDMI 一排），不标型号
        _ports = Theme(Ports(), null, "DimBrush");
        _ports.StrokeThickness = 1.5;
        _ports.Opacity = 0.9;

        // 光晕在下面、实心在上面：同一份几何画两遍，只差一个模糊与透明度。
        // 不用 OpacityMask（键盘那边踩过：软件光栅下每帧都要建中间表面）。
        _glow = new ShapePath { Fill = _glowBrush, IsHitTestVisible = false, Opacity = 0.85 };
        _glow.Effect = new BlurEffect { Radius = 18, RenderingBias = RenderingBias.Performance };
        _core = new ShapePath { Fill = _brush, IsHitTestVisible = false };

        _canvas.Children.Add(_lid);
        _canvas.Children.Add(_lidEdge);
        _canvas.Children.Add(_rear);
        _canvas.Children.Add(_rearBlock);
        // 端口画在机身块**之后**：块的填充会盖住先加进去的东西（第一版就是这样端口的轮廓全没了）
        _canvas.Children.Add(_ports);
        _canvas.Children.Add(_glow);
        _canvas.Children.Add(_core);

        _view = new Viewbox
        {
            Child = _canvas,
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.Both,
        };
        Children.Add(_view);

        Show(Kind.Logo, [255, 255, 255]);
    }

    /// <summary>
    /// 换成另一颗灯 / 另一个颜色。同一个灯同一个颜色时**什么都不做**（拖色盘每秒几十次调用，
    /// 每次都重建几何会把拖动卡成一格一格的）。
    /// </summary>
    internal void Show(Kind kind, int[] rgb)
    {
        var packed = rgb.Length >= 3 ? (rgb[0] << 16) | (rgb[1] << 8) | rgb[2] : -1;
        if (_kind == kind && _rgb == packed) return;

        var color = packed < 0
            ? Colors.White
            : Color.FromRgb((byte)rgb[0], (byte)rgb[1], (byte)rgb[2]);

        if (_kind != kind)
        {
            _kind = kind;
            var logo = kind == Kind.Logo;
            _lid.Visibility = logo ? Visibility.Visible : Visibility.Collapsed;
            _lidEdge.Visibility = logo ? Visibility.Visible : Visibility.Collapsed;
            _rear.Visibility = logo ? Visibility.Collapsed : Visibility.Visible;
            _rearBlock.Visibility = logo ? Visibility.Collapsed : Visibility.Visible;
            _ports.Visibility = logo ? Visibility.Collapsed : Visibility.Visible;

            var geometry = logo ? QGlyph() : TailStrips();
            _glow.Data = geometry;
            _core.Data = geometry;
        }

        _rgb = packed;
        _glowBrush.Color = color;
        _brush.Color = color;
    }

    /// <summary>
    /// 徽标：一个真正的字母 Q（字形取自系统粗体，再按当前颜色发光）。
    ///
    /// 为什么不用几何拼：第一版用"圆环 + 斜棒"拼，看着像 9 或放大镜，用户直接说"都不像 Q 了"。
    /// 字形几何是字体自己算出来的，形状一定对；染色靠填充画刷，拖色盘时只改颜色。
    /// </summary>
    private static Geometry QGlyph()
    {
        var text = new FormattedText(
            "Q",
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal),
            132,
            Brushes.White,
            1.0);

        var geometry = text.BuildGeometry(new Point(0, 0));
        var box = geometry.Bounds;
        if (box.IsEmpty) return geometry;

        // 摆到示意图正中（顶盖中心稍上一点，给下面那行提示留位置）
        geometry.Transform = new TranslateTransform(
            310 - (box.X + box.Width / 2),
            168 - (box.Y + box.Height / 2));
        return geometry;
    }

    /// <summary>
    /// 尾灯：机身后侧左右各一条**方正的 C 形**灯（2026-12-03 用户指定，不是直灯带）。
    /// 每边由三段横平竖直的矩形拼成：上横 + 外侧竖 + 下横，开口朝向中间的机身块。
    /// 用直角矩形而不是圆弧，才是"方正的 C"。
    /// </summary>
    private static Geometry TailStrips()
    {
        var g = new GeometryGroup();

        // 左 C：开口朝右（外侧竖边在左）
        g.Children.Add(new RectangleGeometry(new Rect(60, 146, 170, 12)));    // 上
        g.Children.Add(new RectangleGeometry(new Rect(60, 146, 12, 74)));     // 外竖
        g.Children.Add(new RectangleGeometry(new Rect(60, 208, 170, 12)));    // 下

        // 右 C：开口朝左（外侧竖边在右）
        g.Children.Add(new RectangleGeometry(new Rect(390, 146, 170, 12)));   // 上
        g.Children.Add(new RectangleGeometry(new Rect(548, 146, 12, 74)));    // 外竖
        g.Children.Add(new RectangleGeometry(new Rect(390, 208, 170, 12)));   // 下

        return g;
    }

    private static Geometry Ports()
    {
        // 坐标按机身块（250..370 × 96..264，中心 310/180）居中排：
        // 第一版是随手写的偏移量，整组端口偏左 13px，看着就像"接口没对准机身"。
        var g = new GeometryGroup();
        // 原厂后侧就一排接口，别画成三排（用户 2026-12-03 指出）
        g.Children.Add(new RectangleGeometry(new Rect(265, 171, 26, 18), 2, 2));
        g.Children.Add(new RectangleGeometry(new Rect(297, 171, 26, 18), 2, 2));
        g.Children.Add(new RectangleGeometry(new Rect(329, 171, 26, 18), 2, 2));
        return g;
    }

    private static ShapePath Theme(Geometry data, string? fill, string? stroke)
    {
        var path = new ShapePath { Data = data, IsHitTestVisible = false };
        if (fill is not null) path.SetResourceReference(Shape.FillProperty, fill);
        if (stroke is not null) path.SetResourceReference(Shape.StrokeProperty, stroke);
        return path;
    }
}
