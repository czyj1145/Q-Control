using System.Text.Json.Nodes;
using QControl.Core.Model;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// CPU 配置迁移的原子性：两次迁移都在副本上完成，一次落盘。
/// 首次提交失败时原配置（含 c1 / c3 的值与名字）必须原样可读；重试成功后整套一起换位。
/// </summary>
public sealed class CpuConfigMigrationTests
{
    private static string TempPath() => Path.Combine(
        Path.GetTempPath(), "qcontrol-cpumig-" + Guid.NewGuid().ToString("N") + ".json");

    private static ModelStore Store(string path, string presetsJson)
    {
        File.WriteAllText(path, "{\"presets\":" + presetsJson + "}");
        return new ModelStore(path);
    }

    private static string? S(ModelStore m, params string[] path)
        => m.Get(path) is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? I(ModelStore m, params string[] path)
        => m.Get(path) is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static bool Normalize(ModelStore m)
        => m.UpdateAtomic(p => CpuConfigMigration.NormalizeOrder(p).Changed).Ok;

    [Fact]
    public void 键位归位首次提交失败后两套原配置仍可读回_重试后一起换位()
    {
        var path = TempPath();
        try
        {
            const string before = """
            {
              "cpu": {
                "profiles": {
                  "c1": {"pl1_w": 35, "pl2_w": 65, "core_mv": 0},
                  "c3": {"pl1_w": 110, "pl2_w": 157, "core_mv": -100}
                },
                "names": {"c1": "低功耗", "c3": "高功耗"},
                "active": "c3"
              }
            }
            """;
            var m = Store(path, before);
            var diskBefore = File.ReadAllText(path);

            m.SaveProbe = _ => false;
            Assert.False(Normalize(m));

            // 内存与磁盘都保持原样：c1 / c3 的值、名字、当前选择都能逐项读回。
            Assert.Equal(35, I(m, "cpu", "profiles", "c1", "pl1_w"));
            Assert.Equal(0, I(m, "cpu", "profiles", "c1", "core_mv"));
            Assert.Equal("低功耗", S(m, "cpu", "names", "c1"));
            Assert.Equal(110, I(m, "cpu", "profiles", "c3", "pl1_w"));
            Assert.Equal(-100, I(m, "cpu", "profiles", "c3", "core_mv"));
            Assert.Equal("高功耗", S(m, "cpu", "names", "c3"));
            Assert.Equal("c3", S(m, "cpu", "active"));
            Assert.Null(I(m, "cpu", "layout_rev"));
            Assert.Equal(diskBefore, File.ReadAllText(path));

            // 以原配置重试：一次提交把值 / 名字 / 当前选择 / 标记全部换位。
            m.SaveProbe = null;
            Assert.True(Normalize(m));
            Assert.Equal(110, I(m, "cpu", "profiles", "c1", "pl1_w"));
            Assert.Equal(-100, I(m, "cpu", "profiles", "c1", "core_mv"));
            Assert.Equal("高功耗", S(m, "cpu", "names", "c1"));
            Assert.Equal(35, I(m, "cpu", "profiles", "c3", "pl1_w"));
            Assert.Equal(0, I(m, "cpu", "profiles", "c3", "core_mv"));
            Assert.Equal("低功耗", S(m, "cpu", "names", "c3"));
            Assert.Equal("c1", S(m, "cpu", "active"));
            Assert.Equal(1, I(m, "cpu", "layout_rev"));

            // 再次迁移：幂等，内存与落盘结果一致。
            var after = File.ReadAllText(path);
            Assert.True(Normalize(m));
            Assert.Equal(after, File.ReadAllText(path));
            Assert.Equal(110, I(m, "cpu", "profiles", "c1", "pl1_w"));
            Assert.Equal("高功耗", S(m, "cpu", "names", "c1"));
            Assert.Equal("c1", S(m, "cpu", "active"));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 旧档迁移首次提交失败后旧键保留_重试后一次性搬走()
    {
        var path = TempPath();
        try
        {
            const string before = """
            {
              "perf": {
                "modes": {
                  "beast": {"cpu": {"pl1_w": 110, "pl2_w": 157, "core_mv": -100}},
                  "game":  {"cpu": {"pl1_w": 55, "pl2_w": 115, "core_mv": -50}},
                  "office":{"cpu": {"pl1_w": 35, "pl2_w": 65, "core_mv": 0}}
                }
              }
            }
            """;
            var m = Store(path, before);
            var diskBefore = File.ReadAllText(path);

            m.SaveProbe = _ => false;
            Assert.False(m.UpdateAtomic(p =>
                CpuConfigMigration.MigrateLegacy(p, isAmd: false, currentMode: "beast").Changed).Ok);

            Assert.Null(I(m, "cpu", "profiles", "c1", "pl1_w"));
            Assert.Equal(110, I(m, "perf", "modes", "beast", "cpu", "pl1_w"));
            Assert.Equal(35, I(m, "perf", "modes", "office", "cpu", "pl1_w"));
            Assert.Equal(diskBefore, File.ReadAllText(path));

            m.SaveProbe = null;
            Assert.True(m.UpdateAtomic(p =>
                CpuConfigMigration.MigrateLegacy(p, isAmd: false, currentMode: "beast").Changed).Ok);
            Assert.Equal(110, I(m, "cpu", "profiles", "c1", "pl1_w"));
            Assert.Equal(-100, I(m, "cpu", "profiles", "c1", "core_mv"));
            Assert.Equal(55, I(m, "cpu", "profiles", "c2", "pl1_w"));
            Assert.Equal(35, I(m, "cpu", "profiles", "c3", "pl1_w"));
            Assert.Equal("c1", S(m, "cpu", "active"));
            Assert.Equal(1, I(m, "cpu", "layout_rev"));
            Assert.Null(m.Get("perf", "modes", "beast", "cpu"));
            Assert.Null(m.Get("perf", "modes", "office", "cpu"));

            // 再次迁移结果一致：cpu 已存在，不再重写。
            var after = File.ReadAllText(path);
            Assert.True(m.UpdateAtomic(p =>
                CpuConfigMigration.MigrateLegacy(p, isAmd: false, currentMode: "beast").Changed).Ok);
            Assert.Equal(after, File.ReadAllText(path));
            Assert.Equal(110, I(m, "cpu", "profiles", "c1", "pl1_w"));
            Assert.Equal("c1", S(m, "cpu", "active"));

            // 搬出来的已是新键位，随后的键位归位不能再对调一次。
            Assert.True(Normalize(m));
            Assert.Equal(110, I(m, "cpu", "profiles", "c1", "pl1_w"));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 缺PL2的半套墙按初值补回_已存PL1与电压不变且幂等()
    {
        var path = TempPath();
        try
        {
            const string before = """
            {
              "cpu": {
                "profiles": {
                  "c1": {"pl1_w": 110, "core_mv": -50},
                  "c2": {"pl1_w": 55, "core_mv": 0},
                  "c3": {"pl1_w": 35, "core_mv": 0},
                  "active": "c3"
                }
              }
            }
            """;
            var m = Store(path, before);
            var diskBefore = File.ReadAllText(path);

            (int? Pl1, int? Pl2) Initial(string key) => key switch
            {
                "c1" => (110, 157),
                "c2" => (55, 157),
                _ => (35, 157),
            };

            // 写盘失败时配置原样可读，可重试。
            m.SaveProbe = _ => false;
            Assert.False(m.UpdateAtomic(p => CpuConfigMigration.BackfillMissingWalls(p, Initial).Changed).Ok);
            Assert.Null(I(m, "cpu", "profiles", "c2", "pl2_w"));
            Assert.Equal(diskBefore, File.ReadAllText(path));

            m.SaveProbe = null;
            Assert.True(m.UpdateAtomic(p =>
            {
                var r = CpuConfigMigration.BackfillMissingWalls(p, Initial);
                Assert.Equal(3, r.Moved);
                return r.Changed;
            }).Ok);
            Assert.Equal(110, I(m, "cpu", "profiles", "c1", "pl1_w"));
            Assert.Equal(157, I(m, "cpu", "profiles", "c1", "pl2_w"));
            Assert.Equal(-50, I(m, "cpu", "profiles", "c1", "core_mv"));
            Assert.Equal(55, I(m, "cpu", "profiles", "c2", "pl1_w"));
            Assert.Equal(157, I(m, "cpu", "profiles", "c2", "pl2_w"));
            Assert.Equal(35, I(m, "cpu", "profiles", "c3", "pl1_w"));
            Assert.Equal(157, I(m, "cpu", "profiles", "c3", "pl2_w"));

            // 再次迁移：幂等，不再重写磁盘。
            var after = File.ReadAllText(path);
            Assert.True(m.UpdateAtomic(p => CpuConfigMigration.BackfillMissingWalls(p, Initial).Changed).Ok);
            Assert.Equal(after, File.ReadAllText(path));
        }
        finally { Cleanup(path); }
    }

    [Fact]
    public void 两头都缺或初值没有时不补墙()
    {
        var presets = JsonNode.Parse("""
            {
              "cpu": {
                "profiles": {
                  "c1": {"core_mv": -50},
                  "c2": {"pl1_w": 55, "pl2_w": 115},
                  "c3": {"pl2_w": 157}
                }
              }
            }
            """)!.AsObject();

        var r = CpuConfigMigration.BackfillMissingWalls(
            presets, key => key == "c3" ? (null, null) : (110, 157));
        Assert.False(r.Changed);
        Assert.Null(presets["cpu"]!["profiles"]!["c1"]!["pl1_w"]);
        Assert.Null(presets["cpu"]!["profiles"]!["c1"]!["pl2_w"]);
        Assert.Equal(55, presets["cpu"]!["profiles"]!["c2"]!["pl1_w"]!.GetValue<int>());
        Assert.Equal(115, presets["cpu"]!["profiles"]!["c2"]!["pl2_w"]!.GetValue<int>());
        Assert.Null(presets["cpu"]!["profiles"]!["c3"]!["pl1_w"]);

        // 有初值时，只缺 PL1 的那套也能补回。
        Assert.True(CpuConfigMigration.BackfillMissingWalls(
            presets, _ => (35, 157)).Changed);
        Assert.Equal(35, presets["cpu"]!["profiles"]!["c3"]!["pl1_w"]!.GetValue<int>());
    }

    [Fact]
    public void 补齐缺侧墙时不会造出PL2低于PL1的非法配对()
    {
        var presets = JsonNode.Parse("""
            {
              "cpu": {
                "profiles": {
                  "c1": {"pl1_w": 200, "core_mv": -50},
                  "c3": {"pl2_w": 157, "core_mv": -50}
                }
              }
            }
            """)!.AsObject();

        // 补 PL2 的初值 157 低于已存 PL1 200；补 PL1 的初值 200 高于已存 PL2 157。
        // 两边都不能补 —— 否则 SetCpuLimit 的配对校验会连带拒绝电压写入。
        var r = CpuConfigMigration.BackfillMissingWalls(presets, _ => (200, 157));
        Assert.False(r.Changed);
        Assert.Null(presets["cpu"]!["profiles"]!["c1"]!["pl2_w"]);
        Assert.Null(presets["cpu"]!["profiles"]!["c3"]!["pl1_w"]);

        // 合法的一头照常补齐，已存值与电压不动。
        var valid = JsonNode.Parse("""
            {
              "cpu": {
                "profiles": {
                  "c3": {"pl2_w": 157, "core_mv": -50}
                }
              }
            }
            """)!.AsObject();
        Assert.True(CpuConfigMigration.BackfillMissingWalls(valid, _ => (110, 157)).Changed);
        Assert.Equal(110, valid["cpu"]!["profiles"]!["c3"]!["pl1_w"]!.GetValue<int>());
        Assert.Equal(157, valid["cpu"]!["profiles"]!["c3"]!["pl2_w"]!.GetValue<int>());
        Assert.Equal(-50, valid["cpu"]!["profiles"]!["c3"]!["core_mv"]!.GetValue<int>());
    }

    private static void Cleanup(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
        try { if (File.Exists(path + ".broken")) File.Delete(path + ".broken"); } catch { }
    }

    [Theory]
    [InlineData("beast", "c1")]
    [InlineData("game", "c2")]
    [InlineData("office", "c3")]
    public void 跟随系统模式的档位映射按固定序配置一二三对应狂暴游戏办公(string mode, string expected)
        => Assert.Equal(expected, CpuConfigMigration.ConfigKeyForMode(mode));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("turbo")]
    public void 跟随系统模式的档位映射认不出的档位返回null(string? mode)
        => Assert.Null(CpuConfigMigration.ConfigKeyForMode(mode));

    [Fact]
    public void 旧日志只在三套都没存过时兜底不把当前套的值串到未存套()
    {
        var legacy = new CpuPowerValues(110, 157, -100, null, null, null, null, null);
        // 三套全空：允许迁移旧日志
        Assert.Equal(-100, CpuTuningPlan.ForConfig(null, false, legacy)?.CoreMv);
        // 已有别的套存过配置：未存的那套跟随固件，不继承旧日志里的欠压
        Assert.Null(CpuTuningPlan.ForConfig(null, true, legacy));
        // 本套有配置时照常优先本套
        Assert.Equal(-50, CpuTuningPlan.ForConfig(
            new CpuProfile(CoreMv: -50), true, legacy)?.CoreMv);
    }
}
