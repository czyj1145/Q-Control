using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Tests;

/// <summary>
/// 分发种子（`ControlCenter/model.seed.json`）的契约。
///
/// 安装包与绿色版都从这一份文件取默认配置（见 QControl.Setup.csproj 的 ModelSeed
/// 与 scripts\pack-release.ps1）。它必须**只含出厂默认**：根目录的 model.json 是
/// 本机运行时配置（gitignore），带本机采集的机型档案 / PL1 / 时间戳 / 路径，
/// 绝不能进分发包。这里把"种子 == Core 默认"钉成测试，改了默认配置却忘了同步
/// 种子就会红。
/// </summary>
public sealed class ModelSeedTests
{
    private static readonly string SeedPath = RepoPaths.In("ControlCenter", "model.seed.json");

    private static JsonObject ReadSeed()
        => JsonNode.Parse(File.ReadAllText(SeedPath)) as JsonObject
           ?? throw new InvalidOperationException("分发种子顶层不是 JSON 对象");

    [Fact]
    public void 种子文件存在且结构完整()
    {
        Assert.True(File.Exists(SeedPath), "缺少分发种子 ControlCenter/model.seed.json");
        var seed = ReadSeed();
        Assert.NotNull(seed["presets"]);
        Assert.NotNull(seed["factory_specs"]);
        Assert.True(seed["presets"] is JsonObject);
        Assert.True(seed["factory_specs"] is JsonObject);
    }

    [Fact]
    public void 种子预设与Core出厂默认逐字段一致()
    {
        var seed = ReadSeed();
        var expected = PresetDefaults.CloneDefaults();
        var actual = (JsonObject)seed["presets"]!.DeepClone();

        // 默认值增删都要同步种子：双向比对，缺键和多键都算失败。
        Assert.Equal(SortedKeys(expected), SortedKeys(actual));
        foreach (var (key, value) in expected)
            Assert.True(value?.ToJsonString() == actual[key]?.ToJsonString(),
                        $"presets.{key} 与 Core 默认不一致");
    }

    [Fact]
    public void 种子工厂基准与Core兜底一致()
    {
        var seed = ReadSeed();
        var expected = PresetDefaults.FactoryFallback;
        var actual = (JsonObject)seed["factory_specs"]!.DeepClone();
        Assert.Equal(SortedKeys(expected), SortedKeys(actual));
        foreach (var (key, value) in expected)
            Assert.True(value?.ToJsonString() == actual[key]?.ToJsonString(),
                        $"factory_specs.{key} 与 Core 兜底不一致");
    }

    [Fact]
    public void 主程序加载种子后仍是完整默认配置()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cc-seed-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        try
        {
            var path = Path.Combine(dir, "model.json");
            File.WriteAllText(path, File.ReadAllText(SeedPath));

            var store = new ModelStore(path);
            Assert.Null(store.LoadError);
            Assert.Equal(PresetDefaults.Defaults["version"]?.GetValue<int>(),
                         store.Get("version")?.GetValue<int>());

            // 种子已经是最新格式：Migrate 不该动它，也就不该因迁移而重写文件。
            // 只验证"启动一下看看"不会改写用户拿到的默认配置。
            var before = File.ReadAllText(path);
            _ = new ModelStore(path);
            Assert.Equal(before, File.ReadAllText(path));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void 两份发布配置的种子同源()
    {
        // 绿色版复制种子到 app\model.json；安装器把种子编成嵌入资源。
        // 这里守住"两处都引用 model.seed.json"这条约定：源码里不应再出现
        // 从根目录 model.json 取发布种子。
        var pack = File.ReadAllText(RepoPaths.In("ControlCenter", "scripts", "pack-release.ps1"));
        var csproj = File.ReadAllText(RepoPaths.In("ControlCenter", "src", "QControl.Setup", "QControl.Setup.csproj"));
        Assert.Contains("model.seed.json", pack);
        Assert.Contains("model.seed.json", csproj);
        Assert.DoesNotContain("$modelSource = Join-Path $root 'model.json'", pack);
        Assert.DoesNotContain("..\\..\\model.json<", csproj);
    }

    private static string SortedKeys(JsonObject o)
        => string.Join(",", o.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal));
}
