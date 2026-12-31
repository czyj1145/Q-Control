using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// AMD 功耗白名单来自机型档案的 power.amd_ppt：协议与身份必须精确命中，
/// 缺项 / 写坏 / 未知写入路径一律当没有白名单。
/// </summary>
public sealed class AmdPowerDeviceProfileTests
{
    private static JsonObject Power(
        string writePath = "ec", string protocol = "dp118-ec-v1",
        string cpu = "AMD Ryzen 7 8745HX", string maker = "COLORFIRE",
        string board = "R16 Pro", string bios = "DP118")
        => new()
        {
            ["amd_ppt"] = new JsonObject
            {
                ["protocol"] = protocol,
                ["write_path"] = writePath,
                ["cpu"] = cpu,
                ["board_manufacturer"] = maker,
                ["board_product"] = board,
                ["bios_version"] = bios,
            },
        };

    [Fact]
    public void 从档案解析出EC白名单()
    {
        var profile = AmdPowerDeviceProfile.FromPower(Power());
        Assert.NotNull(profile);
        Assert.Equal(AmdPowerWritePath.Ec, profile!.WritePath);
        Assert.Equal(AmdPowerDeviceProfile.Dp118EcProtocol, profile.Protocol);
        Assert.Equal("AMD Ryzen 7 8745HX", profile.Cpu);
    }

    [Fact]
    public void 精确身份才命中()
    {
        var profile = AmdPowerDeviceProfile.FromPower(Power())!;
        Assert.True(profile.Matches("AMD Ryzen 7 8745HX", "COLORFIRE", "R16 Pro", "DP118"));
        Assert.True(profile.Matches("AMD Ryzen 7 8745HX with Radeon Graphics", " colorfire ", " r16 pro ", " dp118 "));
    }

    [Theory]
    [InlineData("AMD Ryzen 7 8845HS", "COLORFIRE", "R16 Pro", "DP118")]
    [InlineData("AMD Ryzen 9 9850HX", "COLORFIRE", "R16 Pro", "DP118")]
    [InlineData("AMD Ryzen 7 8745HX", "COLORFIRE", "R16 Pro", "DP119")]
    [InlineData("AMD Ryzen 7 8745HX", "Other", "R16 Pro", "DP118")]
    [InlineData(null, "COLORFIRE", "R16 Pro", "DP118")]
    public void 身份不命中不算白名单(string? cpu, string maker, string board, string bios)
    {
        var profile = AmdPowerDeviceProfile.FromPower(Power())!;
        Assert.False(profile.Matches(cpu, maker, board, bios));
    }

    [Theory]
    [InlineData("bogus", "dp118-ec-v1")]
    [InlineData("none", "dp118-ec-v1")]
    [InlineData("ec", "")]
    public void 未知写入路径或空协议返回空(string writePath, string protocol)
        => Assert.Null(AmdPowerDeviceProfile.FromPower(Power(writePath: writePath, protocol: protocol)));

    [Fact]
    public void 缺字段或没有power段返回空()
    {
        Assert.Null(AmdPowerDeviceProfile.FromPower(null));
        Assert.Null(AmdPowerDeviceProfile.FromPower(new JsonObject()));
        Assert.Null(AmdPowerDeviceProfile.FromPower(Power(cpu: "")));
        Assert.Null(AmdPowerDeviceProfile.FromPower(Power(bios: "  ")));
    }

    [Fact]
    public void 档案里的白名单可以从Device读出来()
    {
        var device = new Device(new JsonObject
        {
            ["id"] = "colorfire-r16-pro",
            ["power"] = Power(),
        });
        var profile = device.AmdPowerProfile();
        Assert.NotNull(profile);
        Assert.Equal(AmdPowerWritePath.Ec, profile!.WritePath);
    }

    [Fact]
    public void 数组白名单逐条解析并可命中不同CPU与BIOS变体()
    {
        var power = new JsonObject
        {
            ["amd_ppt"] = new JsonArray
            {
                new JsonObject
                {
                    ["protocol"] = "dp118-ec-v1", ["write_path"] = "ec",
                    ["cpu"] = "AMD Ryzen 7 8745HX", ["board_manufacturer"] = "COLORFIRE",
                    ["board_product"] = "R16 Pro", ["bios_version"] = "DP118",
                },
                new JsonObject
                {
                    ["protocol"] = "dp113-ec-v1", ["write_path"] = "ec",
                    ["cpu"] = "AMD Ryzen 9 9850HX", ["board_manufacturer"] = "COLORFIRE",
                    ["board_product"] = "R16 Pro", ["bios_version"] = "DP113",
                },
            },
        };

        var all = AmdPowerDeviceProfile.AllFromPower(power);
        Assert.Equal(2, all.Count);
        Assert.Equal("dp118-ec-v1", all[0].Protocol);
        Assert.Equal("dp113-ec-v1", all[1].Protocol);
        Assert.True(all[0].Matches("AMD Ryzen 7 8745HX", "COLORFIRE", "R16 Pro", "DP118"));
        Assert.True(all[1].Matches("AMD Ryzen 9 9850HX", "COLORFIRE", "R16 Pro", "DP113"));
        Assert.False(all[0].Matches("AMD Ryzen 9 9850HX", "COLORFIRE", "R16 Pro", "DP113"));
        Assert.False(all[1].Matches("AMD Ryzen 9 9850HX", "COLORFIRE", "R16 Pro", "DP118"));
    }

    [Fact]
    public void 数组白名单跳过写坏的条目()
    {
        var power = new JsonObject
        {
            ["amd_ppt"] = new JsonArray
            {
                new JsonObject { ["protocol"] = "dp118-ec-v1", ["write_path"] = "bogus" },
                new JsonObject
                {
                    ["protocol"] = "dp113-ec-v1", ["write_path"] = "ec",
                    ["cpu"] = "AMD Ryzen 9 9850HX", ["board_manufacturer"] = "COLORFIRE",
                    ["board_product"] = "R16 Pro", ["bios_version"] = "DP113",
                },
            },
        };

        var all = AmdPowerDeviceProfile.AllFromPower(power);
        Assert.Single(all);
        Assert.Equal("dp113-ec-v1", all[0].Protocol);
    }

    [Fact]
    public void 变体条目可声明实测按档固件默认值()
    {
        var power = new JsonObject
        {
            ["amd_ppt"] = new JsonArray
            {
                new JsonObject
                {
                    ["protocol"] = "dp113-ec-v1", ["write_path"] = "ec",
                    ["cpu"] = "AMD Ryzen 9 9850HX", ["board_manufacturer"] = "COLORFIRE",
                    ["board_product"] = "R16 Pro", ["bios_version"] = "DP113",
                    ["ppt_by_mode"] = new JsonObject
                    {
                        ["beast"] = new JsonObject { ["spl_w"] = 100, ["sppt_w"] = 100, ["fppt_w"] = 108 },
                        ["game"] = new JsonObject { ["spl_w"] = 55, ["sppt_w"] = 65, ["fppt_w"] = 102 },
                        ["office"] = new JsonObject { ["spl_w"] = 0, ["sppt_w"] = 90, ["fppt_w"] = 108 },
                    },
                },
            },
        };

        var profile = AmdPowerDeviceProfile.AllFromPower(power).Single();
        // 实测 100/100/108 超出可写上限，按 95/95/108 收
        Assert.Equal(new AmdCpuProfile(95, 95, 108), profile.DefaultsForMode("beast"));
        Assert.Equal(new AmdCpuProfile(55, 65, 102), profile.DefaultsForMode("game"));
        Assert.Null(profile.DefaultsForMode("office"));
        Assert.Null(profile.DefaultsForMode(null));
    }

    [Fact]
    public void 没有ppt_by_mode时变体默认值为空()
    {
        var profile = AmdPowerDeviceProfile.FromPower(Power())!;
        Assert.Null(profile.PptByMode);
        Assert.Null(profile.DefaultsForMode("game"));
    }
}
