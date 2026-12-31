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

    // ---------------- BIOS/DPTF 动态 PL1（`power.dptf_pl1_by_mode`）----------------
    //
    // 2026-11-29 实测：原厂切三档时 MSR 0x610 不变，但 BIOS/DPTF 维护的动态 PL1
    // 按档变（35 / 55 / 110）。那是 BIOS/DPTF 在运行时写的一份，CPU 取它与 MSR 更严的一个 ——
    // 界面靠这个字段说清"调高不生效"。规则同样是不猜：没记 / 写坏 / 越界 ⇒ null。

    [Fact]
    public void 三档的动态PL1读得出来()
    {
        var p = Power("""{"dptf_pl1_by_mode":{"office":35,"game":55,"beast":110}}""");
        Assert.Equal(35, CpuFirmwarePl.DptfPl1Of(p, "office"));
        Assert.Equal(55, CpuFirmwarePl.DptfPl1Of(p, "game"));
        Assert.Equal(110, CpuFirmwarePl.DptfPl1Of(p, "beast"));
    }

    [Theory]
    [InlineData("{}", "office")]                                                   // 没有这个节点
    [InlineData("""{"dptf_pl1_by_mode":null}""", "office")]
    [InlineData("""{"dptf_pl1_by_mode":35}""", "office")]                           // 不是对象
    [InlineData("""{"dptf_pl1_by_mode":{"office":35}}""", "beast")]                 // 这一档没记
    [InlineData("""{"dptf_pl1_by_mode":{"office":"abc"}}""", "office")]             // 不是数值
    [InlineData("""{"dptf_pl1_by_mode":{"office":5}}""", "office")]                 // 低于 15 W
    [InlineData("""{"dptf_pl1_by_mode":{"office":500}}""", "office")]               // 超硬顶
    public void 动态PL1缺项或写坏就当没记录(string power, string mode)
        => Assert.Null(CpuFirmwarePl.DptfPl1Of(Power(power), mode));

    [Fact]
    public void 没有档位键就什么都不给()
        => Assert.Null(CpuFirmwarePl.DptfPl1Of(
            Power("""{"dptf_pl1_by_mode":{"office":35}}"""), null));

    [Fact]
    public void 内置档案里NL5记着实测的动态PL1()
    {
        // 这三个数来自 2026-11-29 实测；本机原厂切档改的就是它们，不是 MSR。
        var profile = QControl.Core.Devices.DeviceProfile.LoadAll().FirstOrDefault(p => p.Id == "quanta-nl5");
        Assert.NotNull(profile);
        var dev = new QControl.Core.Devices.Device(profile!.Raw);
        Assert.Equal(35, dev.DptfPl1For("office"));
        Assert.Equal(55, dev.DptfPl1For("game"));
        Assert.Equal(110, dev.DptfPl1For("beast"));
    }

    [Fact]
    public void 没实测过的机型不带动态PL1()
    {
        // 别的机型没有这一份实测值 ⇒ 一律 null，界面不标（不拿 NL5 的数顶替）。
        foreach (var id in new[] { "thunderobot-leiren16", "quanta-gmwmi-generic" })
        {
            var profile = QControl.Core.Devices.DeviceProfile.LoadAll().FirstOrDefault(p => p.Id == id);
            Assert.NotNull(profile);
            var dev = new QControl.Core.Devices.Device(profile!.Raw);
            foreach (var mode in new[] { "office", "game", "beast" })
                Assert.Null(dev.DptfPl1For(mode));
        }
    }

    // ---------------- 动态墙作「交回目标」（关闭配置 / 恢复出厂）----------------

    [Fact]
    public void 动态墙交回时抬高MSR但不低于当前值()
    {
        // 当前是配置 3（35/157），狂暴档动态 110/157 ⇒ 交回 110/157
        Assert.Equal((110, 157), CpuFirmwarePl.RestorePair((110, 157), (35, 157)));
        // TS 留的 80/80 ⇒ 同样交回 110/157
        Assert.Equal((110, 157), CpuFirmwarePl.RestorePair((110, 157), (80, 80)));
        // 正在低档位（动态 35/110）、而 MSR 是 110/157 ⇒ 不把 MSR 钉低，仍交回 110/157
        Assert.Equal((110, 157), CpuFirmwarePl.RestorePair((35, 110), (110, 157)));
        // 读不到当前 MSR 时按动态值交回
        Assert.Equal((110, 157), CpuFirmwarePl.RestorePair((110, 157), null));
    }

    [Fact]
    public void 动态墙或当前MSR不合理时不给交回目标()
    {
        Assert.Null(CpuFirmwarePl.RestorePair((10, 157), (110, 157)));
        Assert.Null(CpuFirmwarePl.RestorePair((160, 120), (110, 157)));
        Assert.Null(CpuFirmwarePl.RestorePair((110, 500), (110, 157)));
        Assert.Null(CpuFirmwarePl.RestorePair((110, 157), (110, 500)));
    }

    // ---------------- 交回目标：当前 MSR 不是固件证据 ----------------

    [Fact]
    public void 有完整固件墙时不把异常高的当前MSR固化成固件墙()
    {
        // 用户或外部工具把 MSR 抬到 300/350 W：交回固件必须回到 110/157，而不是照抄高墙
        Assert.Equal((110, 157),
            CpuFirmwarePl.RestoreTarget((110, 157), (110, 157), (300, 350), 157));
        // 低档位下也不会被动态墙钉低
        Assert.Equal((110, 157),
            CpuFirmwarePl.RestoreTarget((110, 157), (35, 110), (300, 350), 157));
    }

    [Fact]
    public void 完整固件墙偏低时由当刻动态墙抬回上限()
    {
        // 旧存档来自电池 / 低档开机（55/110），当刻 DPTF 狂暴档 110/157 ⇒ 交回 110/157
        Assert.Equal((110, 157),
            CpuFirmwarePl.RestoreTarget((55, 110), (110, 157), (80, 80), 157));
        // 动态墙读不到时按已知完整墙交回，不拿当前 MSR 抬
        Assert.Equal((55, 110),
            CpuFirmwarePl.RestoreTarget((55, 110), null, (110, 157), 157));
    }

    [Fact]
    public void 缺完整墙时当前MSR只在固件PL2封顶内参与上包()
    {
        // 办公档动态 35/110、MSR 还留着高档交回的 110/157，固件 PL2 = 157 ⇒ 不钉成 35 W
        Assert.Equal((110, 157),
            CpuFirmwarePl.RestoreTarget(null, (35, 110), (110, 157), 157));
        // 外部工具设的 300/350 超过固件 PL2 ⇒ 忽略，只按动态墙交回
        Assert.Equal((35, 110),
            CpuFirmwarePl.RestoreTarget(null, (35, 110), (300, 350), 157));
        // 读不到固件 PL2 上限时，同样不放行超过动态墙自身的高 MSR
        Assert.Equal((35, 110),
            CpuFirmwarePl.RestoreTarget(null, (35, 110), (110, 157), null));
    }

    [Fact]
    public void 固件侧都没有依据时交回目标为空()
        => Assert.Null(CpuFirmwarePl.RestoreTarget(null, null, (110, 157), 157));

    [Fact]
    public void 只交回PL2时压低高于它的异常MSR_PL1但不抬高正常的PL1()
    {
        // 外部工具留下 200/200，固件 PL2 只有 157：不压 PL1 会因 PL2<PL1 被配对校验整笔拒绝
        Assert.Equal(157, CpuFirmwarePl.Pl1CeilingForPl2Only(200, 157));
        // 当前 PL1 正常（110）或读不到时保持原值，绝不抬到 157
        Assert.Null(CpuFirmwarePl.Pl1CeilingForPl2Only(110, 157));
        Assert.Null(CpuFirmwarePl.Pl1CeilingForPl2Only(157, 157));
        Assert.Null(CpuFirmwarePl.Pl1CeilingForPl2Only(null, 157));
    }

    // ---------------- 复位默认值不得把低档配置抬高 ----------------

    [Fact]
    public void 无按档实测时复位不得把已存低值抬到固件墙()
    {
        // 配置 2 存着 55 W，只有 110 W 机器级墙可依据 ⇒ 复位仍按 55 W，不变成 110 W
        Assert.Equal(55, CpuFirmwarePl.GuardResetDefault(110, 55));
        // 已存值高于固件墙（例如旧版本误抬过）⇒ 复位回到固件墙
        Assert.Equal(110, CpuFirmwarePl.GuardResetDefault(110, 150));
        // 没有已存值 / 已存相等 ⇒ 直接用固件墙
        Assert.Equal(110, CpuFirmwarePl.GuardResetDefault(110, null));
        Assert.Equal(110, CpuFirmwarePl.GuardResetDefault(110, 110));
    }
}
