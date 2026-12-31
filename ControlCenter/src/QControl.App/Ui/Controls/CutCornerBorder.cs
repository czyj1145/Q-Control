using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace QControl.App.Ui.Controls;

/// <summary>按当前风格裁剪整个控件，包括悬停和选中背景。</summary>
public sealed class CutCornerBorder : Border
{
    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        UpdateClip();
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property == CornerRadiusProperty) UpdateClip();
    }

    private void UpdateClip()
    {
        var radius = CornerRadius.TopLeft;
        if (radius > 0)
        {
            Clip = new RectangleGeometry(new Rect(RenderSize),radius,radius);
            return;
        }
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
