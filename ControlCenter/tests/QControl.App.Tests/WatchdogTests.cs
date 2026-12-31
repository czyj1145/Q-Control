using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using QControl.Core.Safety;

namespace QControl.App.Tests;

/// <summary>
/// 进程外看护的安全路径：只测「健康就不动」与「用户不想要它跑就不动」，
/// 绝不触发拉起进程的分支。全部在本机回环地址，不依赖外网、不启动任何子进程。
/// </summary>
public class WatchdogTests
{
    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qcontrol-watchdog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static int PickUnusedPort()
    {
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    [Fact]
    public void 健康时返回0且一行账本都不写()
    {
        var dir = NewDir();
        using var server = new StubStatusServer();
        try
        {
            var code = Watchdog.Run(server.Port, dir);

            Assert.Equal(0, code);
            Assert.False(Directory.Exists(Path.Combine(dir, "state")));
            Assert.False(File.Exists(Path.Combine(dir, "state", "selfheal.json")));
            Assert.Empty(Directory.GetFileSystemEntries(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 健康探测失败后重试_第二次或第三次答得上仍算健康()
    {
        var dir = NewDir();
        // 前两次连接直接断开（不应答），第三次才正常回 JSON：看护应继续重试并判健康
        using var server = new FlakyStatusServer(failures: 2);
        try
        {
            var code = Watchdog.Run(server.Port, dir);

            Assert.Equal(0, code);
            Assert.True(server.Requests >= 3, $"应重试到第 3 次，实际请求 {server.Requests} 次");
            Assert.False(File.Exists(Path.Combine(dir, "state", "selfheal.json")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 用户不想要它跑时返回0且不记自救尝试()
    {
        var dir = NewDir();
        try
        {
            var port = PickUnusedPort();
            var ledger = Path.Combine(dir, "state", "selfheal.json");
            SelfHealBook.Open(dir).WriteWanted(false);
            Assert.True(File.Exists(ledger));

            var sw = Stopwatch.StartNew();
            var code = Watchdog.Run(port, dir);
            sw.Stop();

            Assert.Equal(0, code);
            // 探测连续失败 3 次才轮到账本判定（两次 1 秒重试间隔）
            Assert.True(sw.ElapsedMilliseconds >= 1900, $"应重试约 2 秒，实际 {sw.ElapsedMilliseconds}ms");

            var book = SelfHealBook.Open(dir);
            Assert.Equal(0, book.RecentCount(DateTimeOffset.Now));
            Assert.False(book.ReadWanted(fallback: true));

            using var doc = JsonDocument.Parse(File.ReadAllText(ledger));
            Assert.False(doc.RootElement.GetProperty("wanted").GetBoolean());
            Assert.Equal(0, doc.RootElement.GetProperty("times").GetArrayLength());
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------------------------------------------------------- 本机回环假 HTTP 服务

    private class StubStatusServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;

        public int Port { get; }

        public StubStatusServer()
        {
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _loop = Task.Run(AcceptLoop);
        }

        protected virtual string? ResponseFor(int index) => StatusJson();

        protected static string StatusJson() => """{"env":{}}""";

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false); }
                catch { break; }
                _ = Task.Run(() => Serve(client));
            }
        }

        private async Task Serve(TcpClient client)
        {
            try
            {
                using (client)
                {
                    var stream = client.GetStream();
                    var buf = new byte[2048];
                    var seen = 0;
                    while (seen < buf.Length)
                    {
                        var n = await stream.ReadAsync(buf.AsMemory(seen)).ConfigureAwait(false);
                        if (n <= 0) break;
                        seen += n;
                        if (buf.AsSpan(0, seen).IndexOf("\r\n\r\n"u8) >= 0) break;
                    }

                    var body = NextBody();
                    if (body is null) return;   // 模拟“端口在听但不 HTTP 应答”：直接断开

                    var head = $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\n"
                             + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n"
                             + "Connection: close\r\n\r\n";
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(head + body)).ConfigureAwait(false);
                    await stream.FlushAsync().ConfigureAwait(false);
                }
            }
            catch
            {
                // 客户端等不及断开：忽略
            }
        }

        private int _served;

        public int Requests => Volatile.Read(ref _served);

        private string? NextBody()
        {
            var index = Interlocked.Increment(ref _served) - 1;
            return ResponseFor(index);
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _loop.Wait(TimeSpan.FromSeconds(2)); } catch { /* 已退出 */ }
            _cts.Dispose();
        }
    }

    private sealed class FlakyStatusServer(int failures) : StubStatusServer
    {
        protected override string? ResponseFor(int index) => index < failures ? null : StatusJson();
    }
}
