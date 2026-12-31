using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.App.Tests;

public class MachineReportTests
{
    // ================================================================ 读命令白名单

    private static EcSpec Spec() => new(JsonNode.Parse("""
        {
          "cmd": {
            "status": "0x0200",
            "sku": "0x0201",
            "read_perf": "0x0202",
            "fan": "0x0205",
            "gpu_info": "0x0207",
            "event_ack": "0x0400",
            "bad_zero": "0x0000"
          },
          "read_only": ["0x0200", "0x0201", "0x0202", "0x0207", "0x0400", "0x0000"]
        }
        """));

    [Fact]
    public void 读命令_无SYS通道时不发条件命令与禁读地址()
    {
        var cmds = MachineReport.ReadCommands(Spec(), allowSysChannel: false).ToList();

        Assert.Equal([("read_perf", 0x0202), ("sku", 0x0201), ("status", 0x0200)], cmds);
    }

    [Fact]
    public void 读命令_有SYS通道时才放行条件命令且仍禁读0x0400()
    {
        var cmds = MachineReport.ReadCommands(Spec(), allowSysChannel: true).ToList();

        Assert.Equal([("gpu_info", 0x0207), ("read_perf", 0x0202), ("sku", 0x0201), ("status", 0x0200)], cmds);
        Assert.DoesNotContain(cmds, c => c.Sub == 0x0400);
    }

    [Fact]
    public void 读命令_只列read_only且排除非正数命令号()
    {
        var cmds = MachineReport.ReadCommands(Spec(), allowSysChannel: true).ToList();

        Assert.DoesNotContain(cmds, c => c.Name == "fan");       // 写命令，不在 read_only
        Assert.DoesNotContain(cmds, c => c.Name == "event_ack"); // 禁读
        Assert.DoesNotContain(cmds, c => c.Name == "bad_zero");  // 0 不是合法子命令
        Assert.Equal(cmds.OrderBy(c => c.Name, StringComparer.Ordinal).ToList(), cmds);
    }

    // ================================================================ 文件名与落盘

    [Fact]
    public void 报告文件名_按机型生成且只含安全字符()
    {
        var report = new JsonObject
        {
            ["identity"] = new JsonObject { ["system_product"] = "G16 Pro / 测试*机型? " },
        };

        var stem = MachineReport.MakeStem(report);

        Assert.StartsWith("adopt-", stem);
        Assert.Matches(@"^adopt-[^\\/:*?""<>|]+-\d{8}-\d{6}$", stem);
        Assert.Contains("G16-Pro", stem);
    }

    [Fact]
    public void 报告文件名_超长机型截断且缺机型时回落unknown()
    {
        var longName = new JsonObject
        {
            ["identity"] = new JsonObject { ["system_product"] = "ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789" },
        };
        var slug = MachineReport.MakeStem(longName).Split('-')[1];
        Assert.Equal("ABCDEFGHIJKLMNOPQRST", slug);

        Assert.StartsWith("adopt-unknown-", MachineReport.MakeStem(new JsonObject()));
        Assert.StartsWith("adopt-unknown-", MachineReport.MakeStem(new JsonObject
        {
            ["identity"] = new JsonObject { ["system_product"] = "///" },
        }));
    }

    [Fact]
    public void 落盘_JSON无BOM而文本带BOM且同名成对()
    {
        var dir = Path.Combine(Path.GetTempPath(), "qcontrol-report-" + Guid.NewGuid().ToString("N"));
        try
        {
            var report = new JsonObject
            {
                ["schema"] = "qcontrol/machine-report",
                ["identity"] = new JsonObject { ["system_product"] = "G16 Pro" },
            };

            var files = MachineReport.Save(dir, report, "文本版内容");

            Assert.Equal(2, files.Count);
            Assert.EndsWith(".json", files[0]);
            Assert.EndsWith(".txt", files[1]);
            Assert.Equal(Path.GetFileNameWithoutExtension(files[0]), Path.GetFileNameWithoutExtension(files[1]));
            Assert.StartsWith("adopt-G16-Pro-", Path.GetFileName(files[0]));

            var jsonBytes = File.ReadAllBytes(files[0]);
            Assert.False(jsonBytes is [0xEF, 0xBB, 0xBF, ..]);
            Assert.Contains("\"system_product\"", Encoding.UTF8.GetString(jsonBytes));

            var txtBytes = File.ReadAllBytes(files[1]);
            Assert.True(txtBytes is [0xEF, 0xBB, 0xBF, ..]);
            Assert.Equal("文本版内容", File.ReadAllText(files[1], Encoding.UTF8));

            var custom = MachineReport.Save(dir, report, "x", "custom-stem");
            Assert.Equal("custom-stem.json", Path.GetFileName(custom[0]));
            Assert.Equal("custom-stem.txt", Path.GetFileName(custom[1]));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }

    // ================================================================ 硬件分组瘦身与隐私

    [Fact]
    public void 硬件瘦身_去掉网络组与隐私行并清理空组()
    {
        var hw = JsonNode.Parse("""
            {
              "groups": [
                { "id": "net", "name": "网络", "rows": [ { "k": "网卡", "v": "Intel Wi-Fi" } ] },
                { "id": "sys", "name": "整机", "rows": [
                    { "k": "整机型号", "v": "G16 Pro" },
                    { "k": "序列号", "v": "SN123456" },
                    { "k": "整机 UUID", "v": "00000000-0000-0000-0000-000000000000" },
                    { "k": "计算机名", "v": "DESKTOP-ABC" },
                    { "k": "安装日期", "v": "2026-01-01" },
                    { "k": "CPU", "v": "i9-13900HX", "sub": "24 核", "adv": true }
                ] },
                { "id": "empty", "name": "空组", "rows": [ { "k": "序列号", "v": "x" } ] }
              ]
            }
            """)!;

        var trimmed = MachineReport.TrimGroups((JsonObject)hw);

        var ids = trimmed.Select(g => g!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(["sys"], ids);

        var rows = trimmed[0]!["rows"]!.AsArray();
        var keys = rows.Select(r => r!["k"]!.GetValue<string>()).ToList();
        Assert.Equal(["整机型号", "CPU"], keys);
        Assert.Null(rows[1]!["adv"]);
        Assert.Equal("24 核", rows[1]!["sub"]!.GetValue<string>());
    }

    [Fact]
    public void 硬件瘦身_PCI实例后缀截掉但保留SUBSYS()
    {
        var hw = JsonNode.Parse("""
            {
              "groups": [
                { "id": "gpu", "name": "显卡", "rows": [
                    { "k": "设备", "v": "PCI\\VEN_10DE&DEV_28E0&SUBSYS_152D0001&REV_A1\\4&123456&0&0008" },
                    { "k": "硬盘", "v": "Samsung SSD 990 PRO 2TB" }
                ] }
              ]
            }
            """)!;

        var rows = MachineReport.TrimGroups((JsonObject)hw)[0]!["rows"]!.AsArray();

        Assert.Equal("PCI\\VEN_10DE&DEV_28E0&SUBSYS_152D0001&REV_A1", rows[0]!["v"]!.GetValue<string>());
        Assert.Equal("Samsung SSD 990 PRO 2TB", rows[1]!["v"]!.GetValue<string>());
    }

    [Fact]
    public void 硬件瘦身_没有groups时返回空数组()
    {
        Assert.Empty(MachineReport.TrimGroups(new JsonObject()));
        Assert.Empty(MachineReport.TrimGroups(new JsonObject { ["groups"] = "bad" }));
    }

    // ================================================================ 文本版

    [Fact]
    public void 文本版_只读采集说明只提只读()
    {
        var text = MachineReport.ToText(new JsonObject
        {
            ["schema"] = "qcontrol/machine-report",
            ["schema_version"] = 2,
        });

        Assert.Contains("Q-Control 控制中心 · 机型适配报告", text);
        Assert.Contains("qcontrol/machine-report/2", text);
        Assert.Contains("采集全程只读", text);
        Assert.DoesNotContain("完整采集会临时写 EC", text);
        Assert.Contains("隐私说明", text);
        Assert.Contains("全部采集成功，没有异常。", text);
    }

    [Fact]
    public void 文本版_完整采集写明会临时写EC且列出采集说明()
    {
        var text = MachineReport.ToText(new JsonObject
        {
            ["write_test"] = new JsonObject { ["requested"] = true },
            ["self_check"] = new JsonArray("EC 偏移未标定", "PawnIO 不可用"),
        });

        Assert.Contains("完整采集会临时写 EC", text);
        Assert.DoesNotContain("采集全程只读：不写 EC", text);
        Assert.Contains("· EC 偏移未标定", text);
        Assert.Contains("· PawnIO 不可用", text);
        Assert.DoesNotContain("全部采集成功，没有异常。", text);
    }

    [Fact]
    public void 文本版_候选项目号超过四十条时截断提示()
    {
        var cand = new JsonObject();
        for (var i = 0; i < 45; i++)
            cand[$"P{i:00}"] = new JsonObject { ["bits"] = "x64", ["sub"] = new JsonArray("ControlCenter") };

        var text = MachineReport.ToText(new JsonObject { ["vendor_candidates"] = cand });

        Assert.Contains("P39", text);
        Assert.DoesNotContain("P40", text);
        Assert.Contains("…（还有更多，完整清单见 .json）", text);
    }

    [Fact]
    public void 文本版_EC帧每十六字节折成一行()
    {
        var hex = string.Join(' ', Enumerable.Range(0, 32).Select(i => i.ToString("X2")));
        var text = MachineReport.ToText(new JsonObject
        {
            ["ec"] = new JsonObject
            {
                ["frames"] = new JsonArray(new JsonObject
                {
                    ["sub"] = "0x0200",
                    ["name"] = "status",
                    ["resp"] = hex,
                }),
            },
        });

        Assert.Contains("00 01 02 03 04 05 06 07 08 09 0A 0B 0C 0D 0E 0F", text);
        Assert.Contains("10 11 12 13 14 15 16 17 18 19 1A 1B 1C 1D 1E 1F", text);
        Assert.DoesNotContain(hex, text); // 整条 32 字节不挤在同一行
    }
}
