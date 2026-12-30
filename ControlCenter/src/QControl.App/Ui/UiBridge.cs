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
        Converters = { new FanSnapshotWriter() },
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

        // 每个方向只保留一个小缓冲。并发请求独占各自的数据，大帧不常驻。
        private const int CacheLimit = 64 * 1024;
        private sealed class SendBuffer
        {
            internal readonly System.Buffers.ArrayBufferWriter<byte> Data = new(4096);
            internal readonly Utf8JsonWriter Writer;

            internal SendBuffer() => Writer = new(Data, new JsonWriterOptions { Encoder = Options.Encoder });
        }

        private SendBuffer? _send;
        private byte[]? _receive;

        internal void Send(int id, string method, object? value)
        {
            var buffer = Interlocked.Exchange(ref _send, null) ?? new SendBuffer();
            var data = buffer.Data;
            data.ResetWrittenCount();
            buffer.Writer.Reset(data);
            JsonSerializer.Serialize(buffer.Writer, value, Options);
            buffer.Writer.Flush();
            lock (_output)
            {
                _output.Write(id);
                _output.Write(method);
                _output.Write(data.WrittenCount);
                _output.Write(data.WrittenSpan);
                _output.Flush();
            }
            if (data.Capacity <= CacheLimit) Interlocked.Exchange(ref _send, buffer);
        }

        internal readonly struct Frame(Channel owner, byte[] buffer, int length) : IDisposable
        {
            internal ReadOnlyMemory<byte> Data => buffer.AsMemory(0, length);
            public void Dispose()
            {
                if (buffer.Length <= CacheLimit) Interlocked.Exchange(ref owner._receive, buffer);
            }
        }

        internal (int Id, string Method, Frame Data) Receive()
        {
            var id = _input.ReadInt32();
            var method = _input.ReadString();
            int length = _input.ReadInt32();
            if (length is < 0 or > 64 * 1024 * 1024) throw new InvalidDataException();
            var data = Interlocked.Exchange(ref _receive, null);
            if (data == null || data.Length < length)
                data = new byte[length > CacheLimit ? length : Math.Min(CacheLimit, length + 1024)];
            _input.BaseStream.ReadExactly(data.AsSpan(0, length));
            return (id, method, new Frame(this, data, length));
        }
    }

    private static Channel? _client;
    private static int _next;
    private static readonly ConcurrentDictionary<int, TaskCompletionSource<Channel.Frame>> Pending = new();
    private static volatile bool _finished;
    private static bool _testing;
    internal static (string Theme, string? Page)? InitialPreferences;
    internal static bool HasState { get; private set; }
    internal static bool Connected => _client != null;

    internal static T Call<T>(string method, params object?[] args) =>
        Request<T>(method, args);

    internal static T Request<T>(string method, object args)
    {
        int id = Interlocked.Increment(ref _next);
        var reply = new TaskCompletionSource<Channel.Frame>(TaskCreationOptions.RunContinuationsAsynchronously);
        Pending[id] = reply;
        try
        {
            _client!.Send(id, method, args);
            using var frame = reply.Task.GetAwaiter().GetResult();
            return JsonSerializer.Deserialize<T>(frame.Data.Span, Options)!;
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
                if (id != 0 && method != "error" && Pending.TryGetValue(id, out var target)
                    && target.TrySetResult(data)) continue;
                using var frame = data;
                if (id == 0)
                {
                    if (method == "close") UiHost.Close();
                    if (method == "show") UiHost.Activate(JsonSerializer.Deserialize<string>(frame.Data.Span, Options));
                    continue;
                }
                if (!Pending.TryGetValue(id, out var reply)) continue;
                if (method == "error")
                    reply.TrySetException(new InvalidOperationException(JsonSerializer.Deserialize<string>(frame.Data.Span, Options)));

            }
        }
        catch (Exception)
        {
            // 后端已退出。此入口仅存在于没有硬件所有权的 UI 子进程。
            if (!_finished) Environment.Exit(_testing ? 6 : 0);
        }
    }
}
