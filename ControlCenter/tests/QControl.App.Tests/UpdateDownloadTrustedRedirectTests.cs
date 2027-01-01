using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using QControl.App.Updates;
using QControl.Core.Updates;

namespace QControl.App.Tests;

/// <summary>
/// 更新下载的重定向链路：单跳实际发起 HTTP 请求、逐跳校验目标地址、
/// 保留 Range 头，并让安装包下载本身也能跟随重定向。
/// </summary>
public sealed class UpdateDownloadTrustedRedirectTests
{
    private sealed class LoopbackSource : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _stop = new();
        private readonly Task _loop;

        public string BaseUrl { get; }
        public Func<HttpListenerRequest, (int Status, string? Location, byte[] Body)> Handle { get; }

        public LoopbackSource(Func<HttpListenerRequest, (int Status, string? Location, byte[] Body)> handle)
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            BaseUrl = $"http://127.0.0.1:{port}/";
            Handle = handle;
            _listener.Prefixes.Add(BaseUrl);
            _listener.Start();
            _loop = Task.Run(RunAsync);
        }

        private async Task RunAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                catch (Exception) when (_stop.IsCancellationRequested) { break; }

                var (status, location, body) = Handle(ctx.Request);
                ctx.Response.StatusCode = status;
                if (location is not null) ctx.Response.RedirectLocation = location;
                ctx.Response.ContentLength64 = body.Length;
                try { await ctx.Response.OutputStream.WriteAsync(body).ConfigureAwait(false); }
                catch (HttpListenerException) { }
                ctx.Response.Close();
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            _listener.Close();
            try { _loop.GetAwaiter().GetResult(); } catch { }
            _stop.Dispose();
        }
    }

    private static string? OverrideTo(string baseUrl)
    {
        var prev = UpdateChecker.SourceOverride;
        UpdateChecker.SourceOverride = baseUrl;
        return prev;
    }

    [Fact]
    public async Task 重定向跟随所有跳且保留Range头()
    {
        var ranges = new List<string?>();
        using var src = new LoopbackSource(req =>
        {
            ranges.Add(req.Headers["Range"]);
            return req.Url!.AbsolutePath switch
            {
                "/start" => (302, "/middle", Array.Empty<byte>()),
                "/middle" => (302, "/final", Array.Empty<byte>()),
                "/final" => (200, null, Encoding.UTF8.GetBytes("payload")),
                _ => (404, null, Array.Empty<byte>()),
            };
        });
        var prev = OverrideTo(src.BaseUrl);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, src.BaseUrl + "start");
            request.Headers.Range = new RangeHeaderValue(0, 15);
            using var resp = await UpdateDownload.SendTrustedAsync(request, CancellationToken.None);

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal("payload", await resp.Content.ReadAsStringAsync());
            Assert.Equal(["bytes=0-15", "bytes=0-15", "bytes=0-15"], ranges);
        }
        finally { UpdateChecker.SourceOverride = prev; }
    }

    [Fact]
    public async Task SeeOther之后清除Range且不被首跳请求头带回来()
    {
        var ranges = new List<string?>();
        using var src = new LoopbackSource(req =>
        {
            ranges.Add(req.Headers["Range"]);
            return req.Url!.AbsolutePath switch
            {
                "/start" => (303, "/middle", Array.Empty<byte>()),
                "/middle" => (303, "/final", Array.Empty<byte>()),
                "/final" => (200, null, Encoding.UTF8.GetBytes("payload")),
                _ => (404, null, Array.Empty<byte>()),
            };
        });
        var prev = OverrideTo(src.BaseUrl);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, src.BaseUrl + "start");
            request.Headers.Range = new RangeHeaderValue(0, 15);
            using var resp = await UpdateDownload.SendTrustedAsync(request, CancellationToken.None);

            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            Assert.Equal(["bytes=0-15", null, null], ranges);
        }
        finally { UpdateChecker.SourceOverride = prev; }
    }

    [Fact]
    public async Task 重定向到非回环明文地址被拦下()
    {
        using var src = new LoopbackSource(_ => (302, "http://example.invalid/pkg.exe", Array.Empty<byte>()));
        var prev = OverrideTo(src.BaseUrl);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, src.BaseUrl + "start");
            await Assert.ThrowsAsync<HttpRequestException>(
                () => UpdateDownload.SendTrustedAsync(request, CancellationToken.None));
        }
        finally { UpdateChecker.SourceOverride = prev; }
    }

    [Fact]
    public async Task 重定向超过上限即停止()
    {
        using var src = new LoopbackSource(_ => (302, "/loop", Array.Empty<byte>()));
        var prev = OverrideTo(src.BaseUrl);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, src.BaseUrl + "loop");
            var ex = await Assert.ThrowsAsync<HttpRequestException>(
                () => UpdateDownload.SendTrustedAsync(request, CancellationToken.None));
            Assert.Contains("重定向次数过多", ex.Message);
        }
        finally { UpdateChecker.SourceOverride = prev; }
    }

    [Fact]
    public async Task 安装包下载跟随重定向并写入目标文件()
    {
        var payload = Encoding.UTF8.GetBytes("Q-Control installer test payload");
        using var src = new LoopbackSource(req => req.Url!.AbsolutePath switch
        {
            "/installer.exe" => (302, "/cdn/installer.exe", Array.Empty<byte>()),
            "/cdn/installer.exe" => (200, null, payload),
            _ => (404, null, Array.Empty<byte>()),
        });
        var prev = OverrideTo(src.BaseUrl);
        var temp = Path.Combine(Path.GetTempPath(), "qc-update-" + Guid.NewGuid().ToString("N") + ".exe");
        try
        {
            var url = src.BaseUrl + "installer.exe";
            var channel = new DownloadChannel("本地测试源", url, 0);
            var asset = new ReleaseAsset("installer.exe", payload.Length, url);
            await UpdateDownload.Instance.DownloadAsync(channel, asset, temp, 0, CancellationToken.None);

            Assert.Equal(payload, await File.ReadAllBytesAsync(temp));
        }
        finally
        {
            UpdateChecker.SourceOverride = prev;
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
