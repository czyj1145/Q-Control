using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 独立灯珠（Logo / 尾灯）不是键盘分区，只有档案明确声明的机型才认它们。
/// 这护的是 2026-11-17 那次事故：探针往 8 / 7 试色，分区表从 5/4/3 涨成五条，
/// 界面冒出 A~E 五个 tab、键盘按五等分画。目前：猎刃16 = Logo(8)；雷神 ZERO 与机械师 曙光16
/// = Logo(8) + 尾灯(7)。
/// </summary>
public class ExtraLightsTests
{
    private static DeviceProfile Profile(string id)
        => DeviceResolver.AllProfiles.First(p => p.Id == id);

    [Fact]
    public void 猎刃16档案只声明了Logo灯_没有尾灯()
    {
        var dev = new Device(Profile("thunderobot-leiren16").Raw);

        Assert.Equal(8, dev.ExtraLightAddrs["logo"]);
        Assert.False(dev.ExtraLightAddrs.ContainsKey("tail"));
        Assert.Single(dev.ExtraLightAddrs);
    }

    [Fact]
    public void 家族通用档案没有额外灯珠()
    {
        var dev = new Device(Profile("quanta-nl5").Raw);

        Assert.Empty(dev.ExtraLightAddrs);
    }

    [Fact]
    public void 尾灯只在三份声明过的档案里()
    {
        // 2026-12-02：雷神 ZERO 2023 的用户确认这台既有 Logo 灯也有尾灯（EC 7/8 两颗，
        // 采集里总是跟着键盘一起被原厂写）。其它档案不许凭空多出尾灯 —— 那等于在
        // 别人机器的背光页上摆一个点了没反应的色块。
        // 2026-12-02 追加：NLZE 那台是同一产品的另一块板（键盘没有分区，只有这两颗灯可调），
        // 单独一份档案。2026-12-10 追加：机械师 曙光16 同样两颗都有（用户确认），
        // 也是单独一份档案 —— 家族档案被没有独立灯珠的那几台共用。
        // 2026-12-24 追加：ZERO 2024 的 NLZF 板同样三区键盘 + Logo / 尾灯，单独一份档案。
        var withTail = DeviceResolver.AllProfiles
            .Where(p => new Device(p.Raw).ExtraLightAddrs.ContainsKey("tail"))
            .Select(p => p.Id)
            .OrderBy(id => id, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(["machenike-l16", "thunderobot-zero", "thunderobot-zero-nlze", "thunderobot-zero-nlzf"], withTail);
    }

    [Fact]
    public void 猎刃16专用档案优先级高于家族档案()
    {
        var specific = Profile("thunderobot-leiren16");
        var family = Profile("quanta-nl5");

        Assert.True(specific.Priority > family.Priority);
    }

    [Fact]
    public void 只有雷神猎刃16命中专用档案()
    {
        var leiren = Profile("thunderobot-leiren16");
        var ident = new JsonObject
        {
            ["system_vendor"] = "雷神",
            ["system_product"] = "猎刃16",
        };

        Assert.NotNull(DeviceMatcher.Match(leiren, ident));
        Assert.Null(DeviceMatcher.Match(leiren,
            new JsonObject { ["system_vendor"] = "COLORFUL", ["system_product"] = "G16 Pro" }));
    }

    [Fact]
    public void 非法地址与野名字不会被认成灯珠()
    {
        var raw = Profile("thunderobot-leiren16").Raw.DeepClone().AsObject();
        var ec = (JsonObject)raw["ec"]!;
        ec["kb_extra_lights"] = new JsonObject
        {
            ["logo"] = 8,
            ["tail"] = 0,          // 0 = 整条灯，不是独立灯珠
            ["keyboard"] = 5,      // 野名字
        };

        var dev = new Device(raw);

        Assert.Equal(8, dev.ExtraLightAddrs["logo"]);
        Assert.False(dev.ExtraLightAddrs.ContainsKey("tail"));
        Assert.False(dev.ExtraLightAddrs.ContainsKey("keyboard"));
    }
}
