using System.IO;
using System.Text.Json.Nodes;
using QControl.App.Ui.Views;

namespace QControl.App.Tests;

/// <summary>「退出后从磁盘找回上次采集包」的纯逻辑回归。</summary>
public class AdoptPackRestoreTests
{
    [Fact]
    public void 从采集包还原提交页字段()
    {
        var pack = JsonNode.Parse("""
            {
              "profile_draft": {
                "name": "测试机型",
                "ec": { "layout_verified": true }
              },
              "samples": [ {}, {}, {} ],
              "write_test": {
                "mode": "manual",
                "perf": { "effective": true },
                "backlight": { "effective": false }
              },
              "fan_rpm": { "count": 2, "declared": 3 },
              "hardware_answers": { "fans": "两把" }
            }
            """)!.AsObject();

        var r = AboutView.AdoptResponseFromPack(pack);

        Assert.Equal("测试机型", r["name"]?.GetValue<string>());
        Assert.Equal(3, r["samples"]?.GetValue<int>());
        Assert.True(r["layout_verified"]?.GetValue<bool>());
        Assert.Equal("manual", r["probe"]?.GetValue<string>());
        Assert.True(r["writes_verified"]?["perf"]?.GetValue<bool>());
        Assert.False(r["writes_verified"]?["backlight"]?.GetValue<bool>());
        Assert.Equal(2, r["fan_rpm"]?["count"]?.GetValue<int>());
        Assert.Equal("两把", r["hardware_answers"]?["fans"]?.GetValue<string>());
    }

    [Fact]
    public void 缺写入段时按没验证处理()
    {
        var r = AboutView.AdoptResponseFromPack(new JsonObject());

        Assert.Equal("manual", r["probe"]?.GetValue<string>());
        Assert.False(r["writes_verified"]?["perf"]?.GetValue<bool>());
        Assert.False(r["writes_verified"]?["backlight"]?.GetValue<bool>());
        Assert.Equal(0, r["samples"]?.GetValue<int>());
    }

    [Fact]
    public void 选最新的采集包Json()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qc-adopt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var older = Path.Combine(dir, "adopt-A-20260101-000000.json");
            var newer = Path.Combine(dir, "adopt-B-20260102-000000.json");
            var txt = Path.Combine(dir, "adopt-B-20260102-000000.txt");
            var other = Path.Combine(dir, "cc-20260103.log");
            foreach (var f in new[] { older, newer, txt, other }) File.WriteAllText(f, "x");
            File.SetLastWriteTimeUtc(older, new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(newer, new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));
            File.SetLastWriteTimeUtc(txt, new DateTime(2026, 1, 3, 0, 0, 0, DateTimeKind.Utc));
            var names = Directory.GetFiles(dir).Select(Path.GetFileName).OfType<string>().ToList();

            Assert.Equal(newer, AboutView.NewestPack(dir, names));
            Assert.Equal(newer, AboutView.NewestPack(dir, null));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }
}
