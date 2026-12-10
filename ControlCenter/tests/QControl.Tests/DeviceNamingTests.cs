using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 显示名里的「本机是谁」：
///   · 未适配机型 —— 名字整个来自身份（「MECHREVO GM6PQ（未适配）」）；
///   · 已验证且型号名确认过 —— 档案名后面括注本机型号（「广达 NL5（G16 Pro）」）；
///   · 只靠模具码家族式命中 —— **什么都不加**，名字没确认过。
///
/// 为什么要有：贴牌机落到通用档案后界面只说「未适配的广达机型（通用）」，
/// 用户报障时说不清自己是哪台；而同一份 NL5 档案又被好几家牌子认领。
/// 名字取 SMBIOS/BIOS 里最接近事实的字段，**一个都没有就保留原名** ——
/// 宁可显示「通用」，也不编一个名字。
/// </summary>
public class DeviceNamingTests
{
    private const string GenericName = "未适配的广达机型（通用）";

    private static JsonObject Ident(string vendor, string product, string board, string bios = "")
        => new()
        {
            ["system_vendor"] = vendor,
            ["system_product"] = product,
            ["board_product"] = board,
            ["bios_version"] = bios,
            ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
        };

    [Fact]
    public void 板号优先且品牌前置()
    {
        // 板号比 SystemProductName 更接近模具事实：后者常被 OEM 整批填成营销名。
        var ident = Ident("MECHREVO", "G16 Pro", "GM6PQ");
        Assert.Equal("MECHREVO GM6PQ（未适配）", DeviceNaming.Compose(GenericName, ident));
    }

    [Fact]
    public void 板号是占位符时回落到型号()
    {
        var ident = Ident("神舟", "战神 T8 Pro", "To be filled by O.E.M.");
        Assert.Equal("神舟 战神 T8 Pro（未适配）", DeviceNaming.Compose(GenericName, ident));
    }

    [Fact]
    public void 一个身份都没有就保留档案原名()
    {
        var ident = new JsonObject
        {
            ["system_vendor"] = "To be filled by O.E.M.",
            ["system_product"] = "Default string",
            ["board_product"] = "",
            ["bios_version"] = "1.05",
        };
        Assert.Equal(GenericName, DeviceNaming.Compose(GenericName, ident));
    }

    [Fact]
    public void 只有BIOS里有型号码时拿它兜底()
    {
        var ident = new JsonObject
        {
            ["system_vendor"] = "Hasee",
            ["system_product"] = "Default string",
            ["board_product"] = "Default string",
            ["bios_version"] = "GM6PQ V1.07",
        };
        Assert.Equal("Hasee GM6PQ（未适配）", DeviceNaming.Compose(GenericName, ident));
    }

    [Fact]
    public void 品牌已在型号串里就不重复()
    {
        // OEM 常把品牌也写进型号名：不能再拼一次成「COLORFUL COLORFUL G16 Pro」。
        var ident = Ident("COLORFUL", "COLORFUL G16 Pro", "");
        Assert.Equal("COLORFUL G16 Pro（未适配）", DeviceNaming.Compose(GenericName, ident));
    }

    // ---------------------------------------------------------------- 接到 Resolve 上

    [Fact]
    public void 未适配机型的名字来自本次身份且不污染档案缓存()
    {
        var a = DeviceResolver.Resolve(Ident("MECHREVO", "G16 Pro", "GM6PQ"));
        Assert.Equal("quanta-gmwmi-generic", a.Id);
        Assert.Equal("MECHREVO GM6PQ（未适配）", a.Name);

        var b = DeviceResolver.Resolve(Ident("Hasee", "战神 T8", "GM7MG"));
        Assert.Equal("Hasee GM7MG（未适配）", b.Name);

        // ⚠️ 关键：AllProfiles 是共享缓存。上两次解析若直接改了 Raw，这里会拿到别人的名字。
        var c = DeviceResolver.Resolve(new JsonObject { ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true } });
        Assert.Equal(GenericName, c.Name);
    }

    [Fact]
    public void 已标定且型号名确认的机器_名字后面挂本机型号()
    {
        // 同一份档案被多个牌子的同模具机型认领（七彩虹 隐星 G16 Pro / 神舟 战神 T10 Pro
        // 都落 quanta-nl5），顶栏与报告里得能看出是哪台。主体仍是档案名（标定结论）。
        // `隐星` 是七彩虹这条产品线的系列名，SMBIOS 里没有 ⇒ 档案用 display_names 补前缀。
        var ident = new JsonObject
        {
            ["system_vendor"] = "COLORFUL",
            ["system_product"] = "G16 Pro",
            ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        };
        var dev = DeviceResolver.Resolve(ident);
        Assert.Equal("quanta-nl5", dev.Id);
        Assert.Equal("广达 NL5（隐星G16 Pro）", dev.Name);
    }

    [Fact]
    public void 档案声明的展示名按正则命中_写坏就照原样显示()
    {
        var ident = new JsonObject { ["system_product"] = "G16 Pro" };

        Assert.Equal("广达 NL5（隐星G16 Pro）",
            DeviceNaming.WithMachine("广达 NL5", ident, new JsonObject { ["^G16\\s*Pro$"] = "隐星G16 Pro" }));

        // 正则写坏（手改档案的常见事故）：跳过这条、照原样显示，不能让显示名崩掉。
        Assert.Equal("广达 NL5（G16 Pro）",
            DeviceNaming.WithMachine("广达 NL5", ident, new JsonObject { ["^G16\\s*Pro$["] = "隐星G16 Pro" }));

        // 表里没有这条型号（例如神舟那台的 QNLYS Series）：照原样，不猜商品名。
        Assert.Equal("广达 NL5（QNLYS Series）",
            DeviceNaming.WithMachine("广达 NL5", new JsonObject { ["system_product"] = "QNLYS Series" },
                                     new JsonObject { ["^X99$"] = "别家" }));
    }

    [Fact]
    public void 型号名确认过的神舟战神_挂的是SMBIOS里的系列名()
    {
        // 战神 T10 Pro 的 SMBIOS 只报系列名 `QNLYS Series`：界面照实写它，
        // 不去猜商品名（猜错比不写更糟）。
        var ident = new JsonObject
        {
            ["system_vendor"] = "Hasee Computer",
            ["system_product"] = "QNLYS Series",
            ["board_product"] = "QNLYS Series",
            ["bios_version"] = "SP261",
            ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        };

        var dev = DeviceResolver.Resolve(ident);

        Assert.Equal("quanta-nl5", dev.Id);
        Assert.Equal("广达 NL5（QNLYS Series）", dev.Name);
        Assert.True(dev.MachineTrusted);
    }

    [Fact]
    public void 家族式命中但型号名没确认_不许挂型号()
    {
        // 只靠注册表 NL5 落进家族档案、型号名不在 calibrated_for 里的机器 ——
        // 名字不能变成「广达 NL5（G17）」，更不能被认成 G16 Pro（那是另一台的标定）。
        // ⚠️ 隐星 G15 以前是这条的样本，2026-12-10 起它有自己的档案（colorful-g15），
        //    所以这里换成一个没有专属档案的同模具型号。
        var ident = new JsonObject
        {
            ["system_vendor"] = "COLORFUL",
            ["system_product"] = "G17",
            ["board_product"] = "NL5",
            ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        };

        var dev = DeviceResolver.Resolve(ident);

        Assert.Equal("quanta-nl5", dev.Id);
        Assert.Equal("广达 NL5", dev.Name);
        Assert.False(dev.CalibratedForMachine);
    }

    [Fact]
    public void 型号名与档案名重复就不拼()
    {
        // 档案名里本来就写着型号（「雷神 猎刃16（NL5 · 带 Logo 灯）」）就整串不拼；
        // 「雷神 ZERO」对上型号 ZERO 也算同一名字（包含即算，带空格也按同一个名字算），
        // 不制造「雷神 ZERO（ZERO）」这种噪音。
        static string ProfileName(string id)
            => DeviceResolver.AllProfiles.First(p => p.Id == id).Raw["name"]!.GetValue<string>();

        var zero = new JsonObject
        {
            ["system_vendor"] = "THUNDEROBOT",
            ["system_product"] = "ZERO",
            ["board_product"] = "NLZD",
        };
        Assert.Equal(ProfileName("thunderobot-zero"), DeviceResolver.Resolve(zero).Name);

        var leiren = new JsonObject
        {
            ["system_vendor"] = "THUNDEROBOT",
            ["system_product"] = "猎刃 16",
            ["board_product"] = "NLZE",
        };
        Assert.Equal(ProfileName("thunderobot-leiren16"), DeviceResolver.Resolve(leiren).Name);
    }

    [Fact]
    public void 完全不认识的机型也说出自己是谁()
    {
        // 连 RW_GMWMI 都没有：落 unsupported，后缀换成「未识别」。
        var ident = new JsonObject
        {
            ["system_vendor"] = "LENOVO",
            ["system_product"] = "Legion Y9000P",
            ["board_product"] = "LNVNB161216",
        };
        var dev = DeviceResolver.Resolve(ident);
        Assert.Equal("unsupported", dev.Id);
        Assert.Equal("LENOVO LNVNB161216（未识别）", dev.Name);
    }
}
