using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 本机观测到的固件功耗墙（`stock-pl.json`）与「这次开机是不是第一次启动」的判据。
/// 未验证机型靠它拿到"恢复默认"的依据，所以边界要钉死。
/// </summary>
public class FirmwarePlBookTests
{
    private static JsonObject Book => FirmwarePlBook.NewBook();

    [Fact]
    public void 记一条就能读回来()
    {
        var book = Book;
        Assert.True(FirmwarePlBook.Put(book, "dev-a", 110, 157, "boot", "2026-11-29 13:00:00"));

        var e = FirmwarePlBook.Get(book, "dev-a");
        Assert.NotNull(e);
        Assert.Equal(110, e!.Value.Pl1);
        Assert.Equal(157, e.Value.Pl2);
        Assert.Equal("boot", e.Value.Source);
        Assert.Equal(1, e.Value.Samples);
    }

    [Fact]
    public void 同值只加次数_首次时间不被覆盖()
    {
        var book = Book;
        FirmwarePlBook.Put(book, "dev-a", 110, 157, "boot", "2026-11-29 13:00:00");
        FirmwarePlBook.Put(book, "dev-a", 110, 157, "boot", "2026-11-30 08:00:00");

        var e = FirmwarePlBook.Get(book, "dev-a")!.Value;
        Assert.Equal(2, e.Samples);
        Assert.Equal("2026-11-29 13:00:00", e.At);
    }

    [Fact]
    public void 值变了要覆盖_旧值留在prev里()
    {
        var book = Book;
        FirmwarePlBook.Put(book, "dev-a", 110, 157, "boot", "2026-11-29 13:00:00");
        FirmwarePlBook.Put(book, "dev-a", 90, 120, "boot", "2026-11-30 08:00:00");

        var e = FirmwarePlBook.Get(book, "dev-a")!.Value;
        Assert.Equal(90, e.Pl1);
        Assert.Equal(1, e.Samples);

        var prev = book["devices"]!["dev-a"]!["firmware"]!["prev"]!.AsObject();
        Assert.Equal(110, prev["pl1"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(10, 157)]      // PL1 低于下限
    [InlineData(110, 10)]      // PL2 低于下限
    [InlineData(110, 500)]     // 超硬顶
    [InlineData(160, 120)]     // PL2 < PL1
    public void 不合理的一律不记(int pl1, int pl2)
    {
        var book = Book;
        Assert.False(FirmwarePlBook.Put(book, "dev-a", pl1, pl2, "boot", "2026-11-29 13:00:00"));
        Assert.Null(FirmwarePlBook.Get(book, "dev-a"));
    }

    [Fact]
    public void 设备之间不串()
    {
        var book = Book;
        FirmwarePlBook.Put(book, "dev-a", 110, 157, "boot", "2026-11-29 13:00:00");
        FirmwarePlBook.Put(book, "dev-b", 90, 120, "boot", "2026-11-29 13:00:00");

        Assert.Equal(110, FirmwarePlBook.Get(book, "dev-a")!.Value.Pl1);
        Assert.Equal(90, FirmwarePlBook.Get(book, "dev-b")!.Value.Pl1);
    }

    [Fact]
    public void 手改坏了当没记过()
    {
        var bad = JsonNode.Parse("""{"devices":{"dev-a":{"firmware":{"pl1":"abc","pl2":157}}}}""")!.AsObject();
        Assert.Null(FirmwarePlBook.Get(bad, "dev-a"));

        var over = JsonNode.Parse("""{"devices":{"dev-a":{"firmware":{"pl1":300,"pl2":100}}}}""")!.AsObject();
        Assert.Null(FirmwarePlBook.Get(over, "dev-a"));
    }

    // ---- 「这次开机是不是第一次启动」----

    [Theory]
    [InlineData(0)]
    [InlineData(180)]
    public void 首次运行_三分钟内可以采(long uptime) => Assert.True(BootSession.IsFresh(uptime, null));

    [Fact]
    public void 首次运行_超过三分钟不采() => Assert.False(BootSession.IsFresh(181, null));

    [Fact]
    public void uptime回退说明机器重启过_登录再慢也能采()
    {
        Assert.True(BootSession.IsFresh(100, 20 * 3600));     // 上次跑了 20 小时，现在才 100 秒 ⇒ 重启过
        Assert.True(BootSession.IsFresh(2400, 30 * 3600));    // 开机 40 分钟才启动也照样采
    }

    [Fact]
    public void 同一次开机里再启动就不采()
    {
        Assert.False(BootSession.IsFresh(3600, 120));
        Assert.False(BootSession.IsFresh(600, 600));
    }
}
