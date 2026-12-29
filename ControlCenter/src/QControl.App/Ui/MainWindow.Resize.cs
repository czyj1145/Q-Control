using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace QControl.App.Ui;

public partial class MainWindow
{
    private void InstallResizePreview()
    {
        const int wmSizing = 0x0214, wmExitSizeMove = 0x0232, wmCancelMode = 0x001F;
        var viewport = (FrameworkElement)PageHost.Parent;
        var scale = new ScaleTransform();
        bool active = false;

        // 拖动期间由合成器缩放内容，标题栏与导航仍按实际尺寸布局。
        viewport.SizeChanged += (_, e) =>
        {
            if (!active) return;
            scale.ScaleX = e.NewSize.Width / PageHost.Width;
            scale.ScaleY = e.NewSize.Height / PageHost.Height;
        };
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(
            (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (message == wmSizing && !active && PageHost.ActualWidth > 0 && PageHost.ActualHeight > 0)
                {
                    active = true;
                    scale.ScaleX = scale.ScaleY = 1;
                    PageHost.Width = PageHost.ActualWidth;
                    PageHost.Height = PageHost.ActualHeight;
                    PageHost.HorizontalAlignment = HorizontalAlignment.Left;
                    PageHost.VerticalAlignment = VerticalAlignment.Top;
                    PageHost.RenderTransform = scale;
                    PageHost.CacheMode = new BitmapCache();
                }
                else if (active && message is wmExitSizeMove or wmCancelMode)
                {
                    active = false;
                    PageHost.ClearValue(CacheModeProperty);
                    PageHost.ClearValue(RenderTransformProperty);
                    PageHost.ClearValue(WidthProperty);
                    PageHost.ClearValue(HeightProperty);
                    PageHost.ClearValue(HorizontalAlignmentProperty);
                    PageHost.ClearValue(VerticalAlignmentProperty);
                }
                return IntPtr.Zero;
            });
    }
}
