using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 隐星 G15（`colorful-g15`）与「键盘背光不接管」这条边界的回归测试。
///
/// 现场（2026-12-10）：那台键盘只有一条白光灯带、三档亮度，而它借用家族档案时被判成
/// 三区彩色，后台启动恢复照着「游戏」档的档案发了 `addr 6 / 灯效 6 / 粉色` 的 `0x0100`。
/// 那条命令 8 秒不返回，此后全部 EC 收发（含关机）超时，只能拔电 30 秒复位 —— 两次同一症状。
/// 所以这里钉住四件事：
/// <list type="number">
/// <item>这台机器认到自己的档案，不再借 NL5 家族的三区能力；</item>
/// <item>档案里写了 `backlight_mode: none` ⇒ <see cref="Device.BacklightWritable"/> 为假；</item>
/// <item>别的档案（不写这个键）行为一个字都不变；</item>
/// <item>一键采集的草案不许把这条路重新打开（草案是从 generic 抄 ec 段的）。</item>
/// </list>
/// </summary>
public class G15BacklightTests
{
    /// <summary>
    /// 采集包里那份身份原文（adopt-G15-20261210-143204 的 identity 段）。
    ///
    /// 用它而不是自己拼几条：SMBIOS 被 OEM 填成 `Type1Version` / 家族名与型号名同值，
    /// 这些"看起来没用"的字段恰恰是真实输入 —— 自己拼容易把判据写得比现实干净。
    /// </summary>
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
        ["vendor_registry"] = new JsonObject
        {
            ["LeiShen 16"] = false, ["NL5"] = true, ["NLXB"] = false, ["NLY"] = false,
            ["NLZD"] = false, ["NLZE"] = false, ["猎刃16"] = false, ["雷神 猎刃"] = false,
        },
        ["wmi_classes"] = new JsonObject { ["RW_GMWMI"] = true },
    };

    [Fact]
    public void G15认到自己的档案_不借家族的三区键盘()
    {
        var dev = DeviceResolver.Resolve(G15Ident());

        Assert.Equal("colorful-g15", dev.Id);
        Assert.Contains("G15", dev.Name);                // 名字里必须看得出是这台
        Assert.Equal(0, dev.KbZones);                    // 没有分区
        Assert.False(dev.BacklightBrightnessOnly);       // 也不是"只有亮度"—— 是不接管
        Assert.False(dev.BacklightWritable);             // 0x0100 不在命令表里
        // 2026-12-10 用户确认「除背光外与 G16 Pro 一致」⇒ 按已验证机型处理
        Assert.True(dev.Verified);
        Assert.True(dev.CalibratedForMachine);
        Assert.True(dev.MachineTrusted);
        Assert.True(dev.WritesAllowed);
        Assert.False(dev.SysChannelAllowed);             // 两风扇 ⇒ 0x0207 一条都不发
    }

    [Fact]
    public void G15档案不声明会把EC卡住的那两条命令()
    {
        var raw = DeviceResolver.AllProfiles.First(p => p.Id == "colorful-g15").Raw;
        var ec = raw["ec"]!.AsObject();

        // 0x0100（背光，会让它 EC 卡死）与 0x0207（SYS 第三路，对不认它的固件同样会卡）
        // 都不许出现在命令表里 —— 没有子命令号，任何调用点连发都发不出去。
        Assert.Null(ec["cmd"]!["backlight"]);
        Assert.Null(ec["cmd"]!["sys_info"]);
        Assert.Null(ec["cmd"]!["gpu_info"]);
        // 也不需要一个额外的"不接管"状态键：命令表本身就是声明。
        Assert.Null(ec["backlight_mode"]);
        // 除背光外与 G16 Pro 同一套：性能 / 风扇 / 显卡 / 屏幕高刷都在，温转速偏移同表。
        foreach (var name in new[] { "status", "sku", "read_perf", "gfx", "fan", "perf", "omcc", "hsre" })
            Assert.NotNull(ec["cmd"]![name]);
        Assert.True(ec["layout_verified"]!.GetValue<bool>());
        Assert.NotNull(ec["layout"]!["cpu_temp"]);
        Assert.Null(ec["fans_by_sku"]);                    // SKU 58 不在 0x33/0x34/0x35 表里
    }

    [Fact]
    public void G15时序与G16Pro逐键相同()
    {
        // 口径：以 G16 Pro（quanta-nl5）为标准，其它机型在它上面加减功能。
        // 时序不是"这台机器自己长出来的差异"，除非本机实测推翻，否则一律照抄。
        static JsonObject Ec(string id)
            => DeviceResolver.AllProfiles.First(p => p.Id == id).Raw["ec"]!.AsObject();

        var g15 = Ec("colorful-g15");
        var g16p = Ec("quanta-nl5");

        foreach (var key in new[] { "min_gap", "read_gap", "burst_gap" })
            Assert.Equal(g16p[key]!.GetValue<double>(), g15[key]!.GetValue<double>());

        Assert.Equal(
            g16p["echo_verified"]!.AsArray().Select(n => n!.GetValue<string>()),
            g15["echo_verified"]!.AsArray().Select(n => n!.GetValue<string>()));

        // 差别只允许出现在键盘那一块：键与地址都取自 G16 Pro 的那套，G15 少掉背光。
        Assert.Null(g15["kb_trunk_addr"]);
        Assert.Null(g15["cmd"]!["backlight"]);
    }

    [Fact]
    public void G15能力表与G16Pro同口径_只少背光()
    {
        // 用真正解析出来的那份 Device（不是强制预览那条）看能力表：
        // `--device` 预览会把写入口强制关掉，界面上的 caps 会被清空，看不出真值。
        var dev = DeviceResolver.Resolve(G15Ident());
        var caps = dev.Caps();

        Assert.True(caps["writes"]!.GetValue<bool>());
        Assert.Equal(3, caps["perf_modes"]!.AsArray().Count);      // 办公 / 游戏 / 狂暴
        Assert.Equal(3, caps["gfx_modes"]!.AsArray().Count);       // 混合 / 独显 / 集显
        Assert.True(caps["fan_manual"]!.GetValue<bool>());
        Assert.True(caps["fan_curve"]!.GetValue<bool>());
        Assert.Equal(2, caps["fan_count"]!.GetValue<int>());
        Assert.False(caps["keyboard_rgb"]!.GetValue<bool>());      // 唯一少掉的那块
        Assert.Equal(0, caps["kb_zones"]!.GetValue<int>());
    }

    [Fact]
    public void 不写backlight_mode的档案仍然允许写背光()
    {
        // 默认值是"允许"—— 这条不能改：别的机型（NL5 / 猎刃16 / ZERO）都靠它。
        // 例外是「命令表里压根没有 0x0100」的机型：
        //  · colorful-g15（含 G15 24）：2026-12-10 / 12-12 两次采集都写 0x0100 卡死 EC；
        //  · hasee-qnlxs：2026-12-19 issue #15 采集包同一现象（写下去 8 秒不回、之后读全超时）。
        // 它们不是靠状态键关掉背光，而是没有那条命令 —— 新采到同类机器时把 id 加进这里。
        foreach (var p in DeviceResolver.AllProfiles.Where(p => p.Id is not ("colorful-g15" or "hasee-qnlxs")))
            Assert.True(new Device(p.Raw).BacklightWritable, p.Id + " 不该被这条新开关波及");
    }

    [Fact]
    public void 采集草案不许把不接管的背光重新打开()
    {
        var draft = Draft(backlightWritable: false, brightnessOnly: false);

        // 摘掉命令号，而不是写一个"不接管"的状态键：任何调用点拿不到 0x0100 就发不出去。
        Assert.Null(draft["ec"]!["cmd"]!["backlight"]);
        Assert.Null(draft["ec"]!["backlight_mode"]);
        Assert.Null(draft["ec"]!["kb_trunk_addr"]);       // 整条地址是 NL5 标定的，别再借
        Assert.Equal(0, draft["caps"]!["kb_zones"]!.GetValue<int>());
        Assert.False(draft["caps"]!["keyboard_rgb"]!.GetValue<bool>());
        Assert.Contains(draft["notes"]!.AsArray(),
            n => n!.GetValue<string>().Contains("不接管"));
        // 草案自己也必须表达成"不可写"，否则导入后界面又摆出背光页。
        Assert.False(new Device(draft).BacklightWritable);
    }

    [Fact]
    public void 采集草案对只有亮度的机器保留无分区结论()
    {
        var draft = Draft(backlightWritable: true, brightnessOnly: true);

        Assert.Equal("brightness", draft["ec"]!["backlight_mode"]!.GetValue<string>());
        Assert.Equal(0, draft["caps"]!["kb_zones"]!.GetValue<int>());
        Assert.False(draft["caps"]!["keyboard_rgb"]!.GetValue<bool>());
    }

    [Fact]
    public void 采集草案对普通机器照抄generic的背光能力()
    {
        var draft = Draft(backlightWritable: true, brightnessOnly: false);

        Assert.Null(draft["ec"]!["backlight_mode"]);      // 不写键 = 允许（老行为不变）
        Assert.Equal("0x0100", draft["ec"]!["cmd"]!["backlight"]!.GetValue<string>());
        Assert.Equal(3, draft["caps"]!["kb_zones"]!.GetValue<int>());
        Assert.True(new Device(draft).BacklightWritable);
    }

    private static JsonObject Draft(bool backlightWritable, bool brightnessOnly)
        => DeviceProfileDraft.Build(
            new JsonObject { ["system_vendor"] = "COLORFUL", ["system_product"] = "G15" },
            new JsonObject(),
            QControl.Core.Data.EmbeddedData.ReadObject("devices/quanta-gmwmi-generic.json"),
            EcLayoutAdvisor.Advise([]),
            "0.1.0", samples: 0,
            refs: new JsonObject(),
            selfCheck: [],
            declaredFans: 2,
            backlightWritable: backlightWritable,
            keyboardBrightnessOnly: brightnessOnly);
}
