using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http;

namespace QControl.App.Tests;

public class SerialCacheTests
{
    private static readonly JsonSerializerOptions Opts = new();

    // ================================================================ ForFrame（/api/status）

    [Fact]
    public void 同一帧引用只序列化一次()
    {
        var cache = new SerialCache();
        var frame = new JsonObject { ["a"] = 1, ["b"] = "x" };
        var b1 = cache.ForFrame(frame, Opts);
        var b2 = cache.ForFrame(frame, Opts);
        Assert.Same(b1, b2);
        Assert.Equal("""{"a":1,"b":"x"}""", Encoding.UTF8.GetString(b1));
    }

    [Fact]
    public void 换了帧引用就重新序列化()
    {
        var cache = new SerialCache();
        var f1 = new JsonObject { ["a"] = 1 };
        var f2 = new JsonObject { ["a"] = 2 };
        var b1 = cache.ForFrame(f1, Opts);
        var b2 = cache.ForFrame(f2, Opts);
        Assert.NotSame(b1, b2);
        Assert.Equal("""{"a":1}""", Encoding.UTF8.GetString(b1));
        Assert.Equal("""{"a":2}""", Encoding.UTF8.GetString(b2));
    }

    [Fact]
    public void 内容相同的两棵树也按引用区分()
    {
        // 帧树只读，内容相同 ≠ 同一帧：缓存只认引用，不深比较（省的就是比较本身）。
        var cache = new SerialCache();
        var b1 = cache.ForFrame(new JsonObject { ["a"] = 1 }, Opts);
        var b2 = cache.ForFrame(new JsonObject { ["a"] = 1 }, Opts);
        Assert.NotSame(b1, b2);
        Assert.Equal(b1, b2);
    }

    // ================================================================ ForVersion（/api/history）

    [Fact]
    public void 版本没变复用字节_不再调构建()
    {
        var cache = new SerialCache();
        var builds = 0;
        var b1 = cache.ForVersion(7, () => { builds++; return [1]; });
        var b2 = cache.ForVersion(7, () => { builds++; return [2]; });
        Assert.Same(b1, b2);
        Assert.Equal(1, builds);
        Assert.Equal(new byte[] { 1 }, b2);
    }

    [Fact]
    public void 版本前进就重建字节()
    {
        var cache = new SerialCache();
        var b1 = cache.ForVersion(1, () => new byte[] { 1 });
        var b2 = cache.ForVersion(2, () => new byte[] { 1, 2 });
        Assert.NotSame(b1, b2);
        Assert.Equal(new byte[] { 1, 2 }, b2);
    }

    [Fact]
    public void 首次调用必然构建()
    {
        var cache = new SerialCache();
        var builds = 0;
        cache.ForVersion(0, () => { builds++; return new byte[] { 9 }; });
        Assert.Equal(1, builds);
    }

    [Fact]
    public void 同一实例混用按帧与按版本缓存互不串扰()
    {
        var cache = new SerialCache();
        var frame = new JsonObject { ["a"] = 1 };
        var frameBytes = cache.ForFrame(frame, Opts);
        var versionBytes = cache.ForVersion(3, () => [7]);

        Assert.Equal("""{"a":1}""", Encoding.UTF8.GetString(frameBytes));
        Assert.Equal(new byte[] { 7 }, versionBytes);
        Assert.Same(frameBytes, cache.ForFrame(frame, Opts));
        Assert.Same(versionBytes, cache.ForVersion(3, () => [8]));
    }
}
