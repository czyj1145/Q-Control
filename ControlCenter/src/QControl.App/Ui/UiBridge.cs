using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;
using QControl.App.Http;

namespace QControl.App.Ui;

// 每个窗口独占一条双向管道。请求编号允许长操作期间继续刷新、停止观察等。
internal static class UiBridge
{
    internal static readonly JsonSerializerOptions Options = new(ApiResponse.JsonOptions)
    {
        TypeInfoResolver = System.Text.Json.Serialization.Metadata.JsonTypeInfoResolver.Combine(
            UiSnapshotJson.Default, new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()),
        IncludeFields = true,
        NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowNamedFloatingPointLiterals
    };

    [DllImport("kernel32.dll")]
    internal static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint pid);
    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);

    internal sealed class Channel(Stream pipe)
    {
        private readonly BinaryReader _input = new(new BufferedStream(pipe, 4096));
        private readonly BinaryWriter _output = new(new BufferedStream(pipe, 4096));

        // 连接双方已核实 PID，首次写入早于任何并发请求。避免启动时为握手加载 JSON 契约。
        internal void Start(bool test, string? page, bool hasState, string theme, string? saved)
        {
            _output.Write("QCU1");
            _output.Write(test);
            _output.Write(page ?? "");
            _output.Write((int)Loc.Current);
            _output.Write(hasState);
            _output.Write(theme);
            _output.Write(saved ?? "");
            _output.Flush();
        }

        internal string? ReadStart()
        {
            if (_input.ReadString() != "QCU1") throw new InvalidDataException();
            _testing = _input.ReadBoolean();
            string page = _input.ReadString();
            Loc.Use((UiLanguage)_input.ReadInt32());
            HasState = _input.ReadBoolean();
            var theme = _input.ReadString();
            var saved = _input.ReadString();
            InitialPreferences = (theme, saved.Length == 0 ? null : saved);
            return page.Length == 0 ? null : page;
        }

        internal void Send(int id, string method, object? value)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(value, Options);
            lock (_output)
            {
                _output.Write(id);
                _output.Write(method);
                _output.Write(data.Length);
                _output.Write(data);
                _output.Flush();
            }
        }

        internal (int Id, string Method, byte[] Data) Receive()
        {
            var id = _input.ReadInt32();
            var method = _input.ReadString();
            int length = _input.ReadInt32();
            if (length is < 0 or > 64 * 1024 * 1024) throw new InvalidDataException();
            var data = new byte[length];
            _input.BaseStream.ReadExactly(data);
            return (id, method, data);
        }
    }

    private static Channel? _client;
    private static int _next;
    private static readonly ConcurrentDictionary<int, TaskCompletionSource<byte[]>> Pending = new();
    private static volatile bool _finished;
    private static bool _testing;
    internal static (string Theme, string? Page)? InitialPreferences;
    internal static bool HasState { get; private set; }
    internal static bool Connected => _client != null;

    internal static T Call<T>(string method, params object?[] args)
    {
        int id = Interlocked.Increment(ref _next);
        var reply = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[id] = reply;
        try
        {
            _client!.Send(id, method, args);
            return JsonSerializer.Deserialize<T>(reply.Task.GetAwaiter().GetResult(), Options)!;
        }
        finally { Pending.TryRemove(id, out _); }
    }

    // 子进程在配置、日志、互斥锁和任何硬件初始化之前进入这里。
    internal static int RunChild(string name, int parent)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly, TokenImpersonationLevel.Anonymous);
            pipe.Connect(5000);
            if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid) || pid != parent) return 2;
            _client = new Channel(pipe);
            var page = _client.ReadStart();
            UiHeartbeat.OnFatalStall = reason => Call<bool>("$stall", reason);
            var listener = new Thread(Listen) { IsBackground = true, Name = "UI replies" };
            listener.Start();
            try { return _testing ? SelfTest.UiBridgeCheck.Run() : UiHost.RunSession(page); }
            finally { _finished = true; }
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 2; }
    }

    private static void Listen()
    {
        try
        {
            while (true)
            {
                var (id, method, data) = _client!.Receive();
                if (id == 0)
                {
                    if (method == "close") UiHost.Close();
                    if (method == "show") UiHost.Activate(JsonSerializer.Deserialize<string>(data, Options));
                    continue;
                }
                if (!Pending.TryGetValue(id, out var reply)) continue;
                if (method == "error")
                    reply.TrySetException(new InvalidOperationException(JsonSerializer.Deserialize<string>(data, Options)));
                else reply.TrySetResult(data);
            }
        }
        catch (Exception)
        {
            // 后端已退出。此入口仅存在于没有硬件所有权的 UI 子进程。
            if (!_finished) Environment.Exit(_testing ? 6 : 0);
        }
    }
}
