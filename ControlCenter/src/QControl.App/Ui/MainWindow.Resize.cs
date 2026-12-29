using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace QControl.App.Ui;

public partial class MainWindow
{
    private void InstallResizeGuard()
    {
        const int wmSizing = 0x0214, wmExitSizeMove = 0x0232;
        var viewport = (FrameworkElement)PageHost.Parent;
        // 拖动时只限制复杂页面的重排频率，标题栏、窗口边缘继续跟手。
        var timer = new DispatcherTimer(DispatcherPriority.Render, Dispatcher)
            { Interval = TimeSpan.FromMilliseconds(40) };
        void FitPage()
        {
            PageHost.Width = viewport.ActualWidth;
            PageHost.Height = viewport.ActualHeight;
        }
        timer.Tick += (_, _) => FitPage();
        Closed += (_, _) => timer.Stop();
        HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(
            (IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (message == wmSizing && !timer.IsEnabled)
                {
                    PageHost.HorizontalAlignment = HorizontalAlignment.Left;
                    PageHost.VerticalAlignment = VerticalAlignment.Top;
                    FitPage();
                    timer.Start();
                }
                else if (message == wmExitSizeMove && timer.IsEnabled)
                {
                    timer.Stop();
                    PageHost.ClearValue(WidthProperty);
                    PageHost.ClearValue(HeightProperty);
                    PageHost.ClearValue(HorizontalAlignmentProperty);
                    PageHost.ClearValue(VerticalAlignmentProperty);
                }
                return IntPtr.Zero;
            });
    }
}
