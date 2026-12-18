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
}
