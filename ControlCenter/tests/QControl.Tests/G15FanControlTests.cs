using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 隐星 G15 与 G15 24 —— **一台机器、一份档案**（作者口径：G15 24 就是 G15）。
///
/// <para>
/// 这两台（型号名差一个 24，板号 / BIOS / 显卡 / SKU 都不同）共用 `colorful-g15`，
/// 靠 `calibrated_for` 的型号名区分显示。这里钉住四件事：
/// ① 两台都落这一份，名字能分出是哪台；② 风扇按 G16 Pro 给 —— 两路、手动与曲线都开；
/// ③ 双风扇、**不读不写 SYS**；④ 认领边界不串到别家厂商。
/// </para>
/// <para>
/// ⚠️ 2026-12-13 的 G15 24 采集包里 `0x0205` 写过 100% 与 40% 两档、14 个样本转速没动，
/// 原厂整场也没发过这条，`0x0201` 的 a0 只报 269（G15 那台是 512）。作者判定这不足以
/// 把两台当成两种机器，仍按 G16 Pro 给风扇 —— 那份数据只作排查线索（档案 notes 里写着），
/// 所以这里**不许**把风扇写命令摘掉，也不许按 a0 开关界面。
/// </para>
/// </summary>
public class G15FanControlTests
{
    private static JsonObject Profile(string id)
        => DeviceResolver.AllProfiles.First(p => p.Id == id).Raw;

    private static JsonObject G15Ident() => new()
    {
        ["system_vendor"] = "COLORFUL",
        ["system_product"] = "G15",
        ["system_version"] = "Type1Version",
        ["system_family"] = "G15",
        ["board_vendor"] = "COLORFUL",
        ["board_product"] = "G15",
        ["bios_vendor"] = "AMI",
        ["bios_version"] = "DP141",
        ["acpi_pnp0c14"] = new JsonArray("0x1", "CBWMI", "DSarDev", "TestDev"),
        ["vendor_registry"] = new JsonObject { ["NL5"] = true },
        ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
    };

    /// <summary>采集包 identity 原文（adopt-G15-24-20261213-214540 的 identity 段）。</summary>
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
    public void 两台G15落同一份档案_名字能分出是哪台()
    {
        var g15 = DeviceResolver.Resolve(G15Ident(), null, null);
        var g1524 = DeviceResolver.Resolve(G1524Ident(), null, null);

        Assert.Equal("colorful-g15", g15.Id);
        Assert.Equal("colorful-g15", g1524.Id);
        Assert.Equal("七彩虹 隐星 G15", g15.Name);              // 型号名与档案名重复，不括注
        Assert.Equal("七彩虹 隐星 G15（G15 24）", g1524.Name);  // 括注本机型号，看得出是哪台
        Assert.True(g15.MachineTrusted);
        Assert.True(g1524.MachineTrusted);                      // calibrated_for 认 G15 24
    }

    [Fact]
    public void 两台都给手动风扇与软件曲线()
    {
        // 作者口径：G15 24 就是 G15，一台机器一份档案，都给手动风扇 + 软件曲线。
        var ec = Profile("colorful-g15")["ec"]!.AsObject();

        Assert.NotNull(ec["cmd"]!["fan"]);        // 0x0205 手动转速
        Assert.NotNull(ec["cmd"]!["omcc"]);       // 0x0206 接管标志
        Assert.NotNull(ec["fan_slots"]);
        foreach (var ident in new[] { G15Ident(), G1524Ident() })
        {
            var caps = DeviceResolver.Resolve(ident, null, null).Caps();
            Assert.True(caps["fan_manual"]!.GetValue<bool>());
            Assert.True(caps["fan_curve"]!.GetValue<bool>());
            Assert.True(caps["writes"]!.GetValue<bool>());
            Assert.Equal(2, caps["fan_count"]!.GetValue<int>());
        }
    }

    [Fact]
    public void 两台G15都是双风扇_第三路一个字节都不碰()
    {
        // 「不读写 SYS」落在两处：命令表里没有 0x0207（读），SysChannelAllowed 恒假（读与 UFA3 写）。
        // 注意判据要拿**解析出来**的 Device：`new Device(raw)` 没有机器身份 ⇒ MachineTrusted 假，
        // SysChannelAllowed 会无条件为假，那样的断言等于没测。
        var ec = Profile("colorful-g15")["ec"]!.AsObject();
        foreach (var ident in new[] { G15Ident(), G1524Ident() })
        {
            var dev = DeviceResolver.Resolve(ident, null, null);
            Assert.True(dev.MachineTrusted);            // 前提：本机可信，否则下面那条断言是白测的

            Assert.Equal(2, dev.Ec.Fans);
            Assert.Null(ec["cmd"]!["gpu_info"]);
            Assert.Null(ec["cmd"]!["sys_info"]);
            Assert.Null(ec["sys_layout"]);
            Assert.Null(ec["fans_by_sku"]);             // 不按 SKU 升三风扇
            Assert.Equal(-1, dev.Ec.SysSub);
            Assert.Empty(dev.Ec.SysLayout);
            Assert.False(dev.SysChannelAllowed);        // ⇒ 不发 0x0207、UFA3 恒 255
        }
    }

    [Fact]
    public void G15的风扇与G16Pro同一套口径()
    {
        // 口径：以 G16 Pro 为标准，其它机型在它上面加减功能。差别只允许在键盘背光。
        static Device P(string id) => new(DeviceResolver.AllProfiles.First(p => p.Id == id).Raw);

        var g15 = P("colorful-g15");
        var g16p = P("quanta-nl5");

        Assert.Equal(g16p.Ec.Fans, g15.Ec.Fans);
        Assert.Equal(g16p.Ec.Sub("fan"), g15.Ec.Sub("fan"));
        Assert.Equal(g16p.Ec.Sub("omcc"), g15.Ec.Sub("omcc"));
        Assert.Equal(g16p.Ec.FanSlots, g15.Ec.FanSlots);
        Assert.Equal(g16p.Ec.Layout["fan1_rpm"], g15.Ec.Layout["fan1_rpm"]);
        Assert.Equal(g16p.Ec.Layout["fan2_rpm"], g15.Ec.Layout["fan2_rpm"]);
        Assert.Equal(12, g15.Ec.Layout["fan1_rpm"].Offset);   // fan1 ← CPU
        Assert.Equal(16, g15.Ec.Layout["fan2_rpm"].Offset);   // fan2 ← GPU
        Assert.Null(Profile("colorful-g15")["ec"]!["cmd"]!["backlight"]);   // 唯一少掉的那块
        Assert.Null(Profile("colorful-g15")["ec"]!["cmd"]!["sys_info"]);
    }

    [Fact]
    public void 别家厂商叫G15_24不许认成隐星()
    {
        var ident = G1524Ident();
        ident["system_vendor"] = "ASUS";
        ident.Remove("vendor_registry");

        Assert.NotEqual("colorful-g15", DeviceResolver.Resolve(ident, null, null).Id);
    }
}
