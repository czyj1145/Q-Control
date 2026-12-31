using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// NL5 **模具家族**识别：七彩虹 隐星 G16 Pro、雷神 猎刃 16 等同一模具换牌子的机型，
/// 必须落到同一份档案上，**不需要采集档案**（2026-11-17 用户的要求）。
///
/// 为什么靠模具码而不是型号名：OEM 把 SMBIOS 整片填成营销名（本机三处都是 G16 Pro），
/// 换个牌子型号名就全变了；而模具码（NLXB/NLZD/NLZE/NLY）在整条产线上是同一套。
///
/// 钉死三件事：
///   · 模具码出现在**任一**位置（原厂注册表键 / 板号 / BIOS 版本 / 型号名组合）都能认出来；
///   · 没有模具码的机型**不许**被认成 NL5（雷神别的型号、别家的 G16 都必须落空）；
///   · BIOS 里"ONLY"这种字串不能被 `NLY` 误命中（词边界不是装饰）。
/// </summary>
public class Nl5FamilyMatchTests
{
    private static DeviceProfile Nl5()
        => DeviceResolver.AllProfiles.First(p => p.Id == "quanta-nl5");

    private static IReadOnlyList<string>? Fields(JsonObject ident)
        => DeviceMatcher.Match(Nl5(), ident)?.Fields;

    [Theory]
    [InlineData("NLY")]
    [InlineData("NLXB")]
    [InlineData("NLZD")]
    [InlineData("NLZE")]
    public void 板号是模具码就认(string board)
    {
        var fields = Fields(new JsonObject { ["board_product"] = board });
        Assert.NotNull(fields);
        Assert.Equal("board_product", Assert.Single(fields!));
    }

    [Theory]
    [InlineData("NLY_1.10")]
    [InlineData("NLXB V2.03")]
    [InlineData("InsydeH2O NLZE 1.05")]
    public void BIOS版本里带模具码也认(string bios)
    {
        Assert.NotNull(Fields(new JsonObject { ["bios_version"] = bios }));
    }

    [Fact]
    public void BIOS里的ONLY不算NLY()
    {
        // \b 词边界：ONLY 里的 NLY 前面是字母，不是边界 —— 少了这个会误伤一大片机器。
        Assert.Null(Fields(new JsonObject { ["bios_version"] = "ONLY_TEST_1.0" }));
    }

    [Theory]
    [InlineData("NL5")]
    [InlineData("NLY")]
    [InlineData("NLXB")]
    public void 原厂注册表项目号也算(string code)
    {
        var ident = new JsonObject { ["vendor_registry"] = new JsonObject { [code] = true } };
        Assert.Equal("vendor_registry", Assert.Single(Fields(ident)!));
    }

    [Fact]
    public void 注册表键存在但为假不算()
    {
        var ident = new JsonObject { ["vendor_registry"] = new JsonObject { ["NLY"] = false } };
        Assert.Null(Fields(ident));
    }

    [Theory]
    [InlineData("雷神", "猎刃16")]
    [InlineData("雷神科技", "猎刃 16 Pro")]
    [InlineData("THUNDEROBOT", "LeiShen 16")]
    public void 雷神猎刃16凭型号名组合也认(string vendor, string product)
    {
        var ident = new JsonObject { ["system_vendor"] = vendor, ["system_product"] = product };
        Assert.NotNull(Fields(ident));
    }

    [Fact]
    public void 雷神别的型号不许认成NL5()
    {
        // 只认「猎刃 16」这一档：雷神还有别的模具（猎刃 15 等），认错了就是往别的 EC 写风扇。
        var ident = new JsonObject { ["system_vendor"] = "雷神", ["system_product"] = "猎刃15" };
        Assert.Null(Fields(ident));
    }

    // ---- 2026-11-30 报障：型号名被 OEM 填成 R16 ----

    [Theory]
    [InlineData("雷神")]
    [InlineData("THUNDEROBOT")]
    public void 型号名填成R16时靠型号名就认出猎刃16(string vendor)
    {
        // 现场：猎刃16 的 SMBIOS 型号名是 R16，原来的型号名规则（猎刃16 / LeiShen 16）一个都不中。
        // 直接把 R16 当成这台机器的名字收进来（仍要求厂商是雷神），不必依赖板号。
        var ident = new JsonObject { ["system_vendor"] = vendor, ["system_product"] = "R16" };

        var dev = DeviceResolver.Resolve(ident, ecOverride: null, forceId: null);

        Assert.Equal("thunderobot-leiren16", dev.Id);
        Assert.Equal(3, dev.Ec.Fans);
    }

    [Theory]
    [InlineData("NLXB")]
    [InlineData("NLZD")]
    [InlineData("NLZE")]
    [InlineData("NLZF")]
    [InlineData("NLY")]
    public void 雷神板号只说明是这条模具_不等于三风扇(string board)
    {
        // 2026-12-02 报障：雷神 ZERO 2023（板号 NLZD、EC 实测两风扇、SKU 0x32）被
        // 「厂商=雷神 + 板号 ∈ 四种板号」这条规则认成猎刃16，界面多画一路恒 0 的 SYS。
        // 同一条模具的几种板号里既有三风扇（猎刃16）也有两风扇（隐星 G16 Pro、ZERO），
        // 所以板号只能落到家族档案（fans: 2），三路要么靠型号名、要么靠 SKU 认领。
        var ident = new JsonObject { ["system_vendor"] = "THUNDEROBOT", ["board_product"] = board };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("quanta-nl5", dev.Id);
        Assert.Equal(2, dev.Ec.Fans);
    }

    [Fact]
    public void 雷神ZERO2023落到自己的档案_两风扇()
    {
        // 采集包 adopt-ZERO-20261202-123815 的 identity 原样：板号 NLZD、型号名 ZERO。
        var ident = new JsonObject
        {
            ["system_vendor"] = "THUNDEROBOT",
            ["system_product"] = "ZERO",
            ["board_product"] = "NLZD",
            ["bios_version"] = "TP186",
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("thunderobot-zero", dev.Id);
        Assert.Equal(2, dev.Ec.Fans);
        Assert.Equal(2, dev.Caps()["fan_count"]!.GetValue<int>());
        // 原厂控制台三档齐全（2026-12-02 确认）⇒ 三张卡都摆，照档案白名单画
        Assert.Equal([1, 2, 3], dev.Caps()["gfx_modes"]!.AsArray()
                                      .Select(x => x!.GetValue<int>()).ToArray());
        // 键盘 3 区 + 两颗独立灯珠（Logo / 尾灯），7/8 不是键盘分区
        Assert.Equal(3, dev.Caps()["kb_zones"]!.GetValue<int>());
        Assert.Equal(8, dev.ExtraLightAddrs["logo"]);
        Assert.Equal(7, dev.ExtraLightAddrs["tail"]);
    }

    [Fact]
    public void 雷神ZERO2024_NLZF落到自己的档案_三区键盘加两颗独立灯()
    {
        // 采集包 adopt-ZERO-20261224-162358 的 identity 原样：板号 NLZF、型号名 ZERO、BIOS TP181。
        // 14900HX 这代是第三个板号：NLZF 不在 NLZD / NLZE 的 match 里，此前落进 generic 显示未适配。
        var ident = new JsonObject
        {
            ["system_vendor"] = "THUNDEROBOT",
            ["system_product"] = "ZERO",
            ["board_product"] = "NLZF",
            ["bios_version"] = "TP181",
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("thunderobot-zero-nlzf", dev.Id);
        Assert.Equal("雷神 ZERO", dev.Name);
        Assert.True(dev.MachineTrusted);
        Assert.True(dev.CalibratedForMachine);
        Assert.True(dev.WritesAllowed);
        Assert.Equal(2, dev.Ec.Fans);
        Assert.False(dev.SysChannelAllowed);
        // 三区彩色键盘 + Logo(8) / 尾灯(7) 两颗独立灯珠
        Assert.Equal(3, dev.Caps()["kb_zones"]!.GetValue<int>());
        Assert.True(dev.Caps()["keyboard_rgb"]!.GetValue<bool>());
        Assert.Equal(8, dev.ExtraLightAddrs["logo"]);
        Assert.Equal(7, dev.ExtraLightAddrs["tail"]);
        // 三档性能 / 三档显卡 / 手动风扇与曲线
        Assert.Equal(["office", "game", "beast"], dev.Caps()["perf_modes"]!.AsArray()
                                                        .Select(x => x!.GetValue<string>()).ToArray());
        Assert.Equal([1, 2, 3], dev.Caps()["gfx_modes"]!.AsArray()
                                      .Select(x => x!.GetValue<int>()).ToArray());
        Assert.True(dev.Caps()["fan_manual"]!.GetValue<bool>());
        Assert.True(dev.Caps()["fan_curve"]!.GetValue<bool>());
    }

    [Fact]
    public void 雷神ZERO_NLZE_键盘只有亮度加两颗独立灯_风扇能力按实机写入判定()
    {
        // 采集包 adopt-ZERO-20261202-232415 的 identity 原样：板号 NLZE、型号名 ZERO、BIOS TP185。
        // 键盘只有三档亮度，能调颜色的只有 Logo(8) 与尾灯(7)。
        // 风扇不能按板号一刀切：12-19 的单台采集出现 0x0205 写入失败，
        // 而 0.3.2 在这台 NLZE 上自定义风扇可用。档案保留写命令与能力，由实机写入判定。
        var ident = new JsonObject
        {
            ["system_vendor"] = "THUNDEROBOT",
            ["system_product"] = "ZERO",
            ["board_product"] = "NLZE",
            ["bios_version"] = "TP185",
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("thunderobot-zero-nlze", dev.Id);
        Assert.Equal("雷神 ZERO", dev.Name);
        Assert.Equal(2, dev.Ec.Fans);
        Assert.Equal(0, dev.Caps()["kb_zones"]!.GetValue<int>());
        // 键盘不是彩色键盘（没有分区、只有三档亮度）⇒ keyboard_rgb 与 kb_zones 一致为假；
        // 背光页的形态由 BacklightBrightnessOnly 决定，不靠这个位。
        Assert.False(dev.Caps()["keyboard_rgb"]!.GetValue<bool>());
        Assert.True(dev.BacklightBrightnessOnly,
                    "backlight_mode=" + (dev.Raw["ec"] is JsonObject e ? e["backlight_mode"]?.ToJsonString() ?? "null" : "ec 缺失"));
        // 灯效只有三码（这台没有流光溢彩 7），界面按白名单摆
        Assert.Equal([1, 3, 6], dev.KbEffects.ToArray());
        // Logo / 尾灯是键盘之外的两颗，不占分区
        Assert.Equal(8, dev.ExtraLightAddrs["logo"]);
        Assert.Equal(7, dev.ExtraLightAddrs["tail"]);
        // 性能 / 显卡与 NL5 一致；风扇写命令与能力表按 NL5 口径开放
        Assert.Equal(["office", "game", "beast"], dev.Caps()["perf_modes"]!.AsArray()
                                                        .Select(x => x!.GetValue<string>()).ToArray());
        Assert.True(dev.Caps()["fan_manual"]!.GetValue<bool>());
        Assert.True(dev.Caps()["fan_curve"]!.GetValue<bool>());
        Assert.True(dev.Caps()["gfx_switch"]!.GetValue<bool>());
        Assert.Equal([1, 2, 3], dev.Caps()["gfx_modes"]!.AsArray()
                                     .Select(x => x!.GetValue<int>()).ToArray());
        var ec = dev.Raw["ec"]!.AsObject();
        Assert.Equal("0x0205", ec["cmd"]!["fan"]!.GetValue<string>());
        Assert.Equal("0x0206", ec["cmd"]!["omcc"]!.GetValue<string>());
        Assert.Equal(["d0", "a", "d2"], ec["fan_slots"]!.AsArray()
                                            .Select(x => x!.GetValue<string>()).ToArray());
        Assert.Contains("0x0206", string.Join(",", ec["confirm_required"]!.AsArray().Select(x => x!.GetValue<string>())));
        // `/api/device` 的形态也一起钉住：界面 / 排障都读这一段
        var view = dev.View();
        Assert.Equal("brightness", view["backlight"]!["mode"]!.GetValue<string>());
        Assert.Equal([1, 3, 6], view["backlight"]!["effects"]!.AsArray()
                                     .Select(x => x!.GetValue<int>()).ToArray());
        Assert.True(view["lights"]!["logo"]!.GetValue<bool>());
        Assert.True(view["lights"]!["tail"]!.GetValue<bool>());
    }

    [Fact]
    public void NLZE档案说明不残留三区结论()
    {
        // 12-03 的旧结论（硬件三区 / 地址 5/4/3 可写 / 有流光溢彩）会经 /api/device 与
        // 采集报告显示给用户，和能力表互相打脸。改完 caps 后必须连说明一起改，两份档案副本同理。
        var raw = DeviceResolver.AllProfiles.First(p => p.Id == "thunderobot-zero-nlze").Raw;
        // 直接拼 notes 原文：ToJsonString() 会把中文转成 \uXXXX，子串断言会永远找不到（空转）。
        var text = string.Join("\n", raw["notes"]!.AsArray().Select(n => n!.GetValue<string>()));

        // 能力表本身先钉住
        Assert.Equal(0, raw["caps"]!["kb_zones"]!.GetValue<int>());
        Assert.Equal("brightness", raw["ec"]!["backlight_mode"]!.GetValue<string>());
        Assert.True(raw["caps"]!["fan_manual"]!.GetValue<bool>());
        Assert.True(raw["caps"]!["fan_curve"]!.GetValue<bool>());

        // 历史那条会提到旧结论，不在这里挡；只挡仍被当成"当前结论"的说法。
        Assert.DoesNotContain("kb_zones = 3", text);
        Assert.DoesNotContain("地址 5/4/3 可写", text);
        Assert.Contains("键盘没有分区背光", text);
        Assert.DoesNotContain("固件不认用户自定义风扇", text);
        Assert.DoesNotContain("caps.fan_manual / fan_curve = false", text);
        Assert.Contains("写入失败", text);
        Assert.Contains("adopt-ZERO-20261220-185137", text);
        Assert.Contains("a0 = 512", text);
        Assert.Contains("fan_sweep", text);
    }

    [Fact]
    public void 三区键盘的机型不是只有亮度()
    {
        // 反向护栏：`kb_zones = 0` 在别处表示"没声明"，别让普通三区机型的背光页被误判成无分区。
        var dev = new Device(DeviceResolver.AllProfiles.First(p => p.Id == "thunderobot-zero").Raw);

        Assert.False(dev.BacklightBrightnessOnly);
        Assert.Equal(4, dev.KbEffects.Count);
    }

    [Fact]
    public void 雷神ZERO但板号不是NLZD不套这份档案()
    {
        // 型号名 ZERO 本身不足以认机型：同名 / 同系列还有别的平台，只认名字就会拿错偏移读温度。
        // 板号也不按代际推：NLZD / NLZE / NLZF 各有一份档案，未知板号（这里 NLZZ）落回通用档案。
        var ident = new JsonObject
        {
            ["system_vendor"] = "THUNDEROBOT",
            ["system_product"] = "ZERO",
            ["board_product"] = "NLZZ",
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.NotEqual("thunderobot-zero", dev.Id);
        Assert.NotEqual("quanta-nl5", dev.Id);
        Assert.Equal("quanta-gmwmi-generic", dev.Id);
    }

    [Fact]
    public void ZERO不会被SKU升级成猎刃16()
    {
        // ZERO 是 NLZD 那块板、不是 NL5 模具（2026-12-02 用户指正）。`BetterBySku` 的第三道门
        // 是「同模具家族」—— 这里必须拦住，否则一台 SKU 报 0x33 的 ZERO 会被换成
        // 三风扇 + Logo 的猎刃16 档案，又回到"多画一路风扇"那条老路上。
        Assert.Null(DeviceResolver.BetterBySku(DeviceOf("thunderobot-zero"), 0x33));
        Assert.Null(DeviceResolver.BetterBySku(DeviceOf("thunderobot-zero"), 0x35));
    }

    [Fact]
    public void 雷神ZERO的型号名不能被别家厂商捡走()
    {
        // 「ZERO」是个通用词（微星 / 机械革命都有同名系列），必须连厂商和板号一起对上。
        var ident = new JsonObject
        {
            ["system_vendor"] = "MSI",
            ["system_product"] = "ZERO",
            ["board_product"] = "NLZD",
        };

        Assert.NotEqual("thunderobot-zero", DeviceResolver.Resolve(ident, null, null).Id);
    }

    [Fact]
    public void R16这个型号名不能被别家厂商捡走()
    {
        // R16 只有配上雷神才认：别家机器叫 R16 的一律不许进这份三风扇 + Logo 档案。
        var ident = new JsonObject { ["system_vendor"] = "ASUS", ["system_product"] = "R16" };
        Assert.Null(Fields(ident));
        Assert.NotEqual("thunderobot-leiren16", DeviceResolver.Resolve(ident, null, null).Id);
    }

    [Fact]
    public void 别家的NLY板号只落到家族档案()
    {
        // 同一条板号规则必须带厂商：七彩虹那台是两风扇，不能被拉进猎刃16（三风扇 + Logo）。
        var ident = new JsonObject
        {
            ["system_vendor"] = "COLORFUL",
            ["system_product"] = "G16 Pro",
            ["board_product"] = "NLY",
        };

        Assert.Equal("quanta-nl5", DeviceResolver.Resolve(ident, ecOverride: null, forceId: null).Id);
    }

    [Fact]
    public void 别家的G16Pro不许认成NL5()
    {
        var ident = new JsonObject { ["system_vendor"] = "ASUS", ["system_product"] = "G16 Pro" };
        Assert.Null(Fields(ident));
    }

    [Fact]
    public void 空身份什么都不命中()
    {
        Assert.Null(Fields(new JsonObject()));
    }

    [Theory]
    [InlineData(0x33u)]
    [InlineData(0x34u)]
    [InlineData(0x35u)]
    public void SKU命中家族表就认到NL5档案(uint sku)
    {
        // 这就是"免采集"的最后一道：机型指纹一个都没中，但 EC 说自己是 0x33/0x34/0x35，
        // 于是仍然落到 NL5 家族档案上（FanControlPortable 只有这条路，连品牌串都没有）。
        // 0x34/0x35 出自原厂 daemon `(sku-52)<=1`，0x33 是第三方工具的判据。
        // 0x34 现在在家族表里判 2 路（SKU 52 的外部样本两风扇），但仍留在表里 ⇒ 照样能被认到；
        // 雷神猎刃16 有更专用的档案（priority 150），所以认到它也算命中家族 ——
        // 关键是"认到一张声明过这个 SKU 的三风扇档案"，不是写死某个 id。
        var profile = DeviceResolver.ProfileBySku(sku);
        Assert.NotNull(profile);
        Assert.Contains(profile!.Id, new[] { "quanta-nl5", "thunderobot-leiren16" });
    }

    [Theory]
    [InlineData(0x00u)]
    [InlineData(0x99u)]
    public void 没人认领的SKU不许乱认(uint sku)
    {
        // 档案没在 ec.fans_by_sku 里声明过的 SKU，一律不认 —— 否则别的模具会被当成 NL5，
        // 按错的偏移读温度（"显示错的值"比"不显示"危险得多）。
        Assert.Null(DeviceResolver.ProfileBySku(sku));
    }

    [Fact]
    public void 按SKU升级保留EC准入但不继承0x0207信用()
    {
        // 已可信的家族档案机（G16 Pro）若 EC SKU 报 0x33 会升到猎刃16：升级只换命令表与
        // 风扇路数，同一台机器不该突然变成「未适配」（那会把整条 EC 读写挡死）。
        // 但 SKU 说不出固件实现 0x0207，也不能把猎刃16 的标定信用一起带过来。
        var current = DeviceResolver.Resolve(new JsonObject
        {
            ["system_vendor"] = "COLORFUL",
            ["system_product"] = "G16 Pro",
        }, null, null);
        Assert.True(current.MachineTrusted);

        var profile = DeviceResolver.AllProfiles.First(p => p.Id == "thunderobot-leiren16");
        var upgraded = current.WithSkuUpgrade(profile, new MatchResult([], new JsonObject()));

        Assert.Equal("thunderobot-leiren16", upgraded.Id);
        Assert.True(upgraded.MachineTrusted);         // EC 准入（读/写）保持开着
        Assert.False(upgraded.CalibratedForMachine);
        Assert.False(upgraded.SysReadable);           // 不继承 0x0207 信用
        Assert.False(upgraded.SysChannelAllowed);
        Assert.False(upgraded.ExtraLightsAllowed);    // 灯珠也不跟 SKU 走
        Assert.True(upgraded.WritesAllowed);
        Assert.True(upgraded.WithEcOverride(false).MachineTrusted);   // 换总闸不丢准入
    }

    private static Device DeviceOf(string id)
        => new(DeviceResolver.AllProfiles.First(p => p.Id == id).Raw);

    [Theory]
    [InlineData(0x33u)]
    [InlineData(0x35u)]
    public void 三风扇SKU把已认出的家族档案升级到猎刃16(uint sku)
    {
        // 用户要的「靠有没有 SYS 风扇识别猎刃16」：名字/注册表只认到 NL5 家族，
        // 但 EC SKU 报三路，且猎刃16 档案写了 sku_claim_fans=3 ⇒ 升级，
        // 这样 Logo 行才会出现（家族档案没声明 kb_extra_lights）。
        var family = DeviceOf("quanta-nl5");
        var best = DeviceResolver.BetterBySku(family, sku);

        Assert.NotNull(best);
        Assert.Equal("thunderobot-leiren16", best!.Id);
        Assert.True(new Device(best.Raw).ExtraLightAddrs.ContainsKey("logo"));
    }

    [Fact]
    public void 两风扇的SKU52不许升级到猎刃16()
    {
        // 2026-11-22 外部样本（control-center-lite，隐星 G16 2024 / RTX 4070 / SKU 52 = 0x34）
        // 实测 0x0207 的 a3=0、无第三风扇 ⇒ 0x34 在 NL5 档案里改判 2 路。
        // 这台机器既没有第三风扇也没有 Logo，不能被"升"到猎刃16 那份档案上。
        Assert.Null(DeviceResolver.BetterBySku(DeviceOf("quanta-nl5"), 0x34));
    }

    [Theory]
    [InlineData(0x00u)]
    [InlineData(0x32u)]
    public void 两风扇SKU不升级(uint sku)
    {
        // 本机 G16 就走这条：家族档案已经认出，但 SKU 不是三路 ⇒ 一个字节都不动。
        Assert.Null(DeviceResolver.BetterBySku(DeviceOf("quanta-nl5"), sku));
    }

    [Fact]
    public void 猎刃16档案就是三风扇()
    {
        // 用户 2026-11-22 确认：猎刃16 的 40 系、50 系显卡版本都是三风扇 + Logo 灯。
        // 三风扇是这台机型的配置事实，直接写 `ec.fans: 3`，不靠 SKU 推 —— 0x34 已证是两风扇无 Logo。
        var dev = DeviceOf("thunderobot-leiren16");
        Assert.Equal(3, dev.Ec.Fans);
        Assert.Equal(3, dev.Caps()["fan_count"]!.GetValue<int>());
        Assert.True(dev.ExtraLightAddrs.ContainsKey("logo"));
    }

    [Fact]
    public void 已经认到猎刃16不重复升级()
    {
        Assert.Null(DeviceResolver.BetterBySku(DeviceOf("thunderobot-leiren16"), 0x33));
    }

    [Fact]
    public void 别的模具不许被SKU抢走()
    {
        // 已验证、同模具字符串不同 ⇒ 即使 SKU 表里有也不能升级（防止按错偏移读温度）。
        var raw = DeviceResolver.AllProfiles.First(p => p.Id == "thunderobot-leiren16").Raw;
        var foreign = (JsonObject)raw.DeepClone();
        foreign["id"] = "foreign-three-fan";
        foreign["mold"] = "别的模具";
        foreign["priority"] = 110;                 // 优先级仍低，排除"只是没抢过"的假通过
        Assert.Null(DeviceResolver.BetterBySku(new Device(foreign), 0x33));
    }

    [Fact]
    public void 老广达落通用档案后不许按SKU冒充NL5()
    {
        // 2026-11-28 用户报障：有老广达用户反馈界面显示「广达 NL5」。
        // 根因：generic 的 match 只有一条「本机存在 RW_GMWMI 类」，老广达（GM6PQ / GM7）同样满足；
        // 0x0201 在那些机器上读回 0x33~0x35 时，未验证分支原先**无条件**认领 ⇒ 换成 nl5（0x34）
        // 甚至猎刃16（0x33/0x35），而这两份都是 verified ⇒ 顺带把 EC 写入口打开。
        var generic = DeviceOf("quanta-gmwmi-generic");
        Assert.False(generic.Verified);
        Assert.Equal("Quanta / RW_GMWMI 家族", generic.Mold);

        foreach (var sku in new uint[] { 0x33, 0x34, 0x35 })
            Assert.Null(DeviceResolver.BetterBySku(generic, sku));
    }

    [Fact]
    public void 未验证的采集草案靠模具家族仍能升级()
    {
        // 收紧后要保证「同模具」这条路没被误伤：草案的 mold 是 "Quanta NL5"，
        // 与内置档案归一后一致 ⇒ 照样能升到更专用的猎刃16（0x33）。
        var raw = DeviceResolver.AllProfiles.First(p => p.Id == "quanta-nl5").Raw;
        var draft = (JsonObject)raw.DeepClone();
        draft["id"] = "draft-nl5-unverified";
        draft["mold"] = "Quanta NL5";
        draft["verified"] = false;
        draft["priority"] = 50;

        var best = DeviceResolver.BetterBySku(new Device(draft), 0x33);

        Assert.NotNull(best);
        Assert.Equal("thunderobot-leiren16", best!.Id);
    }

    [Fact]
    public void 通用档案不再按SKU猜风扇路数()
    {
        // 同一件事的另一半：SKU 判三路也是 NL5 产线的实证，不能拿来做"未知机型"的默认。
        // 三风扇的贴牌机改由 `ec.sys_probe` 实测（0x0207 a3 连续两次 300~8000 RPM）升级。
        var generic = DeviceOf("quanta-gmwmi-generic");
        Assert.Empty(generic.Ec.FansBySku);
        Assert.Equal(2, generic.Ec.Fans);
    }

    [Fact]
    public void 一键采集草案的模具名与内置档案算同一家族()
    {
        // 草案的 `mold` 是 DeviceProfileDraft 拼的 "Quanta " + 项目号 = "Quanta NL5"；
        // 内置档案写 "Quanta NL5（NLXB / NLZD / NLZE / NLY）"。按整串比 ⇒ 同一台机器
        // 永远升不到正式档案（2026-11-22 对着真机草案发现的）。
        var raw = DeviceResolver.AllProfiles.First(p => p.Id == "quanta-nl5").Raw;
        var draft = (JsonObject)raw.DeepClone();
        draft["id"] = "draft-nl5";
        draft["mold"] = "Quanta NL5";
        draft["priority"] = 50;

        var best = DeviceResolver.BetterBySku(new Device(draft), 0x33);

        Assert.NotNull(best);
        Assert.Equal("thunderobot-leiren16", best!.Id);
    }

    // ---- `calibrated_for`：档案标定的是哪台（2026-12-08）----

    [Fact]
    public void 同模具的别的型号落进NL5档案_但不许读0x0207()
    {
        // 2026-12-08 现场：隐星 G15（老版 NL5 固件 + ControlCenter 3.0）。
        // 它只靠模具码（原厂注册表 NL5 / 板号）落进 quanta-nl5，而那份档案 `verified: true` ——
        // 可 `verified` 说的是"档案在参考机（G16 Pro）上标定过"，不是"这台验过"。
        // 它按 SKU 被算成三风扇后，**每一拍**都在问一条它的固件可能没实现的 0x0207，
        // 结果不打开原厂控制中心也卡死、关机要长按电源、拔电 30 秒才清得掉。
        //
        // 2026-12-10：这台机器有了自己的档案（colorful-g15），于是连"落进家族档案"都不再发生 ——
        // 家族档案借给它的三区彩色键盘、整条地址 6、流光溢彩全都不成立（它只有一条白光灯带、
        // 三档亮度）。判据分开看：认到的是哪份档案、能不能信这台、允不允许写。
        var ident = new JsonObject
        {
            ["system_vendor"] = "COLORFUL",
            ["system_product"] = "G15",
            ["board_product"] = "NL5",
            ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("colorful-g15", dev.Id);      // 专属档案优先于模具家族
        Assert.True(dev.Verified);                 // 用户确认「除背光外与 G16 Pro 一致」
        Assert.True(dev.MachineTrusted);
        Assert.False(dev.SysChannelAllowed);       // 两风扇 ⇒ 0x0207 一条都不发
        Assert.False(dev.BacklightWritable);       // ⇒ 0x0100 一条都不发（它会让 EC 卡死）
        Assert.Equal(0, dev.KbZones);              // 没有键盘分区
    }

    [Fact]
    public void 没有专属档案的同模具型号_认得出但不读0x0207也不写背光()
    {
        // 同模具、型号名没登记、只剩注册表项目号能认的机器：家族档案照旧认得出，
        // 但"档案验过"不等于"这台验过" ⇒ 0x0207 一条都不发。
        var ident = new JsonObject
        {
            ["system_vendor"] = "COLORFUL",
            ["system_product"] = "G17",
            ["board_product"] = "NL5",
            ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("quanta-nl5", dev.Id);
        Assert.True(dev.Verified);                 // 档案本身是标定过的
        Assert.False(dev.CalibratedForMachine);    // 但不是这一台
        Assert.False(dev.SysReadable);             // ⇒ 0x0207 一条都不发
        Assert.True(dev.BacklightWritable);        // 家族档案没有"不接管背光"这条
    }

    [Fact]
    public void 本机型号就是标定那台_但只有两风扇也不碰第三路()
    {
        // 型号名对得上只说明"这台是 G16 Pro"，而这类档案写的是 fans: 2 ——
        // 双风扇机读 0x0207 / 给 UFA3 下发转速都是拿 EC 通道去赌（2026-12-08 定）。
        var ident = new JsonObject
        {
            ["system_vendor"] = "COLORFUL",
            ["system_product"] = "G16 Pro",
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("quanta-nl5", dev.Id);
        Assert.True(dev.CalibratedForMachine);
        Assert.True(dev.MachineTrusted);            // 型号可信 ⇒ EC 准入门开着
        Assert.False(dev.SysChannelAllowed);        // 但第三路不存在 ⇒ 不读 0x0207、不写 UFA3
    }

    [Fact]
    public void 采集出来的用户档案算本机可信()
    {
        // 一键采集的产物恒为 `verified: false`（作者还没复核），但它**是在这台机器上采的** ——
        // 所以它是机器级证据：EC 准入照开，不必等内置档案。
        var raw = DeviceResolver.AllProfiles.First(p => p.Id == "quanta-gmwmi-generic").Raw;
        var dev = new Device(raw, null, null,
                             extraLightsByProfile: true, calibratedForMachine: false, fromUserProfile: true);

        Assert.False(dev.Verified);         // 档案层面还没复核
        Assert.True(dev.MachineTrusted);    // 但来自本机采集 ⇒ 可信
    }

    [Fact]
    public void 采集出来的三风扇档案读写同一判据()
    {
        // 2026-12-08 晚：采集时 `MachineAdopt` 3.54 真的发过 0x0207，只有连续读到可信
        // SYS 转速才把 fans 写成 3 —— 所以这种档案既该给 UFA3 下发转速，也该读 0x0207。
        // 以前读侧多要一条 `calibrated_for`，结果是只写不读：SYS 圈没温度、曲线不控第三路。
        var raw = (JsonObject)DeviceResolver.AllProfiles
            .First(p => p.Id == "quanta-gmwmi-generic").Raw.DeepClone();
        raw["ec"]!["fans"] = 3;

        var dev = new Device(raw, null, null, extraLightsByProfile: true,
                             calibratedForMachine: false, fromUserProfile: true);

        Assert.True(dev.MachineTrusted);
        Assert.True(dev.SysChannelAllowed);          // 写侧：第三路可以下发
        Assert.True(dev.Ec.SysSub >= 0 && dev.Ec.SysLayout.Count > 0);

        Assert.True(SysReadPolicy.ShouldRead(
            dev.MachineTrusted, dev.SysChannelAllowed,
            dev.Ec.SysSub >= 0, dev.Ec.SysLayout.Count > 0));   // 读侧必须同源
    }

    [Fact]
    public void 通用档案的机器不算本机可信()
    {
        // 只靠「存在 RW_GMWMI」认领的机器（老广达、隐星 G15 这类没落进任何机型档案的）：
        // 型号名对不上任何 calibrated_for ⇒ EC 一个字节都不发（2026-12-08 现场：打开程序几秒就卡死）。
        var ident = new JsonObject
        {
            ["system_vendor"] = "MECHREVO",
            ["system_product"] = "GM6PQ",
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("quanta-gmwmi-generic", dev.Id);
        Assert.False(dev.MachineTrusted);
    }

    [Theory]
    [InlineData("THUNDEROBOT", "猎刃 16", "NLZE")]   // 猎刃16（型号名带空格）
    [InlineData("THUNDEROBOT", "R16", "NLXB")]       // 猎刃16（SMBIOS 被填成 R16）
    public void 验证过的三风扇机型才碰第三路(string vendor, string product, string board)
    {
        // 三风扇机型（猎刃16）是唯一允许发 0x0207、给 UFA3 下发转速的一类：
        // 档案 `fans: 3` ∧ 型号名命中 `calibrated_for` ∧ 档案验过。
        var ident = new JsonObject
        {
            ["system_vendor"] = vendor,
            ["system_product"] = product,
            ["board_product"] = board,
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("thunderobot-leiren16", dev.Id);
        Assert.Equal(3, dev.Ec.Fans);
        Assert.Equal("profile", dev.Ec.FansSource);
        Assert.True(dev.SysChannelAllowed, $"认到了 {dev.Id} 却没算三风扇");
    }

    [Theory]
    [InlineData("ZERO", "NLZD")]
    [InlineData("ZERO", "NLZE")]
    [InlineData("ZERO", "NLZF")]
    public void 两风扇的ZERO不碰第三路(string product, string board)
    {
        // 同模具、也标定过，但物理上就两路：SYS 圈不摆，0x0205 的第三槽只写 255。
        var ident = new JsonObject
        {
            ["system_vendor"] = "THUNDEROBOT",
            ["system_product"] = product,
            ["board_product"] = board,
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.True(dev.CalibratedForMachine, $"认到了 {dev.Id} 却没算标定");
        Assert.False(dev.SysChannelAllowed);
    }

    [Fact]
    public void SKU判上来的三路不算档案声明_不碰第三路()
    {
        // `fans_by_sku` 判的是"这条产线有这一档"，不是"这台装了第三颗风扇"。
        // 一旦路数来源变成 sku，第三路就退回不读不写（UFA3 只写 255）。
        var dev = DeviceResolver.Resolve(new JsonObject
        {
            ["system_vendor"] = "COLORFUL",
            ["system_product"] = "G16 Pro",
        }, null, null);

        Assert.True(dev.Ec.ApplySku(0x33));
        Assert.Equal(3, dev.Ec.Fans);
        Assert.Equal("sku", dev.Ec.FansSource);
        Assert.False(dev.SysChannelAllowed);
    }

    [Fact]
    public void 强制预览的档案不算本机标定()
    {
        // `--device` 只是"看看别的机型长什么样"，绝不能借它的信用去读本机 EC。
        var dev = DeviceResolver.Resolve(new JsonObject(), null, "quanta-nl5");

        Assert.Equal("quanta-nl5", dev.Id);
        Assert.False(dev.CalibratedForMachine);
        Assert.False(dev.SysReadable);
    }

    // ---- 神舟 QNLYS Series（2026-12-08 采集包 adopt-QNLYS-Series-20261208-222719）----

    [Fact]
    public void 神舟QNLYS落进NL5档案_并算这台标定过()
    {
        // 采集包里的 identity 原样：厂商 Hasee Computer、型号名与板号都是 QNLYS Series
        // （NL5 模具换牌子，原厂注册表落在 NL5 下）。
        // 读侧：0x0200 布局逐项与档案一致、CPU/显卡温度与外部参照逐帧对得上；
        // 写侧：0x0300 写 0/1/2 读回全一致、0x0100 写 0/2 档后 status@20 读回一致。
        // ⇒ 这台是标定过的，不是"借参考机的信用"。
        var ident = new JsonObject
        {
            ["system_vendor"] = "Hasee Computer",
            ["system_product"] = "QNLYS Series",
            ["board_product"] = "QNLYS Series",
            ["bios_version"] = "SP261",
            ["vendor_registry"] = new JsonObject { ["NL5"] = true },
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("quanta-nl5", dev.Id);
        Assert.True(dev.MachineTrusted);          // 型号名在 calibrated_for 里 ⇒ EC 准入开着
        Assert.Equal(2, dev.Ec.Fans);
        Assert.False(dev.SysChannelAllowed);      // 两风扇 ⇒ 不读 0x0207、UFA3 只写 255
    }

    [Fact]
    public void 原厂注册表键没了_神舟QNLYS仍靠型号名认出来()
    {
        // 那台机器的原厂控制中心没装，注册表键随时可能被清掉：只剩 SMBIOS 时也要认得出，
        // 否则它会掉到通用档案，EC 一个字节都不发（温度/转速整块消失）。
        var ident = new JsonObject
        {
            ["system_vendor"] = "Hasee Computer",
            ["system_product"] = "QNLYS Series",
            ["board_product"] = "QNLYS Series",
            ["bios_version"] = "SP261",
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("quanta-nl5", dev.Id);
        Assert.True(dev.MachineTrusted);
    }

    [Theory]
    [InlineData("QNLYS Series")]
    // 2026-12-13 issue #6：同系列另一台 BIOS 只报 `QNLYS`。原先 calibrated_for 只收 Series 那种写法，
    // 这台 match 命中、型号名却不算标定过 ⇒ EC 全停、界面显示未适配，用户又交了一份采集包。
    [InlineData("QNLYS")]
    public void 神舟QNLYS不带Series也落进NL5档案_并算这台标定过(string product)
    {
        // 只剩 SMBIOS（原厂注册表键被清掉）：厂商 Hasee + 系列名，两种写法都要认。
        var ident = new JsonObject
        {
            ["system_vendor"] = "Hasee Computer",
            ["system_product"] = product,
            ["board_product"] = product,
            ["bios_version"] = "SP261",
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("quanta-nl5", dev.Id);
        Assert.True(dev.MachineTrusted);          // 型号名在 calibrated_for 里 ⇒ EC 准入开着
        Assert.Equal(2, dev.Ec.Fans);
        Assert.False(dev.SysChannelAllowed);      // 两风扇 ⇒ 不读 0x0207、UFA3 只写 255
    }

    [Fact]
    public void 别家厂商叫QNLYS不许认成NL5()
    {
        // QNLYS 只是模具名（Quanta NLYS）。证据只覆盖神舟这一档：
        // 别家 SMBIOS 若也填这串，不许顺手把 EC 读写权限给它。
        var ident = new JsonObject
        {
            ["system_vendor"] = "MECHREVO",
            ["system_product"] = "QNLYS Series",
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        Assert.Null(DeviceMatcher.Match(Nl5(), ident));
        Assert.Equal("quanta-gmwmi-generic", DeviceResolver.Resolve(ident, null, null).Id);
    }

    [Fact]
    public void 别家厂商叫QNLYS不带Series也不许认成NL5()
    {
        // 放宽正则只放宽写法，不放宽厂商：`QNLYS` 三个字谁都能填进 SMBIOS。
        var ident = new JsonObject
        {
            ["system_vendor"] = "MECHREVO",
            ["system_product"] = "QNLYS",
            ["board_product"] = "QNLYS",
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        Assert.Null(DeviceMatcher.Match(Nl5(), ident));
        Assert.Equal("quanta-gmwmi-generic", DeviceResolver.Resolve(ident, null, null).Id);
    }

    // ---- 机械师 曙光16（2026-12-10 采集包 adopt-L16-20261210-203548）----

    [Fact]
    public void 机械师曙光16落到自己的档案_并算这台标定过()
    {
        // 采集包里的 identity 原样：厂商 MACHENIKE、型号名 L16、系列名 Light series、
        // 板号 NLYA、BIOS NP261，原厂注册表项目号 NL5。
        // 读侧：0x0200 布局逐项与档案一致（温度 4/8、转速 12/16、背光 20）；
        // 写侧：0x0300 写 0/1/2 读回全一致、0x0100 写 0/2 档后 status@20 读回一致；
        // 原厂三区背光地址 3/4/5、两路风扇。⇒ 这台是标定过的，不是"借参考机的信用"。
        // 它有自己的档案而不是并进家族：这台有 Logo 灯与尾灯（用户确认），
        // 家族里那几台没有 —— 写进家族档案会给他们画出不存在的灯。
        var ident = new JsonObject
        {
            ["system_vendor"] = "MACHENIKE",
            ["system_product"] = "L16",
            ["system_family"] = "Light series",
            ["board_product"] = "NLYA",
            ["bios_version"] = "NP261",
            ["vendor_registry"] = new JsonObject { ["NL5"] = true },
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("machenike-l16", dev.Id);
        Assert.Equal("机械师 曙光16", dev.Name);   // 型号名与档案名重复的部分不再括注
        Assert.True(dev.CalibratedForMachine);
        Assert.True(dev.MachineTrusted);          // 型号名在 calibrated_for 里 ⇒ EC 准入开着
        Assert.True(dev.WritesAllowed);           // 写验证过（0x0300 三值 + 0x0100 两档）
        Assert.True(dev.BacklightWritable);       // 三区彩色键盘，0x0100 照发
        Assert.Equal(3, dev.KbZones);
        Assert.Equal(2, dev.Ec.Fans);
        Assert.False(dev.SysChannelAllowed);      // 两风扇 ⇒ 不读 0x0207、UFA3 只写 255
        // 独立灯珠：Logo = 8、尾灯 = 7（反编译的 REG_LED 枚举）
        Assert.Equal(8, dev.ExtraLightAddrs["logo"]);
        Assert.Equal(7, dev.ExtraLightAddrs["tail"]);
        // 用户确认原厂控制台三档齐全 ⇒ 三张卡都摆
        Assert.Equal([1, 2, 3], dev.Caps()["gfx_modes"]!.AsArray()
                                      .Select(x => x!.GetValue<int>()).ToArray());
        Assert.True(dev.Caps()["gfx_switch"]!.GetValue<bool>());
    }

    [Fact]
    public void 原厂注册表键没了_曙光16仍靠型号名认出来()
    {
        // 原厂控制中心被卸载后注册表键随时会被清掉：只剩 SMBIOS 也要认得出，
        // 否则它会掉到通用档案、EC 一个字节都不发（温度/转速整块消失），
        // 而这台在采集包里读写两项都验过。
        var ident = new JsonObject
        {
            ["system_vendor"] = "MACHENIKE",
            ["system_product"] = "L16",
            ["board_product"] = "NLYA",
            ["bios_version"] = "NP261",
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("machenike-l16", dev.Id);
        Assert.True(dev.MachineTrusted);
    }

    [Fact]
    public void 别家厂商叫L16不许认成曙光16()
    {
        // `L16` 这种字母加两位数字的型号名各家都用（系统厂商不同就是别的机器），
        // 只认「MACHENIKE / 机械师 + L16」这一档，别把 EC 读写权限顺手给出去。
        var ident = new JsonObject
        {
            ["system_vendor"] = "ASUS",
            ["system_product"] = "L16",
            ["board_product"] = "L16",
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        Assert.Equal("quanta-gmwmi-generic", DeviceResolver.Resolve(ident, null, null).Id);
    }

    [Fact]
    public void 别家厂商用NLYA板号也不算曙光16()
    {
        // 板号那条同样带厂商：NLYA 只说明是这条板，别家挂这块板也不一定带 Logo / 尾灯，
        // 更不该顺手继承已验证档案的写权限。
        var ident = new JsonObject
        {
            ["system_vendor"] = "Hasee",
            ["system_product"] = "NLYA Series",
            ["board_product"] = "NLYA",
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.NotEqual("machenike-l16", dev.Id);
        Assert.False(dev.MachineTrusted);
    }

    // ---- 七彩虹 橘宝 R16 Pro（2026-12-12 采集包 adopt-R16-Pro-20261212-114304）----

    private static JsonObject R16ProIdent() => new()
    {
        ["system_vendor"] = "COLORFIRE",
        ["system_product"] = "R16 Pro",
        ["system_version"] = "Type1Version",
        ["system_family"] = "R16 Pro",
        ["board_vendor"] = "COLORFIRE",
        ["board_product"] = "R16 Pro",
        ["bios_vendor"] = "American Megatrends Inc.",
        ["bios_version"] = "DP118",
        ["acpi_pnp0c14"] = new JsonArray("0x1", "CBWMI", "LGWMI"),
        ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
    };

    [Fact]
    public void 橘宝R16Pro落到自己的档案_三区键盘与写权限()
    {
        // 采集包里的 identity 原样：厂商 COLORFIRE、型号名与板号 R16 Pro、BIOS DP118（AMI）、
        // 原厂注册表项目号 NL5。读侧布局与 G16 Pro 逐项一致；写侧 0x0300 写 0/1/2 读回全一致、
        // 0x0100 写 0/2 档后 status@20 读回一致 ⇒ 这台是标定过的，不是借参考机的信用。
        var dev = DeviceResolver.Resolve(R16ProIdent(), null, null);

        Assert.Equal("colorfire-r16-pro", dev.Id);
        Assert.Equal("七彩虹 橘宝 R16 Pro", dev.Name);   // 型号名与档案名重复的部分不再括注
        Assert.True(dev.Verified);
        Assert.True(dev.CalibratedForMachine);
        Assert.True(dev.MachineTrusted);
        Assert.True(dev.WritesAllowed);
        Assert.True(dev.BacklightWritable);              // 三区彩色键盘，0x0100 照发
        Assert.Equal(3, dev.KbZones);
        Assert.Equal(2, dev.Ec.Fans);
        Assert.False(dev.SysChannelAllowed);             // 两风扇 ⇒ 0x0207 一条都不发
        // 观察里原厂写到地址 7/8（尾灯 / Logo 位），但没人肉眼确认过 ⇒ 不声明，
        // 界面也就不会画两个可能不存在的灯。
        Assert.Empty(dev.ExtraLightAddrs);
        // 用户确认原厂控制台三档显卡齐全 ⇒ 三张卡都摆（与 G16 Pro 同口径）
        Assert.Equal([1, 2, 3], dev.Caps()["gfx_modes"]!.AsArray()
                                      .Select(x => x!.GetValue<int>()).ToArray());
        Assert.True(dev.Caps()["gfx_switch"]!.GetValue<bool>());
    }

    [Fact]
    public void 橘宝R16Pro不声明第三路_不声明独立灯珠_不按SKU猜风扇()
    {
        var ec = DeviceResolver.AllProfiles.First(p => p.Id == "colorfire-r16-pro").Raw["ec"]!.AsObject();

        Assert.Null(ec["cmd"]!["sys_info"]);
        Assert.Null(ec["cmd"]!["gpu_info"]);
        Assert.Null(ec["kb_extra_lights"]);
        Assert.Null(ec["fans_by_sku"]);
        // AMD 平台：不搬 Intel DPTF 的按档 PL1；power 节只放 AMD 自己的白名单
        var power = DeviceResolver.AllProfiles.First(p => p.Id == "colorfire-r16-pro").Raw["power"]!.AsObject();
        Assert.Null(power["dptf_pl1_by_mode"]);
        Assert.Null(power["firmware_pl"]);
        Assert.NotNull(power["amd_ppt"]);
        var amdPpt = power["amd_ppt"]!.AsArray();
        Assert.Equal(2, amdPpt.Count);
        Assert.Equal("dp118-ec-v1", amdPpt[0]!["protocol"]!.GetValue<string>());
        Assert.Equal("dp113-ec-v1", amdPpt[1]!["protocol"]!.GetValue<string>());
        // DP113 变体写了逐档复位采集的固件默认值：狂暴 95/95/108、游戏 55/65/102、办公 45/45/45
        var dp113 = amdPpt[1]!["ppt_by_mode"]!;
        Assert.Equal(95, dp113["beast"]!["spl_w"]!.GetValue<int>());
        Assert.Equal(102, dp113["game"]!["fppt_w"]!.GetValue<int>());
        Assert.Equal(45, dp113["office"]!["sppt_w"]!.GetValue<int>());
        Assert.Equal(55, power["amd_ppt_by_mode"]!["game"]!["spl_w"]!.GetValue<int>());
    }

    [Fact]
    public void 原厂注册表键没了_橘宝R16Pro仍靠型号名认出来()
    {
        var ident = R16ProIdent();
        ident.Remove("vendor_registry");

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("colorfire-r16-pro", dev.Id);
        Assert.True(dev.MachineTrusted);
    }

    [Fact]
    public void 别家厂商叫R16Pro不许认成橘宝()
    {
        // `R16 Pro` 这种型号名别家也可能用；只认「COLORFIRE / 七彩虹 + R16 Pro」这一档。
        var ident = new JsonObject
        {
            ["system_vendor"] = "ASUS",
            ["system_product"] = "R16 Pro",
            ["board_product"] = "R16 Pro",
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

        Assert.Equal("quanta-gmwmi-generic", DeviceResolver.Resolve(ident, null, null).Id);
    }

    [Fact]
    public void 蓝天版的R16Pro不许认成橘宝()
    {
        // 同一个型号名，5060 / 5070 是蓝天（Clevo）模具：EC 不是广达这套，
        // 既没有 RW_GMWMI，原厂注册表也没有 NL5 ⇒ 落到 unsupported，一个字节都不发。
        var ident = new JsonObject
        {
            ["system_vendor"] = "COLORFIRE",
            ["system_product"] = "R16 Pro",
            ["board_product"] = "R16 Pro",
            ["bios_vendor"] = "INSYDE",
            ["bios_version"] = "1.07.05",
            ["vendor_registry"] = new JsonObject { ["CLEVO"] = true },
        };

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.NotEqual("colorfire-r16-pro", dev.Id);
        Assert.False(dev.MachineTrusted);
        Assert.False(dev.SysChannelAllowed);
    }

    // ---- 七彩虹 隐星 G15 24（2026-12-12 / 2026-12-13 两份采集包）----
    // 与 2026-12-10 那台 G15 的型号名、板号、BIOS、显卡、SKU 都不同，但作者口径是
    // 「G15 24 就是 G15」：一台机器、一份档案，能力表逐项相同 ⇒ 并进 colorful-g15。
    // 2026-12-13 那份包里 0x0205 写 100% 转速没动，只作排查线索（见档案 notes），不据此分家。

    private static JsonObject G1524Ident() => new()
    {
        ["system_vendor"] = "COLORFUL",
        ["system_product"] = "G15 24",
        ["system_version"] = "Type1Version",
        ["system_family"] = "G15 24",
        ["board_vendor"] = "COLORFUL",
        ["board_product"] = "G15 24",
        ["bios_vendor"] = "COLORFUL",
        ["bios_version"] = "DQ131",
        ["acpi_pnp0c14"] = new JsonArray("0x1", "CBWMI", "DSarDev", "TestDev"),
        ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
    };

    [Fact]
    public void 隐星G15_24落进G15档案_同样不接管背光()
    {
        // 采集包 identity 原样：厂商 COLORFUL、型号名与板号 G15 24、BIOS DQ131、注册表 NL5。
        // 写侧：0x0300 写 0/1/2 读回全一致；背光那条写下去 EC 8 秒不返回、之后 status 读不到
        // （与 2026-12-10 那台 G15 同一现象）⇒ 命令表里没有 0x0100，键盘能力整块不声明。
        var dev = DeviceResolver.Resolve(G1524Ident(), null, null);

        Assert.Equal("colorful-g15", dev.Id);
        Assert.Equal("七彩虹 隐星 G15（G15 24）", dev.Name);   // 括注本机型号，看得出是哪台
        Assert.True(dev.Verified);
        Assert.True(dev.CalibratedForMachine);
        Assert.True(dev.MachineTrusted);
        Assert.True(dev.WritesAllowed);
        Assert.False(dev.BacklightWritable);             // 0x0100 不在命令表里
        Assert.Equal(0, dev.KbZones);
        Assert.False(dev.Caps()["keyboard_rgb"]!.GetValue<bool>());
        Assert.Equal(2, dev.Ec.Fans);
        Assert.False(dev.SysChannelAllowed);
        // 键盘能力按用户确认的 G15 同口径：背光只有键盘、只能调亮度（无分区、无独立灯珠）
        Assert.Empty(dev.ExtraLightAddrs);
        // 用户确认原厂控制台三档显卡齐全
        Assert.Equal([1, 2, 3], dev.Caps()["gfx_modes"]!.AsArray()
                                      .Select(x => x!.GetValue<int>()).ToArray());
    }

    [Fact]
    public void G15档案不声明会把EC卡住的那两条命令()
    {
        var ec = DeviceResolver.AllProfiles.First(p => p.Id == "colorful-g15").Raw["ec"]!.AsObject();

        Assert.Null(ec["cmd"]!["backlight"]);
        Assert.Null(ec["cmd"]!["sys_info"]);
        Assert.Null(ec["cmd"]!["gpu_info"]);
        Assert.Null(ec["kb_trunk_addr"]);
        Assert.Null(ec["backlight_mode"]);
    }

    [Fact]
    public void 别家厂商叫G15_24不许认成隐星()
    {
        var ident = G1524Ident();
        ident["system_vendor"] = "ASUS";
        ident.Remove("vendor_registry");

        Assert.Equal("quanta-gmwmi-generic", DeviceResolver.Resolve(ident, null, null).Id);
    }

    // ---- 七彩虹 隐星 G16（2026-12-12 采集包 adopt-G16-20261212-211733）----

    private static JsonObject G16Ident() => new()
    {
        ["system_vendor"] = "COLORFUL",
        ["system_product"] = "G16",
        ["system_version"] = "Type1Version",
        ["system_family"] = "G16",
        ["board_vendor"] = "COLORFUL",
        ["board_product"] = "G16",
        ["bios_vendor"] = "AMI",
        ["bios_version"] = "DP121",
        ["acpi_pnp0c14"] = new JsonArray("0x1", "CBWMI", "DSarDev", "TestDev"),
        ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
    };

    [Fact]
    public void 隐星G16按显卡定路数_50系三风扇读第三路()
    {
        // 采集包 identity 原样：厂商 COLORFUL、型号名与板号 G16、BIOS DP121、注册表 NL5。
        // 读侧布局与 G16 Pro 逐项一致；写侧 0x0300 写 0/1/2 读回全一致、0x0100 写 0/2 档后
        // status@20 读回一致。同型号两代显卡风扇数不同（50 系三风扇 / 40 系两风扇），
        // 而 SMBIOS 与 SKU 完全一样 ⇒ 路数按显卡世代判，档案默认写两风扇。
        var dev = DeviceResolver.Resolve(G16Ident(), null, null);

        Assert.Equal("colorful-g16", dev.Id);
        Assert.Equal("七彩虹 隐星 G16", dev.Name);
        Assert.True(dev.Verified);
        Assert.True(dev.CalibratedForMachine);
        Assert.True(dev.MachineTrusted);
        Assert.True(dev.WritesAllowed);
        Assert.True(dev.BacklightWritable);
        Assert.Equal(3, dev.KbZones);
        // 还没问显卡：默认两风扇，第三路一条都不发
        Assert.Equal(2, dev.Ec.Fans);
        Assert.False(dev.SysChannelAllowed);

        // 50 系 ⇒ 三风扇，第三路放行
        Assert.Equal(3, dev.Ec.ApplyGpu("NVIDIA GeForce RTX 5060 Laptop GPU"));
        Assert.Equal("gpu", dev.Ec.FansSource);
        Assert.Equal(3, dev.Caps()["fan_count"]!.GetValue<int>());
        Assert.True(dev.SysChannelAllowed);
        Assert.True(SysReadPolicy.ShouldRead(
            dev.MachineTrusted, dev.SysChannelAllowed,
            dev.Ec.SysSub >= 0, dev.Ec.SysLayout.Count > 0));
        // 观察里写到地址 7/8，但作者按「与 G16 Pro 一致」处理 ⇒ 不摆独立灯珠
        Assert.Empty(dev.ExtraLightAddrs);
        Assert.Equal([1, 2, 3], dev.Caps()["gfx_modes"]!.AsArray()
                                      .Select(x => x!.GetValue<int>()).ToArray());
    }

    [Fact]
    public void 隐星G16的40系是两风扇_不碰第三路()
    {
        // 40 系那台是双风扇：显卡规则把它钉在 2，0x0207 一条都不发。
        var dev = DeviceResolver.Resolve(G16Ident(), null, null);

        Assert.Null(dev.Ec.ApplyGpu("NVIDIA GeForce RTX 4060 Laptop GPU"));
        Assert.Equal(2, dev.Ec.Fans);
        Assert.False(dev.SysChannelAllowed);
    }

    [Fact]
    public void 取不到显卡名时保持两风扇_不碰第三路()
    {
        // NVML 没起来 / 机器没独显：判不出世代就按安全值走，宁可少画一路 SYS。
        var dev = DeviceResolver.Resolve(G16Ident(), null, null);

        Assert.Null(dev.Ec.ApplyGpu(""));
        Assert.Null(dev.Ec.ApplyGpu(null));
        Assert.Equal(2, dev.Ec.Fans);
        Assert.False(dev.SysChannelAllowed);
    }

    [Fact]
    public void G16不按SKU认路数_SKU与两风扇的G16Pro相同()
    {
        // 这台 SKU 也是 0x38（56），与 G16 Pro 一模一样：一旦把 0x38 写进 fans_by_sku，
        // 两风扇的 G16 Pro 就会被按 SKU 认成三风扇、多画一路恒 0 的 SYS。
        var ec = DeviceResolver.AllProfiles.First(p => p.Id == "colorful-g16").Raw["ec"]!.AsObject();

        Assert.Null(ec["fans_by_sku"]);
        Assert.NotNull(ec["fans_by_gpu"]);      // 路数只走显卡世代这一条
        Assert.Null(DeviceResolver.ProfileBySku(0x38));
    }

    [Fact]
    public void G16与G16Pro互不串档()
    {
        var g16 = DeviceResolver.Resolve(G16Ident(), null, null);
        Assert.Equal("colorful-g16", g16.Id);
        Assert.Equal(2, g16.Ec.Fans);           // 未问显卡前的安全值

        var g16pro = DeviceResolver.Resolve(new JsonObject
        {
            ["system_vendor"] = "COLORFUL",
            ["system_product"] = "G16 Pro",
            ["board_product"] = "NLXB",
            ["vendor_registry"] = new JsonObject { ["NL5"] = true },
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        }, null, null);

        Assert.Equal("quanta-nl5", g16pro.Id);
        Assert.Equal(2, g16pro.Ec.Fans);
        Assert.False(g16pro.SysChannelAllowed);
        // 家族档案没有显卡规则 ⇒ 5070 Ti 也升不到三风扇
        Assert.Null(g16pro.Ec.ApplyGpu("NVIDIA GeForce RTX 5070 Ti Laptop GPU"));
    }

    [Fact]
    public void 别家厂商叫G16不许认成隐星()
    {
        var ident = G16Ident();
        ident["system_vendor"] = "ASUS";
        ident.Remove("vendor_registry");

        Assert.Equal("quanta-gmwmi-generic", DeviceResolver.Resolve(ident, null, null).Id);
    }

    // ---- 神舟 QNLXS（2026-12-19 issue #15 采集包 adopt-QNLXS-20261219-193142）----

    private static JsonObject QnxsIdent() => new()
    {
        ["system_vendor"] = "Hasee Computer",
        ["system_product"] = "QNLXS",
        ["system_version"] = "Type1Version",
        ["system_family"] = "Type1Family",
        ["board_vendor"] = "Type2Manufacturer",
        ["board_product"] = "Type2ProjectName",
        ["bios_vendor"] = "AMI",
        ["bios_version"] = "SQ111",
        ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
    };

    [Fact]
    public void 神舟QNLXS落到自己的档案_按G16P给风扇与温度偏移()
    {
        // 采集包 identity 原样：厂商 Hasee Computer、型号名 QNLXS、板号被 OEM 填成
        // Type2ProjectName、BIOS SQ111、原厂注册表项目号 NL5。
        // 家族档案的 calibrated_for 只认 G16 / QNLYS ⇒ 过去这台 MachineTrusted 为假、
        // EC 一个字节都不发。专属档案必须按型号名认领并放行。
        var dev = DeviceResolver.Resolve(QnxsIdent(), null, null);

        Assert.Equal("hasee-qnlxs", dev.Id);
        Assert.Contains("QNLXS", dev.Name);
        Assert.True(dev.Verified);
        Assert.True(dev.CalibratedForMachine);
        Assert.True(dev.MachineTrusted);          // 型号名在 calibrated_for ⇒ EC 准入开着
        Assert.True(dev.WritesAllowed);           // 0x0300 写 0/1/2 读回全一致
        Assert.Equal(2, dev.Ec.Fans);
        Assert.False(dev.SysChannelAllowed);      // 两风扇 ⇒ 不读 0x0207、UFA3 只写 255

        // 温度偏移与风扇归属按 G16 Pro（用户 2026-12-20 指定；采集那 16 帧没证据）
        var layout = dev.Raw["ec"]!["layout"]!.AsObject();
        Assert.Equal(4, layout["cpu_temp"]![0]!.GetValue<int>());
        Assert.Equal(8, layout["gpu_temp"]![0]!.GetValue<int>());
        Assert.Equal(12, layout["fan1_rpm"]![0]!.GetValue<int>());
        Assert.Equal(16, layout["fan2_rpm"]![0]!.GetValue<int>());
        Assert.True(dev.Caps()["fan_manual"]!.GetValue<bool>());
        Assert.True(dev.Caps()["fan_curve"]!.GetValue<bool>());
        Assert.Equal(["office", "game", "beast"], dev.Caps()["perf_modes"]!.AsArray()
                                                        .Select(x => x!.GetValue<string>()).ToArray());
    }

    [Fact]
    public void QNLXS不接管会卡EC的背光_显卡三档按G16Pro给()
    {
        // 采集包 write_test.log：19:30:41 第一条 0x0100 写 8 秒不返回，之后四条读全超时；
        // 19:30:32 最后一次 0x0300 写还是 ok ⇒ 0x0100 把 EC 卡住了（与 G15 同一现象）。
        // 显卡三档按用户 2026-12-20 指定照 G16 Pro：写 GFXT 重启才生效，
        // 0x0203 读到 2 但核显独显都在是「上次开机档」的表现，不代表没有 MUX。
        var dev = DeviceResolver.Resolve(QnxsIdent(), null, null);

        Assert.False(dev.BacklightWritable);             // 0x0100 一条都不发
        Assert.Equal(0, dev.KbZones);
        Assert.False(dev.Caps()["keyboard_rgb"]!.GetValue<bool>());
        Assert.Empty(dev.ExtraLightAddrs);               // 没证据有 Logo / 尾灯
        Assert.True(dev.Caps()["gfx_switch"]!.GetValue<bool>());
        Assert.Equal([1, 2, 3], dev.Caps()["gfx_modes"]!.AsArray()
                                     .Select(x => x!.GetValue<int>()).ToArray());

        var ec = dev.Raw["ec"]!.AsObject();
        Assert.Null(ec["cmd"]!["backlight"]);
        Assert.NotNull(ec["cmd"]!["gfx"]);
        Assert.Null(ec["cmd"]!["sys_info"]);
        Assert.Null(ec["cmd"]!["gpu_info"]);
        Assert.Null(ec["fans_by_sku"]);
    }

    [Fact]
    public void 原厂注册表键没了_QNLXS仍靠型号名认出来()
    {
        // 原厂控制中心卸载后注册表键随时会被清掉：只剩 SMBIOS 也要认得出。
        var ident = QnxsIdent();
        ident.Remove("vendor_registry");

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.Equal("hasee-qnlxs", dev.Id);
        Assert.True(dev.MachineTrusted);
    }

    [Fact]
    public void 别家厂商叫QNLXS不许认成神舟()
    {
        // QNLXS 只是这块板的型号名（SMBIOS 里谁都能填），证据只覆盖神舟这一档。
        var ident = QnxsIdent();
        ident["system_vendor"] = "ASUS";

        var dev = DeviceResolver.Resolve(ident, null, null);

        Assert.NotEqual("hasee-qnlxs", dev.Id);
        Assert.False(dev.MachineTrusted);
    }

    [Fact]
    public void QNLXS档案说明不残留无手动风扇的旧结论()
    {
        // 12-19 那次按 a0=269 判过「无手动风扇」，12-20 撤销了：
        // 采集根本没测风扇写，a0 只是原厂界面门槛（G15 24 同值却照 G16 Pro 开放）。
        // 档案 notes 里只能把它写成排查线索，不能留成当前结论。
        var raw = DeviceResolver.AllProfiles.First(p => p.Id == "hasee-qnlxs").Raw;
        var text = string.Join("\n", raw["notes"]!.AsArray().Select(n => n!.GetValue<string>()));

        Assert.True(raw["caps"]!["fan_manual"]!.GetValue<bool>());
        Assert.NotNull(raw["ec"]!["cmd"]!["fan"]);
        Assert.NotNull(raw["ec"]!["cmd"]!["omcc"]);
        Assert.Contains("排查线索", text);
        Assert.DoesNotContain("固件不提供用户自定义风扇", text);
    }
}
