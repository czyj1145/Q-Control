using QControl.Shared;

namespace QControl.Tests;

/// <summary>
/// 卸载前读/清 Q-Control 配置的那份解析（`Shared/VendorRelease.cs`）。
/// 安装器是 net48，没有 System.Text.Json；读错或改坏 model.json 会让卸载把
/// 原厂服务启动类型恢复错，或把整份配置弄丢。
/// </summary>
public sealed class VendorReleaseConfigTests
{
    [Fact]
    public void Reads_vendor_block_and_service_start_from_model()
    {
        const string json = """
        {
          "presets": {
            "ui": { "osd_mode": "ours", "theme": "dark" },
            "vendor": {
              "block_autostart": true,
              "kill_on_start": false,
              "service_start_type": "auto"
            }
          },
          "factory_specs": { "x": 1.5, "n": null, "arr": [true, false] }
        }
        """;

        var cfg = VendorReleaseConfig.FromModelJson(json);

        Assert.True(cfg.Present);
        Assert.True(cfg.BlockAutostart);
        Assert.Equal("auto", cfg.ServiceStart);
        Assert.Equal("auto", cfg.EffectiveServiceStart());
        Assert.Equal("ours", cfg.OsdMode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("{\"presets\":")]
    public void Missing_or_broken_json_falls_back_to_defaults(string? json)
    {
        var cfg = VendorReleaseConfig.FromModelJson(json);

        Assert.False(cfg.BlockAutostart);
        Assert.Equal("auto", cfg.EffectiveServiceStart());
        Assert.Null(cfg.OsdMode);
    }

    [Fact]
    public void Unknown_service_start_falls_back_to_auto()
    {
        const string json = """{"presets":{"vendor":{"service_start_type":"weird"}}}""";

        var cfg = VendorReleaseConfig.FromModelJson(json);

        Assert.Equal("weird", cfg.ServiceStart);
        Assert.Equal("auto", cfg.EffectiveServiceStart());
    }

    [Fact]
    public void Clear_block_autostart_only_rewrites_that_boolean()
    {
        const string json = """
        {
          "presets": {
            "ui": { "osd_mode": "vendor_backlight" },
            "vendor": {
              "block_autostart": true,
              "kill_on_start": false,
              "service_start_type": "auto"
            },
            "other": { "block_autostart": true }
          }
        }
        """;
        var path = Path.Combine(Path.GetTempPath(), "qcontrol-vendor-release-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, json);

            Assert.True(VendorReleaseConfig.ClearBlockAutostartFile(path));

            var after = File.ReadAllText(path);
            Assert.False(VendorReleaseConfig.FromModelJson(after).BlockAutostart);
            Assert.Contains("\"kill_on_start\": false", after);
            Assert.Contains("\"service_start_type\": \"auto\"", after);
            // presets.other 下同名布尔不是要改的那个
            Assert.Contains("\"other\": { \"block_autostart\": true }", after);
            Assert.Equal(json.Replace("\"block_autostart\": true,\n      \"kill_on_start\"",
                                      "\"block_autostart\": false,\n      \"kill_on_start\""), after);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void Clear_block_autostart_is_noop_when_file_missing_or_already_false()
    {
        var missing = Path.Combine(Path.GetTempPath(), "qcontrol-no-such-" + Guid.NewGuid().ToString("N") + ".json");
        Assert.True(VendorReleaseConfig.ClearBlockAutostartFile(missing));
        Assert.False(File.Exists(missing));

        const string json = """{"presets":{"vendor":{"block_autostart":false}}}""";
        var path = Path.Combine(Path.GetTempPath(), "qcontrol-vendor-clear-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, json);
            Assert.True(VendorReleaseConfig.ClearBlockAutostartFile(path));
            Assert.Equal(json, File.ReadAllText(path));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}
