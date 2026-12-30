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

    // ---- 只有 PL2 的观测（MCHBAR 固件副本，全机型通用兜底）----

    [Fact]
    public void 只记PL2也能读回来_且不冒充完整固件墙()
    {
        var book = Book;
        Assert.True(FirmwarePlBook.PutPl2Only(book, "dev-a", 157, "mchbar", "2026-12-30 11:00:00"));

        var e = FirmwarePlBook.Pl2Only(book, "dev-a");
        Assert.NotNull(e);
        Assert.Equal(157, e!.Value.Pl2);
        Assert.Equal("mchbar", e.Value.Source);
        Assert.Equal(1, e.Value.Samples);
        Assert.Null(FirmwarePlBook.Get(book, "dev-a"));
    }

    [Fact]
    public void 只记PL2同值加次数_异值留prev()
    {
        var book = Book;
        FirmwarePlBook.PutPl2Only(book, "dev-a", 157, "mchbar", "2026-12-30 11:00:00");
        FirmwarePlBook.PutPl2Only(book, "dev-a", 157, "mchbar", "2026-12-30 12:00:00");
        var same = FirmwarePlBook.Pl2Only(book, "dev-a")!.Value;
        Assert.Equal(2, same.Samples);
        Assert.Equal("2026-12-30 11:00:00", same.At);

        FirmwarePlBook.PutPl2Only(book, "dev-a", 200, "mchbar", "2026-12-30 13:00:00");
        var changed = FirmwarePlBook.Pl2Only(book, "dev-a")!.Value;
        Assert.Equal(200, changed.Pl2);
        Assert.Equal(1, changed.Samples);
        Assert.Equal(157, book["devices"]!["dev-a"]!["pl2_only"]!["prev"]!["pl2"]!.GetValue<int>());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    [InlineData(500)]
    public void 只记PL2越界一律不记(int pl2)
    {
        var book = Book;
        Assert.False(FirmwarePlBook.PutPl2Only(book, "dev-a", pl2, "mchbar", "2026-12-30 11:00:00"));
        Assert.Null(FirmwarePlBook.Pl2Only(book, "dev-a"));
    }

    [Fact]
    public void 完整观测与PL2观测各存各的_设备之间不串()
    {
        var book = Book;
        FirmwarePlBook.Put(book, "dev-a", 110, 157, "boot", "2026-11-29 13:00:00");
        FirmwarePlBook.PutPl2Only(book, "dev-b", 200, "mchbar", "2026-12-30 11:00:00");

        Assert.Equal((110, 157), (FirmwarePlBook.Get(book, "dev-a")!.Value.Pl1,
                                  FirmwarePlBook.Get(book, "dev-a")!.Value.Pl2));
        Assert.Null(FirmwarePlBook.Pl2Only(book, "dev-a"));
        Assert.Null(FirmwarePlBook.Get(book, "dev-b"));
        Assert.Equal(200, FirmwarePlBook.Pl2Only(book, "dev-b")!.Value.Pl2);
    }

    [Fact]
    public void 手改坏的PL2观测当没记过()
    {
        var bad = JsonNode.Parse("""{"devices":{"dev-a":{"pl2_only":{"pl2":"abc"}}}}""")!.AsObject();
        Assert.Null(FirmwarePlBook.Pl2Only(bad, "dev-a"));

        var over = JsonNode.Parse("""{"devices":{"dev-a":{"pl2_only":{"pl2":500}}}}""")!.AsObject();
        Assert.Null(FirmwarePlBook.Pl2Only(over, "dev-a"));
    }

    // ---- 按档动态 PL1 的本机观测（档案缺 power.dptf_pl1_by_mode 时的复位默认值）----

    [Fact]
    public void 按档PL1观测记下来能按档读回()
    {
        var book = Book;
        Assert.True(FirmwarePlBook.PutDptf(book, "dev-a", "game", 55, "mchbar", "2026-12-30 21:00:00"));
        Assert.True(FirmwarePlBook.PutDptf(book, "dev-a", "office", 35, "mchbar", "2026-12-30 21:10:00"));

        Assert.Equal(55, FirmwarePlBook.DptfOf(book, "dev-a", "game"));
        Assert.Equal(35, FirmwarePlBook.DptfOf(book, "dev-a", "office"));
        Assert.Null(FirmwarePlBook.DptfOf(book, "dev-a", "beast"));
    }

    [Fact]
    public void 按档PL1只抬不降_避免温控瞬态压成复位默认()
    {
        var book = Book;
        Assert.True(FirmwarePlBook.PutDptf(book, "dev-a", "game", 40, "mchbar", "2026-12-30 21:00:00"));
        Assert.False(FirmwarePlBook.PutDptf(book, "dev-a", "game", 30, "mchbar", "2026-12-30 21:01:00"));
        Assert.False(FirmwarePlBook.PutDptf(book, "dev-a", "game", 40, "mchbar", "2026-12-30 21:02:00"));
        Assert.Equal(40, FirmwarePlBook.DptfOf(book, "dev-a", "game"));

        Assert.True(FirmwarePlBook.PutDptf(book, "dev-a", "game", 55, "mchbar", "2026-12-30 21:10:00"));
        Assert.Equal(55, FirmwarePlBook.DptfOf(book, "dev-a", "game"));
        Assert.Equal(40, book["devices"]!["dev-a"]!["dptf_by_mode"]!["game"]!["prev"]!.GetValue<int>());
        Assert.Null(FirmwarePlBook.Get(book, "dev-a"));   // 不冒充完整固件墙
    }

    [Theory]
    [InlineData(0, "game")]
    [InlineData(10, "game")]
    [InlineData(500, "game")]
    [InlineData(55, "")]
    public void 按档PL1非法观测不记(int pl1, string mode)
    {
        var book = Book;
        Assert.False(FirmwarePlBook.PutDptf(book, "dev-a", mode, pl1, "mchbar", "2026-12-30 21:00:00"));
        Assert.Null(FirmwarePlBook.DptfOf(book, "dev-a", "game"));
    }

    [Fact]
    public void 按档PL1设备之间不串_手改坏了当没记过()
    {
        var book = Book;
        FirmwarePlBook.PutDptf(book, "dev-a", "game", 55, "mchbar", "2026-12-30 21:00:00");
        FirmwarePlBook.PutDptf(book, "dev-b", "game", 80, "mchbar", "2026-12-30 21:00:00");
        Assert.Equal(55, FirmwarePlBook.DptfOf(book, "dev-a", "game"));
        Assert.Equal(80, FirmwarePlBook.DptfOf(book, "dev-b", "game"));

        var bad = JsonNode.Parse("""{"devices":{"dev-a":{"dptf_by_mode":{"game":"abc"}}}}""")!.AsObject();
        Assert.Null(FirmwarePlBook.DptfOf(bad, "dev-a", "game"));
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
