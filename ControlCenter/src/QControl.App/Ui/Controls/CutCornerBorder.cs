using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace QControl.App.Ui.Controls;

/// <summary>与参考稿 --cut 一致，右下角始终切去 11 个逻辑像素，透出实际底色。</summary>
public sealed class CutCornerBorder : Border
{
    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        var (w, h) = (RenderSize.Width, RenderSize.Height);
        var cut = Math.Min(11, Math.Min(w, h));
        var outline = new StreamGeometry();
        using (var path = outline.Open())
        {
            path.BeginFigure(new Point(), true, true);
            path.LineTo(new Point(w, 0), true, false);
            path.LineTo(new Point(w, h - cut), true, false);
            path.LineTo(new Point(w - cut, h), true, false);
            path.LineTo(new Point(0, h), true, false);
        }
        outline.Freeze();
        Clip = outline;
    }
}
