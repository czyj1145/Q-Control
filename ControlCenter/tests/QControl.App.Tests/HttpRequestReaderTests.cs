using System.IO;
using System.Text;
using QControl.App.Http;

namespace QControl.App.Tests;

public class HttpRequestReaderTests
{
    private static readonly MiniHttpServer Server = new(0, _ => throw new InvalidOperationException());
    private const string Post = "post /test?q=1 HTTP/1.1\r\nHost: localhost\r\nContent-Type: application/json\r\n";

    private sealed class Segments(byte[] bytes, int chunk) : MemoryStream(bytes)
    {
        public int Reads { get; private set; }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            Reads++;
            return base.ReadAsync(buffer[..Math.Min(chunk, buffer.Length)], token);
        }
    }

    private static Segments Input(string text, int chunk = int.MaxValue) => new(Encoding.UTF8.GetBytes(text), chunk);

    [Fact]
    public async Task 分隔符和中文正文可以在任意位置分包()
    {
        const string body = """{"name":"测试"}""";
        var head = Post + $"Content-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n";
        var message = head + body + "GET /extra HTTP/1.1\r\n\r\n";
        for (int size = 1; size <= message.Length; size++)
        {
            using var input = Input(message, size);
            Assert.Equal(new ApiRequest("POST", "/test", "q=1", body), await Server.ReadRequestAsync(input));
            if (size == message.Length) Assert.Equal(1, input.Reads);
        }
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(2048)]
    [InlineData(4096)]
    [InlineData(8192)]
    public async Task 扩容保留跨界分隔符及预读正文(int size)
    {
        var body = new string('字', 4000);
        var header = Post + "Content-Length: 12000\r\nX: ";
        foreach (int offset in new[] { -5, -3, -2, -1, 0 })
        {
            using var input = Input(header.PadRight(size + offset, 'x') + "\r\n\r\n" + body);
            Assert.Equal(body, (await Server.ReadRequestAsync(input))?.Body);
        }
    }

    [Fact]
    public async Task 大正文保留预读部分且不带入多余字节()
    {
        var body = new string('字', 11000);
        using var input = Input(Post + $"Content-Length: 33000\r\n\r\n{body}extra", 2049);
        var request = await Server.ReadRequestAsync(input);
        Assert.Equal(body, request?.Body);
    }

    [Fact]
    public async Task 按含分隔符的字节数检查头部上限()
    {
        const string first = "GET / HTTP/1.1\r\nX: ";
        var head = first.PadRight(16384 - 4, 'a');
        using var exact = Input(head + "\r\n\r\n");
        Assert.Equal("/", (await Server.ReadRequestAsync(exact))?.Path);
        using var oversized = Input(head + "x\r\n\r\n");
        await Assert.ThrowsAsync<MiniHttpServer.BadRequestException>(() => Server.ReadRequestAsync(oversized));
    }

    [Fact]
    public async Task 空连接和重叠回车及重复头仍沿用原语义()
    {
        using var empty = Input("");
        Assert.Null(await Server.ReadRequestAsync(empty));
        using var input = Input(Post + "Content-Length: 2\r\ncontent-length: 20\r\r\n\r\n{}extra", 1);
        Assert.Equal("{}", (await Server.ReadRequestAsync(input))?.Body);
    }

    [Theory]
    [InlineData("GET /\r\n")]
    [InlineData("invalid\r\n\r\n")]
    [InlineData(Post + "Content-Length: 5\r\n\r\n{}")]
    [InlineData(Post + "Content-Length: -1\r\n\r\n")]
    [InlineData(Post + "Content-Length: abc\r\n\r\n")]
    [InlineData(Post + "Content-Length: 4194305\r\n\r\n")]
    [InlineData(Post + "Transfer-Encoding: chunked\r\n\r\n")]
    public async Task 不完整或非法请求一律拒绝(string message)
    {
        using var input = Input(message);
        await Assert.ThrowsAsync<MiniHttpServer.BadRequestException>(() => Server.ReadRequestAsync(input));
    }

    [Theory]
    [InlineData("Host: example.org")]
    [InlineData("Origin: null")]
    [InlineData("Sec-Fetch-Site: cross-site")]
    [InlineData("Content-Type: text/plain")]
    public async Task 正文已同包到达也必须校验来源(string header)
    {
        using var input = Input($"POST /test HTTP/1.1\r\n{header}\r\nContent-Length: 2\r\n\r\n{{}}");
        await Assert.ThrowsAsync<MiniHttpServer.ForbiddenException>(() => Server.ReadRequestAsync(input));
    }
}
