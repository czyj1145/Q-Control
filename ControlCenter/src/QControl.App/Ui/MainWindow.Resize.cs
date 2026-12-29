using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace QControl.App.Ui;

// 在原尺寸上布局缓存页，只由外层视口裁剪最终画面，避免缩小时先裁剪再缩放。
internal sealed class ResizeViewport : System.Windows.Controls.Decorator
{
    private readonly ScaleTransform _scale = new();
    private Size _source;
    internal bool Previewing => _source.Width > 0;

    internal void BeginPreview()
    {
        if (_source.Width > 0) return;
        if (Child.RenderSize.Width <= 0 || Child.RenderSize.Height <= 0) return;
        _source = Child.RenderSize;
        Child.RenderTransform = _scale;
        Child.CacheMode = new BitmapCache();
        InvalidateMeasure();
    }

    internal void EndPreview()
    {
        if (_source.Width <= 0) return;
        _source = default;
        Child.ClearValue(CacheModeProperty);
        Child.ClearValue(RenderTransformProperty);
        InvalidateMeasure();
    }

    protected override Size MeasureOverride(Size constraint)
    {
        if (_source.Width <= 0) return base.MeasureOverride(constraint);
        Child.Measure(_source);
        return new Size(Math.Min(constraint.Width, _source.Width), Math.Min(constraint.Height, _source.Height));
    }

    protected override Size ArrangeOverride(Size size)
    {
        if (_source.Width <= 0) return base.ArrangeOverride(size);
        Child.Arrange(new Rect(_source));
        _scale.ScaleX = size.Width / _source.Width;
        _scale.ScaleY = size.Height / _source.Height;
        return size;
    }
}

public partial class MainWindow
{
    private void InstallResizePreview()
    {
        const int wmSizing = 0x0214, wmExitSizeMove = 0x0232, wmCancelMode = 0x001F;
        var viewport = (ResizeViewport)PageHost.Parent;
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(
            (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (message == wmSizing) viewport.BeginPreview();
                else if (message is wmExitSizeMove or wmCancelMode) viewport.EndPreview();
                return IntPtr.Zero;
            });
    }
}
