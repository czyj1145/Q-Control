using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using QControl.App;

namespace QControl.App.Tests;

/// <summary>
/// 自定义背景图的文件管理规则（<see cref="QControl.App.WallpaperStore"/>）：
/// 导入只认图片后缀、只拷不改源、state\ 里不堆旧后缀孤儿、配置里的路径注入读不出来。
/// </summary>
public class WallpaperStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "qcontrol-wallpaper-" + Guid.NewGuid().ToString("N"));

    private string StateDir => Path.Combine(_dir, "state");

    public WallpaperStoreTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* 临时目录删不掉就算了 */ }
    }

    [Fact]
    public void 导入拷贝进state并只记文件名()
    {
        var src = Path.Combine(_dir, "photo.jpg");
        File.WriteAllBytes(src, [1, 2, 3]);

        var (name, error) = WallpaperStore.Import(_dir, src);

        Assert.Null(error);
        Assert.Equal("wallpaper.jpg", name);
        Assert.True(File.Exists(Path.Combine(StateDir, "wallpaper.jpg")));
        // 拷贝不移动：源文件删了背景还在
        File.Delete(src);
        Assert.Equal(Path.Combine(StateDir, "wallpaper.jpg"), WallpaperStore.Resolve(_dir, name));
    }

    [Fact]
    public void 非图片后缀拒绝导入()
    {
        var src = Path.Combine(_dir, "evil.exe");
        File.WriteAllBytes(src, [1]);

        var (name, error) = WallpaperStore.Import(_dir, src);

        Assert.Null(name);
        Assert.NotNull(error);
        // 拒收就不该留下任何东西
        Assert.False(Directory.Exists(StateDir));
    }

    [Fact]
    public void 换图清掉旧后缀不留孤儿()
    {
        var src1 = Path.Combine(_dir, "a.png");
        File.WriteAllBytes(src1, [1]);
        WallpaperStore.Import(_dir, src1);
        var src2 = Path.Combine(_dir, "b.jpg");
        File.WriteAllBytes(src2, [2]);
        WallpaperStore.Import(_dir, src2);

        Assert.False(File.Exists(Path.Combine(StateDir, "wallpaper.png")));
        Assert.True(File.Exists(Path.Combine(StateDir, "wallpaper.jpg")));
    }

    [Fact]
    public void 落键失败时旧图按原文件名保留()
    {
        var oldSrc = Path.Combine(_dir, "a.png");
        File.WriteAllBytes(oldSrc, [0xAA, 0xBB]);
        Assert.Null(WallpaperStore.Import(_dir, oldSrc).Error);
        var newSrc = Path.Combine(_dir, "b.jpg");
        File.WriteAllBytes(newSrc, [0xCC, 0xDD]);

        var (name, error) = WallpaperStore.Import(_dir, newSrc, _ => "保存失败");

        Assert.Null(name);
        Assert.Equal("保存失败", error);
        Assert.Equal([0xAA, 0xBB], File.ReadAllBytes(Path.Combine(StateDir, "wallpaper.png")));
        Assert.False(File.Exists(Path.Combine(StateDir, "wallpaper.jpg")));
        // 临时文件与备份都清理干净，state\ 里不堆孤儿
        Assert.Single(Directory.EnumerateFiles(StateDir));
    }

    [Fact]
    public void 选中当前背景图文件本身不会把它删掉()
    {
        var src = Path.Combine(_dir, "a.png");
        File.WriteAllBytes(src, [0xAA, 0xBB]);
        Assert.Null(WallpaperStore.Import(_dir, src).Error);
        var current = Path.Combine(StateDir, "wallpaper.png");

        var (name, error) = WallpaperStore.Import(_dir, current);

        Assert.Null(error);
        Assert.Equal("wallpaper.png", name);
        Assert.Equal([0xAA, 0xBB], File.ReadAllBytes(current));
        Assert.Single(Directory.EnumerateFiles(StateDir));
    }

    [Fact]
    public void 配置里的路径注入读不出来()
    {
        Assert.Null(WallpaperStore.Resolve(_dir, @"C:\Windows\win.ini"));
        Assert.Null(WallpaperStore.Resolve(_dir, "..\\..\\win.ini"));
        Assert.Null(WallpaperStore.Resolve(_dir, "wallpaper.jpg"));   // 后缀合法但文件不存在
        Assert.Null(WallpaperStore.Resolve(null, "wallpaper.jpg"));   // 没有配置目录
    }

    [Fact]
    public void 恢复默认清空state里的背景()
    {
        var src = Path.Combine(_dir, "a.png");
        File.WriteAllBytes(src, [1]);
        WallpaperStore.Import(_dir, src);

        WallpaperStore.DeleteAll(StateDir);

        Assert.False(File.Exists(Path.Combine(StateDir, "wallpaper.png")));
        Assert.Null(WallpaperStore.Resolve(_dir, "wallpaper.png"));
        // 幂等：目录已经没有文件再清一次不抛
        WallpaperStore.DeleteAll(StateDir);
    }

    /// <summary>用 WPF 自带编码器生成一张纯色 PNG。</summary>
    private static byte[] Png(Color c, int width, int height)
    {
        var stride = width * 4;
        var pixels = new byte[height * stride];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                pixels[y * stride + x * 4] = c.B;
                pixels[y * stride + x * 4 + 1] = c.G;
                pixels[y * stride + x * 4 + 2] = c.R;
                pixels[y * stride + x * 4 + 3] = 0xFF;
            }
        var frame = BitmapFrame.Create(BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, stride));
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(frame);
        using var ms = new MemoryStream();
        enc.Save(ms);
        return ms.ToArray();
    }

    [Fact]
    public void 同名换图解码到新内容()
    {
        // 回归：文件名固定是 wallpaper.<后缀>，内容换了路径不变 —— 解码不能吃任何按
        // 路径缓存的旧结果，否则换图后界面一直显示上一张。
        var p = Path.Combine(StateDir, "wallpaper.png");
        Directory.CreateDirectory(StateDir);
        File.WriteAllBytes(p, Png(Colors.Red, 2, 2));
        var first = FirstPixel((BitmapSource)WallpaperStore.Decode(p)!);

        File.WriteAllBytes(p, Png(Colors.Blue, 2, 2));
        var second = FirstPixel((BitmapSource)WallpaperStore.Decode(p)!);

        Assert.Equal((byte)0xFF, first.r);                // 红：R=FF
        Assert.Equal((byte)0x00, first.b);
        Assert.Equal((byte)0x00, second.r);               // 蓝：R=00
        Assert.Equal((byte)0xFF, second.b);
    }

    [Fact]
    public void 小图不放大()
    {
        // DecodePixelWidth 只该用来压大图：小图被放大到 2560 宽白白吃显存
        var p = Path.Combine(StateDir, "wallpaper.png");
        Directory.CreateDirectory(StateDir);
        File.WriteAllBytes(p, Png(Colors.Red, 320, 200));

        var img = Assert.IsAssignableFrom<BitmapSource>(WallpaperStore.Decode(p));

        Assert.Equal(320, img.PixelWidth);
        Assert.Equal(200, img.PixelHeight);
    }

    [Fact]
    public void 超限横图按宽度压到两千五百六十()
    {
        var p = Path.Combine(StateDir, "wallpaper.png");
        Directory.CreateDirectory(StateDir);
        File.WriteAllBytes(p, Png(Colors.Red, 3000, 200));

        var img = Assert.IsAssignableFrom<BitmapSource>(WallpaperStore.Decode(p));

        Assert.Equal(WallpaperStore.MaxDecodeSide, img.PixelWidth);
        Assert.Equal(170, img.PixelHeight);               // 200 × 2560/3000 ≈ 171，解码器取整
    }

    [Fact]
    public void 超限竖图按高度压到两千五百六十()
    {
        // 回归：固定压宽度会把竖图解成 2560 宽 × 巨高（内存失控），竖图必须按高度夹
        var p = Path.Combine(StateDir, "wallpaper.png");
        Directory.CreateDirectory(StateDir);
        File.WriteAllBytes(p, Png(Colors.Red, 200, 3000));

        var img = Assert.IsAssignableFrom<BitmapSource>(WallpaperStore.Decode(p));

        Assert.Equal(WallpaperStore.MaxDecodeSide, img.PixelHeight);
        Assert.Equal(170, img.PixelWidth);
    }

    private static (byte r, byte b) FirstPixel(BitmapSource src)
    {
        // DecodePixelWidth=2560 会把小源图放大解码，只取左上角一个像素
        var px = new byte[4];
        src.CopyPixels(new System.Windows.Int32Rect(0, 0, 1, 1), px, 4, 0);
        return (px[2], px[0]);                            // BGRA
    }
}
