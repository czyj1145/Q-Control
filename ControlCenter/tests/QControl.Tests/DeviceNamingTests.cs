using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 未适配机型的显示名：把本机实测身份拼进去（2026-11-28 用户要求）。
///
/// 为什么要有：老广达/贴牌机落到通用档案后，界面只说「未适配的广达机型（通用）」，
/// 用户报障时说不清自己是哪台。名字取 SMBIOS/BIOS 里最接近模具事实的字段，
/// **一个都没有就保留原名** —— 宁可显示「通用」，也不编一个名字。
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
    public void 已标定的NL5不显示SMBIOS名()
    {
        // 标定档案的名字是结论，不该被营销名盖掉。
        var ident = new JsonObject
        {
            ["system_vendor"] = "COLORFUL",
            ["system_product"] = "G16 Pro",
            ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        };
        var dev = DeviceResolver.Resolve(ident);
        Assert.Equal("quanta-nl5", dev.Id);
        Assert.Equal("广达 NL5", dev.Name);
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
