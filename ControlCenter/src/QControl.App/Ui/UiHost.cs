using System.Windows;
using System.Windows.Threading;

namespace QControl.App.Ui;

// 只在界面子进程中加载。语言切换重建窗口，普通关窗结束整个进程。
internal static class UiHost
{
    private static readonly object Gate = new();
    private static MainWindow? _window;
    private static bool _closing, _reload, _activate;
    private static string? _page;

    internal static int RunSession(string? page)
    {
        // 界面进程只在窗口开着时存活：抬到 High 让界面在满载 / 游戏模式下仍按时刷新与响应。
        // 不长期退出功耗节流（见 ProcessScheduling 的说明）。
        ProcessScheduling.ApplyUi();

        // 仅作用于独立窗口。省去图形驱动的进程内资源会增加部分机器的 CPU 绘制开销。
        if (string.Equals(Environment.GetEnvironmentVariable("CC_UI_RENDER"), "software", StringComparison.OrdinalIgnoreCase))
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;

        // 界面和托盘各有自己的静态状态。建页后的堆回收检查依赖此标记。
        Mem.MemTrim.NoteUiOpen();

        while (true)
        {
            lock (Gate)
            {
                if (_closing) return 0;
                page = _page ?? page;
                _page = null;
                _reload = false;
            }
            var api = new LocalApi(null);
            api.PrepareWindow(page);
            int code = 0;
            var thread = new Thread(() =>
            {
                try { Run(api, page); }
                catch (Exception ex)
                {
                    code = 1;
                    LogUiError(ex);
                }
            }) { IsBackground = true, Name = "Q-Control WPF" };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            lock (Gate)
            {
                if (_closing || code != 0 || !(_reload || _activate)) return code;
            }
            Loc.Use(UiBridge.Call<UiLanguage>("$language"));
            page = null;
        }
    }

    internal static void Activate(string? page)
    {
        lock (Gate)
        {
            if (_closing) return;
            _activate = true;
            _page = page ?? _page;
            if (_window is { } window) window.Dispatcher.BeginInvoke(() => Focus(window));
        }
    }

    /// <summary>
    /// 界面线程上的未处理异常交给宿主写日志。管道断了（这往往正是异常本身造成的）
    /// 时退回标准错误 —— 不能让这条线索跟着丢，否则界面异常就只剩"点了没反应"。
    /// </summary>
    private static void LogUiError(Exception ex)
    {
        var detail = $"[UI] {ex}";
        _ = Task.Run(() =>
        {
            try { UiBridge.Call<bool>("$log", detail); }
            catch { try { Console.Error.WriteLine(detail); } catch { /* 退出途中控制台也可能已关 */ } }
        });
    }

    private static void Focus(MainWindow window)
    {
        string? page;
        lock (Gate)
        {
            if (!_activate || window != _window || _closing) return;
            page = _page;
            _page = null;
            _activate = false;
        }
        if (page != null) window.ShowPage(page);
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
        window.Topmost = true;
        window.Topmost = false;
    }

    internal static void Close()
    {
        lock (Gate)
        {
            _closing = true;
            if (_window is { } window) window.Dispatcher.BeginInvoke(window.Close);
        }
    }

    internal static void Reload(string? page)
    {
        lock (Gate)
        {
            if (_window is not { } window) return;
            _reload = true;
            _page = page;
            window.Dispatcher.BeginInvoke(window.Close);
        }
    }

    private static void Run(LocalApi api, string? page)
    {
        UiTheme.ResetPalette();
        var window = new MainWindow(api, page);
        window.Closed += (_, _) =>
        {
            lock (Gate) _window = null;
            Dispatcher.CurrentDispatcher.InvokeShutdown();
        };
        lock (Gate)
        {
            if (_closing) return;
            _window = window;
        }
        Dispatcher.CurrentDispatcher.UnhandledException += (_, e) =>
        {
            e.Handled = true;
            LogUiError(e.Exception);
        };
        if (page != null && page != window.CurrentPageKey) window.ShowPage(page);
        long built = Environment.TickCount64;
        window.ContentRendered += FirstRender;
        void FirstRender(object? sender, EventArgs e)
        {
            window.ContentRendered -= FirstRender;
            long rendered = Environment.TickCount64;
            _ = Task.Run(() =>
            {
                UiBridge.Call<bool>("$paint", built, rendered);
                UiBridge.Call<bool>("$ready");
            });
        }
        window.Show();
        Focus(window);
        Dispatcher.Run();
        window.DetachTheme();
        UiTheme.ResetPalette();
    }
}
