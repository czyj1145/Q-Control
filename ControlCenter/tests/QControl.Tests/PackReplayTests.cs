using System.Globalization;
using System.Text.Json.Nodes;
using QControl.Core.Data;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 「采集包离线回放」：把包当输入重跑导入与引导推断，再和包里记的结论逐项比对。
///
/// 这一段是 CI 里**不依赖真机 / 原厂控制中心**的回归口：夹具包带一段真实形态的写帧序列，
/// 推断逻辑（APMD 映射、分区裁剪、风扇槽位、显卡读数备注）只要漂移，回放就会报差异。
/// 钉死的几条：
///   · 自洽的包必须判一致（否则这个入口在 CI 里天天红，没人会看）；
///   · 包里的 findings 被改坏 / 缺失 / 多出时，差异必须指到具体 step 与字段；
///   · 只有导入部分的包（没观察原厂）只做导入、摘要写明跳过；
///   · 不是采集包 / 观察段结构坏了要清晰失败（<see cref="ReplayVerdict.Invalid"/> + 说清哪一项）。
/// </summary>
public class PackReplayTests
{
    // ---------------------------------------------------------------- 正常路径

    [Fact]
    public void 一致的完整采集包回放通过()
    {
        var (pack, _, findings) = ReplayPacks.Build();

        var r = PackReplay.Replay(pack);

        Assert.Equal(ReplayVerdict.Consistent, r.Verdict);
        Assert.True(r.Consistent);
        Assert.Null(r.Error);
        Assert.Empty(r.Differences);
        Assert.True(r.GuideReplayed);

        Assert.Contains(r.Summary, s => s.StartsWith("导入", StringComparison.Ordinal) && s.Contains("通过"));
        Assert.Contains(r.Summary, s => s.Contains("档案 id") && s.Contains(ReplayPacks.Id));
        Assert.Contains(r.Summary, s => s.Contains("9 条写命令") && s.Contains("4 个引导标记"));
        Assert.Contains(r.Summary, s => s.Contains("observation.gfx_probe") && s.Contains("mode=2"));
        Assert.Contains(r.Summary, s => s.Contains("presets_overrides.backlight"));
        Assert.Contains(r.Summary, s => s.Contains($"重算 {findings.Count} 项") && s.Contains("逐项一致"));

        // 重算出来的结论本身也要是"确认到了东西"：三档 APMD、两区键盘、风扇槽位、显卡默认开
        var byStep = findings.OfType<JsonObject>().ToDictionary(f => f["step"]!.GetValue<string>());
        Assert.Equal(6, byStep.Count);        // 4 个引导步骤 + 风扇 + 显卡
        Assert.Equal("APMD 2", byStep["perf_office"]["value"]!.GetValue<string>());
        Assert.Equal("APMD 1", byStep["perf_game"]["value"]!.GetValue<string>());
        Assert.Equal("APMD 0", byStep["perf_beast"]["value"]!.GetValue<string>());
        Assert.Equal("分区地址 4/5", byStep["keyboard"]["value"]!.GetValue<string>());
        Assert.Equal("槽位 a/d0（档案表仍按 d0/a/d2，没写到的按 255 处理）",
                     byStep["fan"]["value"]!.GetValue<string>());
        Assert.Contains("值 2", byStep["gfx"]["value"]!.GetValue<string>());
    }

    [Fact]
    public void 把包里的findings改坏后逐项报差异()
    {
        var (pack, obs, _) = ReplayPacks.Build();
        var recorded = obs["guide"]!.AsArray();
        recorded[0]!["value"] = "APMD 9";           // 值被改
        recorded.RemoveAt(2);                        // perf_beast 整条丢失
        recorded.Add(new JsonObject { ["step"] = "bogus", ["value"] = "x" });   // 多出一条

        var r = PackReplay.Replay(pack);

        Assert.Equal(ReplayVerdict.Mismatch, r.Verdict);
        Assert.False(r.Consistent);
        Assert.Null(r.Error);
        Assert.True(r.GuideReplayed);
        Assert.Contains(r.Differences, d => d.Contains("step=perf_office.value")
                                            && d.Contains("APMD 9") && d.Contains("APMD 2"));
        Assert.Contains(r.Differences, d => d.Contains("缺少结论 step=perf_beast"));
        Assert.Contains(r.Differences, d => d.Contains("多出结论 step=bogus"));
        Assert.Contains(r.Summary, s => s.Contains("与包内记录不同"));
    }

    [Fact]
    public void 包内guide结构怪异时逐条说明而不是崩掉()
    {
        var (pack, obs, _) = ReplayPacks.Build();
        var recorded = obs["guide"]!.AsArray();
        recorded.Add(recorded[0]!.DeepClone());      // 重复 step
        recorded.Add("不是对象");
        recorded.Add(new JsonObject { ["title"] = "没有 step" });

        var r = PackReplay.Replay(pack);

        Assert.Equal(ReplayVerdict.Mismatch, r.Verdict);
        Assert.Contains(r.Differences, d => d.Contains("重复的 step=perf_office"));
        Assert.Contains(r.Differences, d => d.Contains("不是 JSON 对象"));
        Assert.Contains(r.Differences, d => d.Contains("没有 step"));
    }

    // ---------------------------------------------------------------- 只做导入 / 跳过推断

    [Fact]
    public void 只有导入部分的包回放通过并说明跳过了推断()
    {
        var (pack, _, _) = ReplayPacks.Build(withObservation: false);

        var r = PackReplay.Replay(pack);

        Assert.Equal(ReplayVerdict.Consistent, r.Verdict);
        Assert.Empty(r.Differences);
        Assert.False(r.GuideReplayed);
        Assert.Contains(r.Summary, s => s.Contains("跳过") && s.Contains("没有 observation"));
    }

    [Fact]
    public void observation里没有guide时跳过推断()
    {
        var (pack, _, _) = ReplayPacks.Build(withGuide: false);

        var r = PackReplay.Replay(pack);

        Assert.True(r.Consistent);
        Assert.False(r.GuideReplayed);
        Assert.Contains(r.Summary, s => s.Contains("跳过") && s.Contains("没有 guide findings"));
    }

    [Fact]
    public void observation只有摘要时也说清跳过的是哪一种()
    {
        // 有的包里只留了 profile_draft.adopt.observation（写命令摘要、不含 marks / guide）
        var (pack, _, _) = ReplayPacks.Build(withObservation: false);
        pack["profile_draft"]!["adopt"]!.AsObject()["observation"] =
            new JsonObject { ["write_cmds"] = new JsonArray(), ["conclusion"] = new JsonObject() };

        var r = PackReplay.Replay(pack);

        Assert.True(r.Consistent);
        Assert.False(r.GuideReplayed);
        Assert.Contains(r.Summary, s => s.Contains("只有摘要") && s.Contains("没有 marks / guide"));
    }

    // ---------------------------------------------------------------- 导入对不上

    [Fact]
    public void 导入有阻塞项时算不一致并列出阻塞项()
    {
        var (pack, _, _) = ReplayPacks.Build(withObservation: false);
        pack["profile_draft"]!["match"] = new JsonObject
        {
            ["any"] = new JsonArray(new JsonObject { ["vendor_registry"] = new JsonArray("^ZZ9$") }),
        };

        var r = PackReplay.Replay(pack);

        Assert.Equal(ReplayVerdict.Mismatch, r.Verdict);
        Assert.False(r.Consistent);
        Assert.Null(r.Error);
        Assert.Contains(r.Differences, d => d.StartsWith("导入阻塞项") && d.Contains("match 自检"));
        Assert.Contains(r.Summary, s => s.Contains("有 1 项阻塞"));
        Assert.Contains(r.Summary, s => s.Contains("导入没有产出档案"));
    }

    // ---------------------------------------------------------------- 显卡证据

    [Fact]
    public void 显卡证据只有顶层gfx_probe时也能重建()
    {
        var (pack, obs, _) = ReplayPacks.Build();
        obs.Remove("gfx_probe");                     // 顶层那份还在

        var r = PackReplay.Replay(pack);

        Assert.True(r.Consistent);
        Assert.Contains(r.Summary, s => s.Contains("顶层 gfx_probe") && s.Contains("mode=2"));
    }

    [Fact]
    public void 包里没有显卡证据时按null处理并写进摘要()
    {
        // Build 算 findings 时也没给显卡读数 ⇒ 两边都是 null，结论一致
        var (pack, _, _) = ReplayPacks.Build(includeGfxProbe: false);

        var r = PackReplay.Replay(pack);

        Assert.True(r.Consistent);
        Assert.Contains(r.Summary, s => s.Contains("gfx_probe") && s.Contains("按 null 处理"));
    }

    [Fact]
    public void 显卡证据与包内结论对不上时要报差异()
    {
        // 包里记的是「没有读数」那一版结论，却带着 mode=2 的 gfx_probe：重算会多一段读数备注
        var (pack, _, _) = ReplayPacks.Build(includeGfxProbe: false);
        pack["gfx_probe"] = ReplayPacks.GfxProbe();

        var r = PackReplay.Replay(pack);

        Assert.Equal(ReplayVerdict.Mismatch, r.Verdict);
        Assert.Contains(r.Differences, d => d.Contains("step=gfx.value") && d.Contains("独显直连"));
    }

    // ---------------------------------------------------------------- 已确认的键盘分区表

    [Fact]
    public void 已确认分区表能从草案重建且裁剪结论一致()
    {
        // 原厂换色时把 logo 灯 / 灯条地址 7 也写了；采集当时配置里已确认的分区是 5/4/3，
        // 7 被裁掉（本机 NL5 的真实形态）。回放按草案里的 presets_overrides.backlight
        // 重建同一张表 ⇒ 裁出来的结论与当时逐字一致。
        var (writes, marks) = ReplayPacks.Scenario();
        writes.Add(ReplayPacks.Write(0x0100, "2027-01-01 09:00:27.000", (4, 7), (8, 0), (9, 0), (10, 255), (11, 0x12)));

        var (pack, _, findings) = ReplayPacks.Build(writes: writes, marks: marks, knownZones: [5, 4, 3]);
        var kb = findings.OfType<JsonObject>().Single(f => f["step"]!.GetValue<string>() == "keyboard");
        // 采集当时的结论：只认配置里已确认的 3/4/5，跟着变色的 7 按灯珠处理（原始地址留在括号里）
        Assert.Contains("分区地址 3/4/5（这次点到 4/5/7；7 跟着变色", kb["value"]!.GetValue<string>());

        var r = PackReplay.Replay(pack);

        Assert.True(r.Consistent);
        Assert.Contains(r.Summary, s => s.Contains("presets_overrides.backlight 重建（5/4/3）"));
    }

    [Fact]
    public void 包里缺已确认分区表时按null回放且不一致要如实报()
    {
        var (writes, marks) = ReplayPacks.Scenario();
        writes.Add(ReplayPacks.Write(0x0100, "2027-01-01 09:00:27.000", (4, 7), (8, 0), (9, 0), (10, 255), (11, 0x12)));

        // applyGuide:false ⇒ 草案里没有 presets_overrides，包内也重建不出那张已确认分区表
        var (pack, _, _) = ReplayPacks.Build(writes: writes, marks: marks, knownZones: [5, 4, 3], applyGuide: false);

        var r = PackReplay.Replay(pack);

        Assert.Equal(ReplayVerdict.Mismatch, r.Verdict);
        Assert.Contains(r.Summary, s => s.Contains("按 null 处理"));
        Assert.Contains(r.Differences, d => d.Contains("step=keyboard.value"));
    }

    // ---------------------------------------------------------------- 不是能回放的包

    [Fact]
    public void 不是采集包时清晰失败()
    {
        var devices = EmbeddedData.ReadObject("devices/quanta-nl5.json");

        var r = PackReplay.Replay(devices);

        Assert.Equal(ReplayVerdict.Invalid, r.Verdict);
        Assert.False(r.Consistent);
        Assert.NotNull(r.Error);
        Assert.Contains(PackImport.SchemaId, r.Error);
        Assert.Contains(r.Differences, d => d.StartsWith("导入失败", StringComparison.Ordinal));
        Assert.Contains(r.Summary, s => s.Contains("导入") && s.Contains("失败"));
        Assert.False(r.GuideReplayed);
    }

    [Fact]
    public void 结构怪异的包不抛异常且判为无效()
    {
        var (pack1, _, _) = ReplayPacks.Build(withObservation: false);
        pack1["identity"] = new JsonArray(1, 2, 3);   // 身份给成了数组
        var r1 = PackReplay.Replay(pack1);
        Assert.Equal(ReplayVerdict.Invalid, r1.Verdict);
        Assert.Contains("identity", r1.Error);

        // 该是对象的地方给了数组：导入内部炸了也要被兜住（PackImport.Import 的 catch），
        // 回放这边不许把异常漏给调用方
        var (pack2, _, _) = ReplayPacks.Build(withObservation: false);
        pack2["app"] = new JsonArray(1);
        var r2 = PackReplay.Replay(pack2);
        Assert.Equal(ReplayVerdict.Invalid, r2.Verdict);
        Assert.Contains("解析采集包失败", r2.Error);
    }

    [Fact]
    public void 观察段结构坏了判为无效并说清是哪一项()
    {
        (string Label, Action<JsonObject> BreakIt, string Expected)[] cases =
        [
            ("起点不是时间", o => o["started"] = "2027/01/01 09:00:00", "started"),
            ("写帧不是对象", o => o["write_cmds"]!.AsArray()[0] = "x", "write_cmds[0]：不是 JSON 对象"),
            ("写帧 gwf 不是十六进制", o => o["write_cmds"]!.AsArray()[0]!["gwf0"] = "xyz", "gwf0 / gwf1 不是十六进制"),
            ("写帧 raw 不是字节", o => o["write_cmds"]!.AsArray()[0]!["raw"] = "ZZ 01", "raw 不是空格分隔的十六进制字节"),
            ("写帧 t 不是时间", o => o["write_cmds"]!.AsArray()[0]!["t"] = "09:00", "t 不是 yyyy-MM-dd HH:mm:ss.fff"),
            ("没有 marks", o => o.Remove("marks"), "没有 marks"),
            ("标记不是对象", o => o["marks"]!.AsArray()[0] = 5, "marks[0]：不是 JSON 对象"),
            ("标记没有 step", o => o["marks"]!.AsArray()[0]!["step"] = "", "marks[0]：没有 step"),
            ("标记 at 不是时间", o => o["marks"]!.AsArray()[0]!["at"] = "nope", "marks[0]：at 不是 yyyy-MM-dd HH:mm:ss.fff"),
        ];

        foreach (var (label, breakIt, expected) in cases)
        {
            var (pack, obs, _) = ReplayPacks.Build();
            breakIt(obs);            // Build 返回的 obs 与 pack["observation"] 是同一个节点

            var r = PackReplay.Replay(pack);

            Assert.True(r.Verdict == ReplayVerdict.Invalid, $"{label}：{r.Verdict}");
            Assert.False(r.Consistent, label);
            Assert.NotNull(r.Error);
            Assert.Contains(expected, r.Error);
            Assert.Contains(r.Differences, d => d.Contains(expected));
            Assert.Contains(r.Summary, s => s.Contains("无法进行"));
            Assert.False(r.GuideReplayed, label);
        }
    }

    [Fact]
    public void 写帧的十六进制可以不带0x前缀()
    {
        var (pack, obs, _) = ReplayPacks.Build();
        var cmd = obs["write_cmds"]!.AsArray()[0]!;
        cmd["gwf0"] = "FB00";
        cmd["gwf1"] = "0203";

        var r = PackReplay.Replay(pack);

        Assert.True(r.Consistent);
    }
}

/// <summary>
/// 回放用例与夹具（<c>tests/fixtures/replay-pack.json</c>）共用的**合成采集包**构造器。
///
/// 形状对着 <c>MachineAdopt.Collect</c> 的真实产物来：identity / profile_draft / samples /
/// write_test / gfx_probe / observation（write_cmds + marks + guide + guide_evidence）。
/// 机型是虚构的（项目号 NL9），避开内置档案（quanta-nl5）—— 否则导入会先命中"同名拒绝"。
/// </summary>
internal static class ReplayPacks
{
    public const string Id = "quanta-nl9";
    public const string StartText = "2027-01-01 09:00:00.000";

    public static DateTimeOffset At(string text)
        => DateTimeOffset.ParseExact(text, PackReplay.StampFormat, CultureInfo.InvariantCulture,
                                     DateTimeStyles.AssumeLocal);

    public static string Stamp(DateTimeOffset at)
        => at.ToString(PackReplay.StampFormat, CultureInfo.InvariantCulture);

    private static JsonObject Identity() => new()
    {
        ["system_vendor"] = "QCONTROL",
        ["system_product"] = "Replay G16",
        ["board_vendor"] = "QCONTROL",
        ["board_product"] = "Replay G16",
        ["vendor_registry"] = new JsonObject { ["NL9"] = true },
    };

    private static JsonObject Candidates()
        => new() { ["NL9"] = new JsonObject { ["sub"] = new JsonArray("ControlCenter") } };

    /// <summary>与 <c>GfxProbe.Read</c> 同形：读到 2（独显直连），系统里看不到核显。</summary>
    public static JsonObject GfxProbe() => new()
    {
        ["ok"] = true,
        ["mode"] = 2,
        ["stable"] = true,
        ["igpu"] = false,
        ["has_dgpu"] = true,
        ["verdict"] = "读到 2 = 独显直连，且系统里看不到核显 ⇒ 与固件行为一致",
    };

    /// <summary>造一条写帧：gwf0 恒 0xFB00，payload 按 (偏移, 字节) 落进 32 字节报文。</summary>
    public static ObservedWrite Write(ushort gwf1, string at, params (int Off, byte Val)[] fields)
    {
        var raw = new byte[32];
        raw[1] = 0xFB;
        raw[2] = (byte)(gwf1 & 0xFF);
        raw[3] = (byte)(gwf1 >> 8);
        foreach (var (off, val) in fields) raw[off] = val;
        return new ObservedWrite(0xFB00, gwf1, raw, At(at));
    }

    /// <summary>与 <c>MachineObserve</c> 写进包里的 write_cmds 项逐字段同形。</summary>
    public static JsonObject Cmd(ObservedWrite w) => new()
    {
        ["t"] = Stamp(w.At),
        ["last"] = Stamp(w.At),
        ["gwf0"] = $"0x{w.Gwf0:X4}",
        ["gwf1"] = $"0x{w.Gwf1:X4}",
        ["raw"] = string.Join(" ", w.Raw.Select(b => b.ToString("X2"))),
        ["seen"] = 1,
    };

    public static JsonObject Mark(GuideMark m) => new()
    {
        ["step"] = m.Step,
        ["at"] = Stamp(m.At),
        ["skipped"] = m.Skipped,
    };

    /// <summary>
    /// 一段完整的原厂写帧：显卡模式 / 曲线标志位 / 两档风扇 / 三档 APMD / 两个键盘分区，
    /// 外加四个引导标记（办公 → 游戏 → 狂暴 → 键盘）。
    /// </summary>
    public static (List<ObservedWrite> Writes, List<GuideMark> Marks) Scenario()
    {
        var writes = new List<ObservedWrite>
        {
            Write(0x0203, "2027-01-01 09:00:03.500", (4, 2)),                                       // 显卡模式 → 2
            Write(0x0206, "2027-01-01 09:00:04.100", (4, 1)),                                       // OMCC 曲线标志位
            Write(0x0205, "2027-01-01 09:00:04.600", (4, 60), (8, 60), (12, 0xFF)),                 // UFA：d0=60 / a=60 / d2=不用
            Write(0x0300, "2027-01-01 09:00:06.200", (4, 2)),                                       // 办公 APMD = 2
            Write(0x0300, "2027-01-01 09:00:13.100", (4, 1)),                                       // 游戏 APMD = 1
            Write(0x0300, "2027-01-01 09:00:20.400", (4, 0)),                                       // 狂暴 APMD = 0
            Write(0x0100, "2027-01-01 09:00:26.100", (4, 4), (8, 0), (9, 255), (10, 0), (11, 0x12)), // 分区 4：纯绿，档位 2
            Write(0x0100, "2027-01-01 09:00:26.350", (4, 5), (8, 0), (9, 0), (10, 255), (11, 0x12)), // 分区 5：纯红，档位 2
            Write(0x0205, "2027-01-01 09:00:31.000", (4, 40), (8, 40), (12, 0xFF)),                 // 再一条中间转速（原厂自动曲线）
        };
        var marks = new List<GuideMark>
        {
            new("perf_office", At("2027-01-01 09:00:09.000")),
            new("perf_game", At("2027-01-01 09:00:16.000")),
            new("perf_beast", At("2027-01-01 09:00:23.000")),
            new("keyboard", At("2027-01-01 09:00:29.000")),
        };
        return (writes, marks);
    }

    private static JsonArray Samples()
    {
        var arr = new JsonArray();
        int[] cpu = [52, 55, 58];
        for (var i = 0; i < cpu.Length; i++)
            arr.Add(new JsonObject
            {
                ["cpu_power"] = null,
                ["cpu_temp"] = null,
                ["gpu_temp"] = null,
                ["frames"] = new JsonObject
                {
                    ["status"] = new JsonArray(cpu[i], 45 + i, 3200 + i * 25, 3100 + i * 18, 2, 0, 0),
                    ["read_perf"] = new JsonArray(2, 0, 0, 0, 0, 0, 0),
                },
            });
        return arr;
    }

    /// <summary>
    /// 拼一份与当前逻辑自洽的采集包（findings 由当前 <see cref="AdoptGuide.Analyze"/> 现算）。
    /// </summary>
    /// <param name="withObservation">false = 只做导入部分的包（没观察原厂）。</param>
    /// <param name="withGuide">false = 观察了但没走引导（observation 里没有 guide）。</param>
    /// <param name="includeGfxProbe">false = 包里没有 gfx_probe（回放按 null 处理）。</param>
    /// <param name="applyGuide">false = 不把引导结论并进草案（草案里没有 presets_overrides）。</param>
    /// <param name="knownZones">采集当时"已确认分区表"（传给 Analyze 的 knownZoneAddrs）。</param>
    public static (JsonObject Pack, JsonObject Observation, JsonArray Findings) Build(
        bool withObservation = true,
        bool withGuide = true,
        bool includeGfxProbe = true,
        bool applyGuide = true,
        IReadOnlyList<int>? knownZones = null,
        IReadOnlyList<ObservedWrite>? writes = null,
        IReadOnlyList<GuideMark>? marks = null)
    {
        var scenario = Scenario();
        var w = writes ?? scenario.Writes;
        var m = marks ?? scenario.Marks;
        var probe = includeGfxProbe ? GfxProbe() : null;
        // 与 GfxProbe.ToEvidence(GfxProbe()) 的结果一致
        var gfx = probe is null ? (GfxRead?)null : new GfxRead(2, true, true, false, true);

        var identity = Identity();
        var profile = DeviceProfileDraft.Build(
            identity, Candidates(), EmbeddedData.ReadObject("devices/quanta-gmwmi-generic.json"),
            EcLayoutAdvisor.Advise([]), "0.1.0-replay", samples: 3,
            refs: new JsonObject { ["cpu_power"] = false, ["cpu_temp"] = false, ["gpu_temp"] = false },
            selfCheck: []);
        profile["id"] = Id;
        profile["adopt"]!["created"] = "2027-01-01 09:00:40 +08:00";

        var obs = new JsonObject();
        var findings = new JsonArray();
        if (withObservation)
        {
            obs["started"] = StartText;
            obs["ended"] = "2027-01-01 09:00:35.000";
            obs["duration_s"] = 35.0;
            obs["peek_count"] = 6400;
            obs["fan_paused"] = false;
            obs["write_cmds"] = new JsonArray(w.Select(x => (JsonNode?)Cmd(x)).ToArray());
            obs["marks"] = new JsonArray(m.Select(x => (JsonNode?)Mark(x)).ToArray());

            // 与 MachineAdopt 同序：先 OemObservation.Apply（不分段归纳，写 observation.conclusion /
            // summary 与 profile_draft.adopt.observation），再 AdoptGuide.Apply（有标签的结论覆盖）。
            OemObservation.Apply(profile, obs, w);

            if (withGuide)
            {
                var guide = AdoptGuide.Analyze(w, m, At(StartText), gfx, knownZones);
                obs["guide"] = guide.Findings.DeepClone();
                obs["guide_evidence"] = guide.Evidence.DeepClone();
                if (probe is not null) obs["gfx_probe"] = probe.DeepClone();
                if (applyGuide) AdoptGuide.Apply(profile, guide);
                findings = (JsonArray)guide.Findings.DeepClone();
            }
        }

        var pack = new JsonObject
        {
            ["schema"] = PackImport.SchemaId,
            ["schema_version"] = 1,
            ["created"] = "2027-01-01 09:00:40 +08:00",
            ["app"] = new JsonObject { ["version"] = "0.1.0-replay" },
            ["identity"] = identity,
            ["vendor_candidates"] = Candidates(),
            ["samples"] = Samples(),
            ["write_test"] = new JsonObject
            {
                ["mode"] = "readonly",
                ["admin"] = false,
                ["skip"] = "回放夹具：只读采集，没有向 EC 写任何东西。",
                ["log"] = new JsonObject { ["kept"] = 0, ["dropped"] = 0, ["ok"] = 0, ["denied"] = 0, ["error"] = 0 },
            },
            ["hardware_answers"] = new JsonObject(),
        };
        if (probe is not null) pack["gfx_probe"] = probe.DeepClone();
        if (withObservation) pack["observation"] = obs;
        pack["profile_draft"] = profile;
        return (pack, obs, findings);
    }
}
