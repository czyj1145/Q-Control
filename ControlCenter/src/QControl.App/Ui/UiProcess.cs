using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using QControl.App.Mem;

namespace QControl.App.Ui;

// 只有后台拥有 AppState。会话结束后不保留 LocalApi、快照和进程句柄。
internal sealed class UiProcess(AppState? state, string? initialPage)
{
    private static readonly object Gate = new();
    private static UiProcess? _session;
    private static bool _shutdown;
    private readonly long _started = Environment.TickCount64;
    private long _connected;
    private static string? _timing;
    internal static string? LastTiming => Volatile.Read(ref _timing);
    private UiBridge.Channel? _channel;
    private string? _page = initialPage;
    private bool _pending;
    private readonly ManualResetEventSlim _done = new();

    internal static void Show(AppState? state, string? page)
    {
        lock (Gate)
        {
            if (_shutdown) return;
            if (_session is { } current)
            {
                current._pending = true;
                current._page = page ?? current._page;
                if (current._channel != null) ThreadPool.QueueUserWorkItem(_ => current.Activate());
                return;
            }
            MemTrim.NoteUiOpen();
            _session = new UiProcess(state, page);
            new Thread(_session.Run) { IsBackground = true, Name = "UI session" }.Start();
        }
    }

    private void Activate()
    {
        lock (Gate)
        {
            if (!_pending || _channel == null || _shutdown) return;
            try
            {
                _channel.Send(0, "show", _page);
                _pending = false;
                _page = null;
            }
            catch (IOException) { } // 对端已关窗，清理后重开。
            catch (ObjectDisposedException) { }
        }
    }

    internal static void Close()
    {
        UiProcess? current;
        lock (Gate)
        {
            _shutdown = true;
            current = _session;
        }
        if (current == null) return;
        try { current._channel?.Send(0, "close", null); } catch { }
        current._done.Wait(2000);
    }

    // 不启动 AppState 或 WPF，验证真实子进程、双向管道和调用白名单。
    internal static int SelfTest()
    {
        try { return new UiProcess(null, null).Launch(test: true); }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }

    private void Run()
    {
        try
        {
            if (Launch(test: false) != 0) Console.Error.WriteLine("[UI] 界面进程异常退出");
        }
        catch (Exception e) { Console.Error.WriteLine($"[UI] {e}"); }
        finally
        {
            lock (Gate)
            {
                _session = null;
                _done.Set();
                MemTrim.NoteUiClosed();
                if (_pending && !_shutdown) Show(state, _page);
                else if (!_shutdown) _ = MemTrim.AfterWindowAsync(Loc.T("关窗"));
            }
        }
    }

    // 只调独立窗口。首屏后再统计调用次数，让持续刷新的热点升级，减少偶尔建页的二次编译。
    // CLR 的环境变量按十六进制读取。两种前缀下的显式配置都优先。
    internal static void ConfigureRuntime(IDictionary<string, string?> environment)
    {
        if (!environment.ContainsKey("COMPlus_TC_CallCountingDelayMs"))
            environment.TryAdd("DOTNET_TC_CallCountingDelayMs", "1388"); // 5 秒
        if (!environment.ContainsKey("COMPlus_TC_CallCountThreshold"))
            environment.TryAdd("DOTNET_TC_CallCountThreshold", "400"); // 1024 次
    }

    private int Launch(bool test)
    {
        state?.DemandFullSnapshot();
        string name = $"QControl.Ui.{Guid.NewGuid():N}";
        using var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
        ConfigureRuntime(start.Environment);
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(typeof(UiProcess).Assembly.Location);
        start.ArgumentList.Add("--ui-child");
        start.ArgumentList.Add(name);
        start.ArgumentList.Add(Environment.ProcessId.ToString());
        using var child = Process.Start(start) ?? throw new IOException("界面进程启动失败");
        using var startup = UiStartupHint.Begin(child);
        child.ErrorDataReceived += (_, e) => { if (e.Data != null) Console.Error.WriteLine(e.Data); };
        child.BeginErrorReadLine();
        // 子进程加载 CLR 时读取启动偏好，避免在首帧 UI 线程上等待第二轮握手。
        var api = new LocalApi(state);
        var theme = api.SavedTheme;
        var saved = api.SavedStartPage;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        child.EnableRaisingEvents = true;
        child.Exited += (_, _) => { try { timeout.Cancel(); } catch (ObjectDisposedException) { } };
        if (child.HasExited) return 1;
        pipe.WaitForConnectionAsync(timeout.Token).GetAwaiter().GetResult();
        // 即使同用户进程知道管道名，也不得调用含 InProcess 权限的写入口。
        if (!UiBridge.GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid) ||
            pid != child.Id || child.HasExited) throw new UnauthorizedAccessException();
        var channel = new UiBridge.Channel(pipe);
        lock (Gate)
        {
            if (_shutdown) return 0;
            _connected = Environment.TickCount64;
            channel.Start(test, _page, state != null, theme, saved);
            _channel = channel;
            _page = null;
            _pending = false;
        }
        try { Serve(channel, api, startup); }
        catch (IOException) { }
        lock (Gate) _channel = null;
        child.WaitForExit(2000);
        return child.HasExited ? child.ExitCode : 1;
    }

    private void Serve(UiBridge.Channel channel, LocalApi api, UiStartupHint? startup)
    {
        while (true)
        {
            var (id, method, data) = channel.Receive();
            // 缓存只由会话线程访问。其他调用可并行，以免采集阻塞进度查询和停止命令。
            if (method is nameof(LocalApi.RefreshWindow) or nameof(LocalApi.Status) or nameof(LocalApi.History) or nameof(LocalApi.KeepUiAlive)) Respond(id, method, data);
            else ThreadPool.QueueUserWorkItem(_ => Respond(id, method, data));
        }

        void Respond(int id, string method, UiBridge.Channel.Frame data)
        {
            using var frame = data;
            try
            {
                // 高频刷新直接读取值类型，避免每帧构建参数数组和 JSON 文档。
                if (method == nameof(LocalApi.RefreshWindow))
                {
                    var window = JsonSerializer.Deserialize<LocalApi.WindowRequest>(frame.Data.Span, UiBridge.Options);
                    channel.Send(id, "", api.WindowReply(window));
                    return;
                }
                using var request = JsonDocument.Parse(frame.Data);
                var args = request.RootElement;
                object? result = true;
                switch (method)
                {
                    case "$paint":
                        startup?.Dispose();
                        var built = args[0].GetInt64();
                        var painted = args[1].GetInt64();
                        Volatile.Write(ref _timing, $"connect={_connected - _started} build={built - _connected} render={painted - built} total={painted - _started}");
                        break;
                    case "$ready":
                        state?.MaybeCheckUpdate();
                        state?.OnUiSessionOpened();   // 启动保护（安全模式）在这里解除
                        break;
                    case "$stall": state?.SelfHealRestart(args[0].GetString()!); break;
                    case "$language": result = Loc.Current; break;
                    case "$elevate": result = UiElevate.RestartElevated(args[0].GetString()); break;
                    case "$log": Console.Error.WriteLine(args[0].GetString()); break;
                    default: result = api.Dispatch(method, args); break;
                }
                channel.Send(id, "", result);
            }
            catch (Exception ex)
            {
                try { channel.Send(id, "error", ex.Message); } catch { }
            }
        }
    }
}
