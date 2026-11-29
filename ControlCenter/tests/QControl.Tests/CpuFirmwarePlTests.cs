using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 机型档案里的「固件功耗墙」（`power.firmware_pl`，**机器级一对**）。
///
/// 2026-11-29 真机标定推翻了"三档各一对"的建模：让原厂 ControlCenter 自己切办公 / 游戏 / 狂暴，
/// 同时读 MSR 0x610 —— 三档全程不变。所以固件墙是开机时写一次的一对值，与档位无关。
/// 这几条测的是"换机型不许猜"：档案没写 / 写坏 / 数值不合理 ⇒ null，调用方不动功耗墙。
/// </summary>
public class CpuFirmwarePlTests
{
    private static JsonObject Power(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void 一对正常值读得出来()
        => Assert.Equal((110, 157), CpuFirmwarePl.Of(Power("""{"firmware_pl":[110,157]}""")));

    [Theory]
    [InlineData("{}")]                          // 没有 firmware_pl
    [InlineData("""{"firmware_pl":null}""")]
    [InlineData("""{"firmware_pl":110}""")]     // 不是数组
    [InlineData("""{"firmware_pl":[110]}""")]   // 少一个
    [InlineData("""{"firmware_pl":[110,157,200]}""")]
    [InlineData("""{"firmware_pl":[10,157]}""")]    // PL1 低于 15 W
    [InlineData("""{"firmware_pl":[110,10]}""")]    // PL2 低于 15 W
    [InlineData("""{"firmware_pl":[110,500]}""")]   // 超硬顶
    [InlineData("""{"firmware_pl":[160,120]}""")]   // PL2 < PL1
    public void 缺项或写坏就当没记录(string power)
        => Assert.Null(CpuFirmwarePl.Of(Power(power)));

    [Fact]
    public void 没有power段就是没记录()
        => Assert.Null(CpuFirmwarePl.Of(Power("""{"caps":{}}""")));

    [Fact]
    public void 别的机型固件值可以超过本机默认量程()
    {
        // 本机默认 PL2 上限 175，但档案写 200 就该是 200 —— 这一层不套界面量程
        var got = CpuFirmwarePl.Of(Power("""{"firmware_pl":[130,200]}"""));
        Assert.Equal((130, 200), got);
        Assert.Equal(130, CpuPowerLimit.ParsePl1(got!.Value.Pl1));
        Assert.Equal(200, CpuPowerLimit.ParsePl2(got.Value.Pl2));
    }

    [Fact]
    public void 内置档案里没有伪造的固件墙()
    {
        // NL5 / 猎刃16 都还没实测到固件墙 ⇒ 不允许有值（以前那三个数已被删除）
        foreach (var id in new[] { "quanta-nl5", "thunderobot-leiren16", "quanta-gmwmi-generic" })
        {
            var profile = QControl.Core.Devices.DeviceProfile.LoadAll().FirstOrDefault(p => p.Id == id);
            Assert.NotNull(profile);
            Assert.Null(new QControl.Core.Devices.Device(profile!.Raw).FirmwarePl());
        }
    }
}
