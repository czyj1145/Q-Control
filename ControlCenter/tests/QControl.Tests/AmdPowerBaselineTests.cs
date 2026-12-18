using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// AMD 固件基线（`amd-power-baseline.json`）：读数带浮点尾数，但账本只记整瓦；
/// 它是「复位是否回到固件值」的唯一本机依据，边界要像 Intel 的 stock-pl.json 一样钉死。
/// </summary>
public class AmdPowerBaselineTests
{
    private static JsonObject Book => AmdPowerBaseline.NewBook();

    [Fact]
    public void 记一条就能读回来()
    {
        var book = Book;
        Assert.True(AmdPowerBaseline.Put(book, "dev-a", 55, 65, 102, "boot", "2026-12-18 10:00:00"));

        var e = AmdPowerBaseline.Get(book, "dev-a");
        Assert.NotNull(e);
        Assert.Equal(55, e!.Value.Spl);
        Assert.Equal(65, e.Value.Sppt);
        Assert.Equal(102, e.Value.Fppt);
        Assert.Equal("boot", e.Value.Source);
        Assert.Equal(1, e.Value.Samples);
    }

    [Fact]
    public void 同值只加次数_首次时间不被覆盖()
    {
        var book = Book;
        AmdPowerBaseline.Put(book, "dev-a", 55, 65, 102, "boot", "2026-12-18 10:00:00");
        AmdPowerBaseline.Put(book, "dev-a", 55, 65, 102, "reset", "2026-12-18 11:00:00");

        var e = AmdPowerBaseline.Get(book, "dev-a")!.Value;
        Assert.Equal(2, e.Samples);
        Assert.Equal("2026-12-18 10:00:00", e.At);
        Assert.Equal("boot", e.Source);
    }

    [Fact]
    public void 值变了要覆盖_旧值留在prev里()
    {
        var book = Book;
        AmdPowerBaseline.Put(book, "dev-a", 55, 65, 102, "boot", "2026-12-18 10:00:00");
        AmdPowerBaseline.Put(book, "dev-a", 45, 35, 65, "boot", "2026-12-19 10:00:00");

        var e = AmdPowerBaseline.Get(book, "dev-a")!.Value;
        Assert.Equal(45, e.Spl);
        Assert.Equal(35, e.Sppt);
        Assert.Equal(65, e.Fppt);
        Assert.Equal(1, e.Samples);

        var prev = book["devices"]!["dev-a"]!["firmware"]!["prev"]!.AsObject();
        Assert.Equal(55, prev["spl_w"]!.GetValue<int>());
        Assert.Equal(102, prev["fppt_w"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(0, 65, 102)]    // SPL 低于下限
    [InlineData(55, 0, 102)]    // sPPT 低于下限
    [InlineData(55, 65, 301)]   // 超硬顶
    [InlineData(55, 110, 102)]  // sPPT > fPPT
    public void 不合理的一律不记(int spl, int sppt, int fppt)
    {
        var book = Book;
        Assert.False(AmdPowerBaseline.Put(book, "dev-a", spl, sppt, fppt, "boot", "2026-12-18 10:00:00"));
        Assert.Null(AmdPowerBaseline.Get(book, "dev-a"));
    }

    [Fact]
    public void 设备之间不串()
    {
        var book = Book;
        AmdPowerBaseline.Put(book, "dev-a", 55, 65, 102, "boot", "2026-12-18 10:00:00");
        AmdPowerBaseline.Put(book, "dev-b", 45, 35, 65, "boot", "2026-12-18 10:00:00");

        Assert.Equal(55, AmdPowerBaseline.Get(book, "dev-a")!.Value.Spl);
        Assert.Equal(45, AmdPowerBaseline.Get(book, "dev-b")!.Value.Spl);
    }

    [Fact]
    public void 手改坏了当没记过()
    {
        var bad = JsonNode.Parse("""{"devices":{"dev-a":{"firmware":{"spl_w":"abc","sppt_w":65,"fppt_w":102}}}}""")!.AsObject();
        Assert.Null(AmdPowerBaseline.Get(bad, "dev-a"));

        var over = JsonNode.Parse("""{"devices":{"dev-a":{"firmware":{"spl_w":55,"sppt_w":110,"fppt_w":102}}}}""")!.AsObject();
        Assert.Null(AmdPowerBaseline.Get(over, "dev-a"));
    }

    [Fact]
    public void 读回的浮点尾数不算偏差()
    {
        var e = new AmdPowerBaseline.Entry(55, 65, 102, "boot", "2026-12-18 10:00:00", 1);
        var live = new DragonRangePpt(55.000004f, 102.00001f, 65f);
        Assert.True(AmdPowerBaseline.Matches(e, live));
    }

    [Fact]
    public void 任意一项变了都不算回到基线()
    {
        var e = new AmdPowerBaseline.Entry(55, 65, 102, "boot", "2026-12-18 10:00:00", 1);
        Assert.False(AmdPowerBaseline.Matches(e, new DragonRangePpt(45, 102, 65)));
        Assert.False(AmdPowerBaseline.Matches(e, new DragonRangePpt(55, 102, 35)));
        Assert.False(AmdPowerBaseline.Matches(e, new DragonRangePpt(55, 65, 102.2f)));
    }

    [Fact]
    public void uptime回退说明机器重启过()
    {
        var book = Book;
        AmdPowerBaseline.SetLastUptime(book, 30 * 3600);
        Assert.True(BootSession.IsFresh(100, AmdPowerBaseline.LastUptime(book)));
    }

    [Fact]
    public void 按性能档分开记互不覆盖()
    {
        var book = Book;
        Assert.True(AmdPowerBaseline.Put(book, "dev-a", 45, 45, 45, "boot", "2026-12-18 10:00:00", "office"));
        Assert.True(AmdPowerBaseline.Put(book, "dev-a", 55, 65, 102, "reset", "2026-12-18 10:05:00", "game"));
        Assert.True(AmdPowerBaseline.Put(book, "dev-a", 75, 90, 108, "ec-zero", "2026-12-18 10:10:00", "beast"));

        Assert.Equal(45, AmdPowerBaseline.GetMode(book, "dev-a", "office")!.Value.Spl);
        Assert.Equal(65, AmdPowerBaseline.GetMode(book, "dev-a", "game")!.Value.Sppt);
        Assert.Equal(108, AmdPowerBaseline.GetMode(book, "dev-a", "beast")!.Value.Fppt);
        Assert.Null(AmdPowerBaseline.GetMode(book, "dev-a", "missing"));
        Assert.Null(AmdPowerBaseline.GetMode(book, "dev-a", null));
    }

    [Fact]
    public void 按档读取不回退旧单条但Get仍兼容旧文件()
    {
        var legacy = JsonNode.Parse("""{"devices":{"dev-a":{"firmware":{"spl_w":45,"sppt_w":45,"fppt_w":45,"source":"boot","at":"t","samples":1}}}}""")!.AsObject();
        Assert.Equal(45, AmdPowerBaseline.Get(legacy, "dev-a")!.Value.Spl);
        Assert.Equal(45, AmdPowerBaseline.Get(legacy, "dev-a", "office")!.Value.Spl);
        Assert.Null(AmdPowerBaseline.GetMode(legacy, "dev-a", "office"));

        AmdPowerBaseline.Put(legacy, "dev-a", 55, 65, 102, "reset", "t2", "game");
        Assert.Equal(55, AmdPowerBaseline.GetMode(legacy, "dev-a", "game")!.Value.Spl);
        Assert.Null(AmdPowerBaseline.GetMode(legacy, "dev-a", "office"));
    }
}
