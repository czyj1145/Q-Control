using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using QControl.Core.Data;
using QControl.Core.Devices;

namespace QControl.App.Tests;

/// <summary>
/// `--import-pack` 的离线路径：只读本地文件、只写临时目录，不碰 EC / 注册表。
/// </summary>
public class PackImportCliTests
{
    private const string FreshId = "quanta-nl9";

    private static string NewDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qcontrol-pack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string WritePack(string dir, string json)
    {
        var path = Path.Combine(dir, "adopt-test.json");
        File.WriteAllText(path, json, new UTF8Encoding(false));
        return path;
    }

    // ---------------------------------------------------------------- 样本（与 QControl.Tests 的 PackImportTests 同构）

    private static JsonObject Identity() => new()
    {
        ["system_vendor"] = "COLORFUL",
        ["system_product"] = "G16 Pro",
        ["board_vendor"] = "COLORFUL",
        ["board_product"] = "G16 Pro",
        ["vendor_registry"] = new JsonObject { ["NL5"] = true },
    };

    private static JsonObject Candidates()
        => new() { ["NL5"] = new JsonObject { ["sub"] = new JsonArray("ControlCenter") } };

    private static List<LayoutSample> CpuLoadSamples()
    {
        double[] cpuW = [20, 28, 38, 48, 58, 68, 76, 84, 88, 90];
        double[] cpuT = [52, 56, 61, 66, 70, 74, 77, 79, 80, 81];

        var list = new List<LayoutSample>();
        for (var i = 0; i < cpuW.Length; i++)
            list.Add(new LayoutSample(cpuW[i], double.NaN, 45, new Dictionary<string, uint[]>(StringComparer.Ordinal)
            {
                ["status"] = [(uint)cpuT[i], 46u, (uint)(2000 + cpuT[i] * 25), (uint)(2200 + cpuT[i] * 18), 2u],
            }));
        return list;
    }

    private static JsonObject ValidPack()
    {
        var adv = EcLayoutAdvisor.Advise(CpuLoadSamples());
        var profile = DeviceProfileDraft.Build(
            Identity(), Candidates(),
            EmbeddedData.ReadObject("devices/quanta-gmwmi-generic.json"),
            adv, "0.1.0", samples: 10,
            refs: new JsonObject { ["cpu_power"] = true, ["cpu_temp"] = false, ["gpu_temp"] = true },
            selfCheck: []);
        profile["id"] = FreshId;

        return new JsonObject
        {
            ["schema"] = PackImport.SchemaId,
            ["schema_version"] = 1,
            ["created"] = "2026-11-07 12:00:00 +08:00",
            ["app"] = new JsonObject { ["version"] = "0.1.0" },
            ["identity"] = Identity(),
            ["vendor_candidates"] = Candidates(),
            ["samples"] = new JsonArray(),
            ["profile_draft"] = profile,
        };
    }

    // ---------------------------------------------------------------- 读包失败一律退出码 2 且不写文件

    [Fact]
    public void 找不到采集包返回2且不写任何文件()
    {
        var dir = NewDir();
        try
        {
            var outDir = Path.Combine(dir, "devices");
            var code = PackImportCli.Run(Path.Combine(dir, "missing.json"), outDir,
                                         force: false, allowWrite: false, dryRun: false);

            Assert.Equal(2, code);
            Assert.False(Directory.Exists(outDir));
            Assert.Empty(Directory.GetFileSystemEntries(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ 不是合法 JSON")]
    [InlineData("""{ "schema": }""")]
    public void 非法JSON返回2且不写任何文件(string content)
    {
        var dir = NewDir();
        try
        {
            var pack = WritePack(dir, content);
            var outDir = Path.Combine(dir, "devices");

            var code = PackImportCli.Run(pack, outDir, force: false, allowWrite: false, dryRun: false);

            Assert.Equal(2, code);
            Assert.False(Directory.Exists(outDir));
            Assert.Equal([pack], Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"identity":{}}]""")]
    [InlineData("123")]
    [InlineData("\"text\"")]
    [InlineData("null")]
    public void 顶层不是JSON对象返回2且不写任何文件(string content)
    {
        var dir = NewDir();
        try
        {
            var pack = WritePack(dir, content);
            var outDir = Path.Combine(dir, "devices");

            var code = PackImportCli.Run(pack, outDir, force: false, allowWrite: false, dryRun: false);

            Assert.Equal(2, code);
            Assert.False(Directory.Exists(outDir));
            Assert.Equal([pack], Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Theory]
    [InlineData("{}")]                                                     // 没有 identity
    [InlineData("""{"schema":"qcontrol/machine-report"}""")]              // 仍没有 identity
    [InlineData("""{"schema":"not-a-pack","identity":{"system_product":"x"}}""")] // schema 不对
    public void 无法导入的包返回2且不产出档案(string content)
    {
        var dir = NewDir();
        try
        {
            var pack = WritePack(dir, content);
            var outDir = Path.Combine(dir, "devices");

            var code = PackImportCli.Run(pack, outDir, force: false, allowWrite: false, dryRun: false);

            Assert.Equal(2, code);
            Assert.False(Directory.Exists(outDir));
            Assert.Equal([pack], Directory.GetFiles(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------------------------------------------------------------- 合法包：dry-run / 已存在 / --force

    [Fact]
    public void 合法包_dryRun只看结论返回0且不写文件()
    {
        var dir = NewDir();
        try
        {
            var pack = Path.Combine(dir, "pack.json");
            File.WriteAllText(pack, ValidPack().ToJsonString(), new UTF8Encoding(false));
            var outDir = Path.Combine(dir, "devices");

            var code = PackImportCli.Run(pack, outDir, force: false, allowWrite: false, dryRun: true);

            Assert.Equal(0, code);
            Assert.False(Directory.Exists(outDir));
            Assert.False(File.Exists(Path.Combine(outDir, FreshId + ".json")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 合法包_写出档案再导入时无force返回3且不覆盖()
    {
        var dir = NewDir();
        try
        {
            var pack = Path.Combine(dir, "pack.json");
            File.WriteAllText(pack, ValidPack().ToJsonString(), new UTF8Encoding(false));
            var outDir = Path.Combine(dir, "devices");
            var target = Path.Combine(outDir, FreshId + ".json");

            // 首次导入：正常写出
            var first = PackImportCli.Run(pack, outDir, force: false, allowWrite: false, dryRun: false);
            Assert.Equal(0, first);
            Assert.True(File.Exists(target));
            var bytes = File.ReadAllBytes(target);
            Assert.False(bytes is [0xEF, 0xBB, 0xBF, ..]);   // 无 BOM
            var json = JsonNode.Parse(Encoding.UTF8.GetString(bytes))!.AsObject();
            Assert.Equal(FreshId, json["id"]!.GetValue<string>());
            Assert.False(json["verified"]!.GetValue<bool>());
            Assert.Equal((double)PackImport.FormalPriority, json["priority"]!.GetValue<double>());

            // 目标已存在且没 --force：退出码 3，原文件一个字节都不动
            const string sentinel = "sentinel-不能被覆盖";
            File.WriteAllText(target, sentinel, new UTF8Encoding(false));
            var blocked = PackImportCli.Run(pack, outDir, force: false, allowWrite: false, dryRun: false);
            Assert.Equal(3, blocked);
            Assert.Equal(sentinel, File.ReadAllText(target, new UTF8Encoding(false)));

            // 即使 --dry-run，目标存在也照样只报结论（dry-run 先于存在性检查）
            var dry = PackImportCli.Run(pack, outDir, force: false, allowWrite: false, dryRun: true);
            Assert.Equal(0, dry);
            Assert.Equal(sentinel, File.ReadAllText(target, new UTF8Encoding(false)));

            // --force 覆盖：退出码 0，重新写成合法档案
            var forced = PackImportCli.Run(pack, outDir, force: true, allowWrite: false, dryRun: false);
            Assert.Equal(0, forced);
            var overwritten = File.ReadAllText(target, new UTF8Encoding(false));
            Assert.NotEqual(sentinel, overwritten);
            var json2 = JsonNode.Parse(overwritten)!.AsObject();
            Assert.Equal(FreshId, json2["id"]!.GetValue<string>());
            Assert.False(json2["verified"]!.GetValue<bool>());
            // 目录里只有采集包本身和这一份档案，没有残留 .tmp
            Assert.Equal(2, Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Length);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void 合法包_allowWrite加force写出带写权限的档案()
    {
        var dir = NewDir();
        try
        {
            var pack = Path.Combine(dir, "pack.json");
            File.WriteAllText(pack, ValidPack().ToJsonString(), new UTF8Encoding(false));
            var outDir = Path.Combine(dir, "devices");
            var target = Path.Combine(outDir, FreshId + ".json");

            var first = PackImportCli.Run(pack, outDir, force: false, allowWrite: false, dryRun: false);
            Assert.Equal(0, first);
            Assert.False(JsonNode.Parse(File.ReadAllText(target, new UTF8Encoding(false)))!
                             ["verified"]!.GetValue<bool>());

            // 只读导入后再用 --allow-write --force 重导：档案带写权限
            var second = PackImportCli.Run(pack, outDir, force: true, allowWrite: true, dryRun: false);
            Assert.Equal(0, second);
            var json = JsonNode.Parse(File.ReadAllText(target, new UTF8Encoding(false)))!.AsObject();
            Assert.True(json["verified"]!.GetValue<bool>());
            Assert.Equal(FreshId, json["id"]!.GetValue<string>());

            // --allow-write --dry-run 不落盘
            var dry = PackImportCli.Run(pack, outDir, force: true, allowWrite: true, dryRun: true);
            Assert.Equal(0, dry);
        }
        finally { Directory.Delete(dir, true); }
    }
}
