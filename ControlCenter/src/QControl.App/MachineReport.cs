using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Hal.Sys;
using QControl.Hal.Wmi;

namespace QControl.App;

/// <summary>
/// 「机型适配报告」—— 让**别的广达模具用户**把自己的机器信息交给我们，好补一份机型档案。
///
/// 项目目前只有 `quanta-nl5`（隐星 G16 Pro）真机标定过，别的机型一律「只读兼容」：
/// 认得出是广达 RW_GMWMI 家族、能读，但一个字节都不写。要让它可用，必须有人提供
/// 那台机器的身份指纹 + EC 原始帧（见 docs/DEVICES.md「新增一个机型」），而用户不会去跑命令行探针
/// —— 这个类就是把探针要做的事搬进界面：点一下，出一份双格式报告。
///
/// 三条纪律：
///   · **只读**。不写 EC（帧只读档案声明 read_only 的子命令，0x0400 按铁律排除）、
///     不改配置、不动自启，连 model.json 都不碰；
///   · **不猜**。哪一段采不到就在 `self_check` 里写明原因，绝不用占位值凑满；
///   · **不给隐私**。序列号 / UUID / MAC / IP / 计算机名 / 文件名一律剔除
///     （见 <see cref="PrivateMarkers"/>）—— 适配只需要型号和 EC 帧，那些一个都用不上。
/// </summary>
internal static partial class MachineReport
{
    public const string SchemaId = "qcontrol/machine-report";
    public const int SchemaVersion = 2;

    /// <summary>整组丢弃的硬件分组：网络那组全是 MAC / IP，对适配没用。</summary>
    private static readonly string[] SkipGroups = ["net"];

    /// <summary>行名里带这些词的整行剔除（序列号类信息对适配无用，对隐私有害）。</summary>
    private static readonly string[] PrivateMarkers =
        ["序列号", "UUID", "处理器 ID", "计算机名", "料号", "标识", "安装日期"];

    // ================================================================ 采集

    /// <summary>
    /// 采一份完整报告。**慢**（注册表盲扫 + 几条 EC 往返 ≈ 1~2 s），调用方必须放后台线程。
    /// </summary>
    public static JsonObject Collect(AppState st, string version, Action<string>? stage = null)
    {
        stage ??= _ => { };
        var notes = new JsonArray();
        var dev = st.Current;

        // 各段**顺序执行**（原来是对象初始化器里一次求值，顺序一样但看不见进度）。
        // 为什么拆开：采集卡住时界面只显示"读机型信息…"，而这一段里还有注册表盲扫、
        // WMI 硬件查询、PawnIO 加载、EC 帧读取 —— 用户和作者都看不出卡在哪一段
        // （2026-12-09 现场：卡在第一段 580 秒，日志里一个字都没有）。
        // 现在每段都报给 stage（采集小窗与顶栏都念它），并在日志里留"开始/完成 + 耗时"。
        var report = new JsonObject
        {
            ["schema"] = SchemaId,
            ["schema_version"] = SchemaVersion,
            ["created"] = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
            ["app"] = null,
            ["identity"] = null,
            ["vendor_candidates"] = null,
            ["vendor_processes"] = null,
            ["device"] = null,
            ["ec"] = null,
            ["hardware"] = null,
            // 硬件实物问卷：EC 自报不出来、只能照机身答的几项（风扇 / 灯 / 键盘分区与调色 /
            // 原厂自定义风扇 / 性能档数）。
            // 引导小窗里当场填，收尾时由 MachineAdopt 写进来；没填就是空对象。
            ["hardware_answers"] = new JsonObject(),
            ["pawnio"] = null,
            ["amd_power"] = null,
            ["firmware_pl"] = null,
            ["self_check"] = notes,
        };

        void Step(string label, Action work)
        {
            stage(label);
            var sw = Stopwatch.StartNew();
            Console.WriteLine(Loc.T($"[adopt] 开始：{label}"));
            work();
            Console.WriteLine(Loc.T($"[adopt] 完成：{label}（{sw.ElapsedMilliseconds} ms）"));
        }

        Step("读应用信息…", () => report["app"] = AppBlock(st, version));
        Step("读机型身份…", () => report["identity"] = Identity(st, notes));
        Step("扫原厂注册表…", () => report["vendor_candidates"] = Candidates(notes));
        Step("枚举原厂进程…", () => report["vendor_processes"] = Processes(st));
        report["device"] = dev.View();
        Step("读 EC 帧…", () => report["ec"] = EcBlock(st, dev, notes));
        Step("读硬件信息…", () => report["hardware"] = HardwareBlock(st, notes));
        Step("读 PawnIO 通道…", () => report["pawnio"] = PawnioBlock(st, notes));
        Step("读 AMD 功耗数据…", () => report["amd_power"] = st.AmdPowerCaptureBlock(notes));
        Step("读固件功耗墙…", () => report["firmware_pl"] = FirmwarePlBlock(st));

        // 头部给一句"为什么你要看这份东西"，省得开发者再解释一遍
        report["how_to_use"] =
            "把这份文件（或 .txt 全文）发给作者：他会按 identity + vendor_candidates 补一份 "
            + "devices/*.json 的匹配规则，再按 ec.frames 标定 layout 偏移。"
            + "更省事的做法是点「一键采集」—— 它会多采一段帧，把结论和逐帧数据一起写进 "
            + "logs\\adopt-*.json，作者用 --import-pack 一条命令就能转成正式档案。";
        return report;
    }

    /// <summary>
    /// PawnIO 现状（ring0 读数通道到底通不通）。
    ///
    /// 为什么要单开一节：**PCH 温度、CPU 电压、PL1·PL2
    /// 只有这一条来源**。少了这一节，收到采集包的人只能从"功耗有数、PCH 没数"去反推
    /// 是驱动没装、没提权、不是 Intel，还是模块加载失败。
    /// 采不到也不许影响别的段：失败只留一条说明。
    /// </summary>
    /// <summary>
    /// 固件功耗墙的**来源对照**（2026-11-29，给未验证机型交采集包用）：
    /// `profile` = 机型档案里的作者实测值；`observed` = 本机开机时观测到的固件值。
    ///
    /// 注意这是**机器级的一对**，不是三档表 —— 实测（让原厂软件自己切三档读 0x610）证明
    /// 固件不按档写这个寄存器，每档限功率是 EC/VRM 压的。
    /// </summary>
    private static JsonObject FirmwarePlBlock(AppState st)
    {
        var o = new JsonObject
        {
            ["note"] = "机器级一对（PL1/PL2）。observed 只来自「本次开机第一次启动」读到的 MSR 0x610；"
                       + "profile 是机型档案里的作者实测值，优先。都没有就不要猜。",
        };

        if (st.FirmwarePl() is { } pl)
        {
            o["value"] = new JsonArray(pl.Pl1, pl.Pl2);
            o["source"] = st.FirmwarePlIsObserved() ? "observed" : "profile";
        }
        else
        {
            o["value"] = null;
            o["source"] = null;
        }

        if (st.ObservedFirmwarePlInfo() is { } obs)
            o["observed"] = new JsonObject
            {
                ["pl1"] = obs.Pl1,
                ["pl2"] = obs.Pl2,
                ["samples"] = obs.Samples,
                ["first_at"] = obs.At,
            };
        return o;
    }

    private static JsonObject PawnioBlock(AppState st, JsonArray notes)
    {
        try
        {
            var d = st.PawnioDiag();
            if (d["ok"]?.ToJsonString() != "true")
                notes.Add("PawnIO：" + (Str(d["detail"]) is { Length: > 0 } t ? t : "通道不可用"));
            return d;
        }
        catch (Exception e)
        {
            notes.Add("PawnIO 状态采集失败：" + e.Message);
            return new JsonObject();
        }
    }

    private static JsonObject AppBlock(AppState st, string version) => new()
    {
        ["version"] = version,
        ["runtime"] = $".NET {Environment.Version}",
        ["port"] = st.Port,
        ["os"] = Environment.OSVersion.VersionString,
        ["proc_arch"] = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
        ["env"] = st.Ec.EnvInfo(),          // admin / write_ok / hint（EC 写入为什么被拦）
    };

    private static JsonObject Identity(AppState st, JsonArray notes)
    {
        try
        {
            // deep: true ⇒ 连 root\WMI 有哪些兼容类也探一遍（未适配机型最需要这一条）
            return st.Identity(deep: true);
        }
        catch (Exception e)
        {
            notes.Add("身份采集失败：" + e.Message);
            return new JsonObject();
        }
    }

    /// <summary>盲扫出来的候选项目号 —— 新机型能不能认出来，全看这一段。</summary>
    private static JsonObject Candidates(JsonArray notes)
    {
        try
        {
            return MachineIdent.ScanVendorCandidates();
        }
        catch (Exception e)
        {
            notes.Add("候选项目号扫描失败：" + e.Message);
            return new JsonObject();
        }
    }

    /// <summary>
    /// 正在跑的原厂进程名（只有进程名，**没有路径** —— 路径里常带用户名）。
    /// 原厂控制中心还在的话，能拿它抓写命令做对照（docs/DEVICES.md 第三步 `caps` 标定）。
    /// </summary>
    private static JsonArray Processes(AppState st)
    {
        try
        {
            // 复用后端那份名单（VendorProcs），别在这里再维护一份"什么算原厂"
            return st.VendorState()["running"]?.DeepClone() as JsonArray ?? new JsonArray();
        }
        catch
        {
            return new JsonArray();
        }
    }

    /// <summary>
    /// EC 段：能不能连上 + 档案命令表 + 一组**只读**原始帧。
    ///
    /// 原始帧是标定 layout 的唯一依据（docs/DEVICES.md 第二步：空载/负载各跑一次，
    /// 看哪个偏移在动）。这里给的是**采集那一瞬间**的快照，所以文本版会提示
    /// "想标定温度/转速，请在空载和烤机时各导一次"。
    /// </summary>
    private static JsonObject EcBlock(AppState st, Device dev, JsonArray notes)
    {
        var ec = new JsonObject();
        try
        {
            var spec = st.Ec.Spec;
            ec["wmi_class"] = spec.Class;
            ec["read_group"] = $"0x{spec.ReadGroup:X4}";
            ec["write_group"] = $"0x{spec.WriteGroup:X4}";
            ec["layout_verified"] = spec.LayoutVerified;
            ec["fans"] = spec.Fans;
            // SKU：三风扇判定（0x33/0x34）的唯一依据，采集包里带上，
            // 事后再问用户"你这台是不是三风扇"就没意义了。读不到就不写这个键。
            if (st.Ec.ProbeSkuOnce() is { } sku) ec["sku"] = sku;
            // 固件能力等级（0x0201 的 a0，与 SKU 同一次读）：原厂拿它三段门控
            // （>=260 显示页 / >=262 新模式 / >=512 自定义风扇）。我们只记录，不当判据用 ——
            // 别的机型把 a0 当什么含义没人保证，但"这台自己说支持什么"比档案猜的可靠。
            if (st.Ec.FwIface is { } fw)
            {
                ec["fw_iface"] = fw;
                ec["fw_caps"] = FwIfaceCaps.From(fw).ToJson();
            }
            // 固件默认曲线编号（0x0205 的 a2：0=NLXB / 1=NLZD）：与 SKU、风扇路数互证的第三票。
            try
            {
                var fd = st.Ec.ReadFanDefaultCurve();
                ec["fan_default"] = new JsonObject { ["id"] = fd["id"]?.DeepClone() };
            }
            catch { /* 没声明这条命令 / EC 忙：缺这一项，别让整份报告失败 */ }
            ec["cmd"] = spec.View()["cmd"]?.DeepClone() ?? new JsonObject();

            var (ok, detail) = st.Ec.Transport.Available();
            ec["available"] = ok;
            if (!ok)
            {
                if (!string.IsNullOrEmpty(detail)) ec["error"] = detail;
                ec["frames"] = new JsonArray();
                notes.Add("连不上 EC（" + (detail ?? "原因未知") + "）：这份报告里没有 EC 原始帧，"
                          + "别的机型适配主要就卡在这一段。");
                return ec;
            }

            var frames = new JsonArray();
            // 0x0207 不在"通读"名单里（见 EcReadGuard）：它是有条件命令，
            // 只有档案自己声明三风扇的机器才发。这台不是 ⇒ 一条都不发，并在报告里说明。
            var allowSys = dev.SysChannelAllowed;
            foreach (var (name, sub) in ReadCommands(spec, allowSys))
            {
                try
                {
                    var one = st.Ec.Raw(new EcCommand((ushort)sub, EcDirection.Read));
                    one["name"] = name;
                    frames.Add(one);
                }
                catch (Exception e)
                {
                    notes.Add($"EC 读 0x{sub:X4}（{name}）失败：{e.Message}");
                }
            }
            ec["frames"] = frames;
            ec["sys_read"] = allowSys;

            if (frames.Count == 0)
                notes.Add("档案里没有可读的子命令（`ec.read_only` 为空），所以没有采到原始帧。");
            else if (!allowSys && spec.ReadOnly.Contains(EcReadGuard.ConditionalSys))
                notes.Add("没有读 0x0207（SYS 第三路 / VGAT）：这条命令原厂按 SKU 才发，"
                          + "对不认它的固件发一次就可能让整条 ACPI EC 事务链等超时"
                          + "（采集当场读不到数据、之后关机要长按电源键）。"
                          + "只有档案自己声明三风扇的机器才读它。");

            try
            {
                ec["status"] = st.Ec.ReadStatus();
            }
            catch (Exception e)
            {
                notes.Add("读 EC 状态快照失败：" + e.Message);
            }
        }
        catch (Exception e)
        {
            notes.Add("EC 段采集失败：" + e.Message);
        }
        return ec;
    }

    /// <summary>
    /// 只采**档案声明为只读**的子命令。两道硬排除：
    /// <list type="bullet">
    ///   <item>`0x0400`（EC 事件确认位，读侧只回常量）—— 连读都不读；</item>
    ///   <item>`0x0207`（SYS 第三路 / VGAT）—— 有条件命令，只有 <paramref name="allowSysChannel"/>
    ///     为真（档案自己声明三风扇）才发，判据见 <see cref="EcReadGuard"/>。</item>
    /// </list>
    /// 未适配机型走 generic 档案，它的 `read_only` 里正好有 0x0200/0x0202/0x0203/0x0207 ——
    /// 前三条通读，最后一条**不发**。
    /// </summary>
    internal static IEnumerable<(string Name, int Sub)> ReadCommands(EcSpec spec, bool allowSysChannel)
    {
        foreach (var (name, sub) in spec.Cmd.OrderBy(kv => kv.Key, StringComparer.Ordinal))
        {
            if (sub is <= 0 or > 0xFFFF) continue;
            if (!spec.ReadOnly.Contains((ushort)sub)) continue;
            if (!EcReadGuard.Allowed((ushort)sub, allowSysChannel)) continue;
            yield return (name, sub);
        }
    }

    private static JsonArray HardwareBlock(AppState st, JsonArray notes)
    {
        try
        {
            // 当场采一次（不用 HardwareInfo()：那个可能是 busy，报告不能等后台线程）
            // ⚠️ 要**全量**那一帧：报告里的硬件组会从快照取 CPU/GPU/硬盘等字段，
            //    精简档缺段会被写成"读不到"（2026-11-02 分档之后）。
            var status = st.HasCachedStatus ? st.CachedFullStatus() : null;
            return TrimGroups(HardwareProfile.Collect(st.Model, status));
        }
        catch (Exception e)
        {
            notes.Add("硬件信息采集失败：" + e.Message);
            return new JsonArray();
        }
    }

    /// <summary>
    /// 硬件分组瘦身：丢掉网络整组，丢掉序列号类行，去掉 `adv` 标记（报告里全展开）。
    /// 空组整组不出现 —— 与界面同一条规矩，绝不留空壳。
    /// </summary>
    internal static JsonArray TrimGroups(JsonObject hw)
    {
        var outArr = new JsonArray();
        if (hw["groups"] is not JsonArray groups) return outArr;

        foreach (var g in groups)
        {
            if (g is not JsonObject go) continue;

            var id = Str(go["id"]);
            if (SkipGroups.Contains(id, StringComparer.Ordinal)) continue;

            var rows = new JsonArray();
            foreach (var r in go["rows"] as JsonArray ?? new JsonArray())
            {
                if (r is not JsonObject ro) continue;
                var k = Str(ro["k"]);
                if (PrivateMarkers.Any(m => k.Contains(m, StringComparison.Ordinal))) continue;

                var clone = ro.DeepClone() as JsonObject ?? new JsonObject();
                clone.Remove("adv");
                // PCI 设备 ID 尾巴上是**实例唯一后缀**（每台机器不同），只留 SUBSYS 那一节 ——
                // 适配要的是"这块卡在这个模具上是什么"，不是"这台机器是哪一台"。
                var dev = Str(clone["v"]);
                if (InstanceSuffix().IsMatch(dev)) clone["v"] = InstanceSuffix().Replace(dev, "$1");
                rows.Add(clone);
            }
            if (rows.Count == 0) continue;

            outArr.Add(new JsonObject
            {
                ["id"] = id,
                ["name"] = Str(go["name"]),
                ["rows"] = rows,
            });
        }
        return outArr;
    }

    /// <summary>
    /// PCI 设备 ID 的**实例后缀**：`PCI\VEN_..&DEV_..&SUBSYS_..&REV_A1\` + 实例段
    /// 最后那一段每台机器都不同（等于设备指纹），截掉。SUBSYS 要留着 —— 它才说明
    /// "这张卡是挂在哪个 OEM 模具上的"。
    /// </summary>
    [GeneratedRegex(@"^(PCI\\[^\\]+&REV_[0-9A-F]{2})\\.*$", RegexOptions.IgnoreCase)]
    private static partial Regex InstanceSuffix();

    // ================================================================ 落盘
    /// <summary>
    /// 写盘：`adopt-&lt;机型&gt;-&lt;时间&gt;.json` + 同名 `.txt`。
    ///
    /// 两份各有各的用处：json = **交付包**（作者用 `--import-pack` 直接转成正式档案），
    /// txt 给用户复制粘贴（聊天窗口贴不了文件，但能贴一段文字）。
    /// txt 带 BOM —— 早先实现记事本/部分中文工具没有 BOM 会把 UTF-8 显示成乱码。
    ///
    /// <paramref name="stem"/> 由调用方给定时（一键采集）**写盘前**就能在 txt 里写出
    /// "要发哪个文件" —— 交付物只有一个，不该让用户在两个文件之间猜。
    /// </summary>
    /// <returns>写成功的文件全路径（顺序：json, txt）。</returns>
    public static IReadOnlyList<string> Save(string dir, JsonObject report, string text, string? stem = null)
    {
        System.IO.Directory.CreateDirectory(dir);

        stem ??= MakeStem(report);

        var jsonPath = Path.Combine(dir, stem + ".json");
        var txtPath = Path.Combine(dir, stem + ".txt");

        var json = report.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });
        File.WriteAllText(jsonPath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.WriteAllText(txtPath, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        return [jsonPath, txtPath];
    }

    /// <summary>
    /// 报告文件名（不含扩展名）：`adopt-&lt;机型&gt;-&lt;时间&gt;`。
    /// 抽出来是为了让 txt 正文能提前引用同一个名字（见上面 <see cref="Save"/> 的注）。
    /// </summary>
    public static string MakeStem(JsonObject report)
    {
        var ident = report["identity"] as JsonObject;
        return "adopt-" + Slug(Str(ident?["system_product"])) + "-"
               + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
    }

    /// <summary>文件名安全化：只留字母数字，最多 20 字符（机型名里常有空格/斜杠）。</summary>
    private static string Slug(string raw)
    {
        var sb = new StringBuilder();
        foreach (var c in raw)
        {
            if (sb.Length >= 20) break;
            if (char.IsLetterOrDigit(c)) sb.Append(c);
            else if (c is ' ' or '-' or '_') sb.Append('-');
        }
        var s = sb.ToString().Trim('-');
        return s.Length > 0 ? s : "unknown";
    }

    // ================================================================ 文本版

    /// <summary>
    /// 人读版。给用户直接粘到聊天窗口/私信里 —— 所以：短、分节、不含任何隐私字段。
    /// </summary>
    public static string ToText(JsonObject r)
    {
        var t = new ReportText();
        t.WriteHeader(r);
        t.WriteProgram(r);
        t.WriteIdentity(r);
        t.WriteVendorCandidates(r);
        t.WriteEc(r);
        t.WritePawnIo(r);
        t.WriteAmdPower(r);
        t.WriteHardware(r);
        t.WriteNotesAndPrivacy(r);
        return t.Sb.ToString();
    }

    /// <summary>
    /// 文本版排版上下文：统一负责缩进、分隔线、键值对齐与折行，
    /// 各节只负责写内容，不再重复声明排版局部函数。
    /// </summary>
    private sealed class ReportText
    {
        private const int W = 74;
        public readonly StringBuilder Sb = new();

        public void Line(string s = "") => Sb.AppendLine(s);
        public void Rule() => Line(new string('-', W));
        public void Sub(string s) => Line("  " + s);
        public void Kv(string k, string? v) => Line("  " + Pad(k, 16) + ": " + (Blank(v) ? "（无）" : v));
        public void Wrap(string text, int indent = 2, int hanging = -1) => MachineReport.Wrap(Sb, text, indent, hanging);

        public void Head(string title)
        {
            Line();
            Rule();
            Line(title);
            Rule();
        }

        public void WriteHeader(JsonObject r)
        {
            // ---------------- 头部 ----------------
            Line("Q-Control 控制中心 · 机型适配报告");
            Line("生成时间 " + Str(r["created"]));
            Line("报告格式 " + Str(r["schema"]) + "/" + (r["schema_version"]?.ToJsonString() ?? "?"));
            Rule();
            Line();
            Line("这份东西是什么");
            Wrap("控制中心目前只对「七彩虹 隐星 G16 Pro」(Quanta NL5) 做过真机标定。"
                    + "别的广达模具机型默认走「只读兼容」：能认出是广达家族、能读，但一个字节都不写。"
                    + "把这份报告发给作者，他就能按你这台机器的证据补一份机型档案。");
            // 完整采集会临时写 EC，"全程只读"这句是只读采集时代留下的；照抄会让报告
            // 前半句说不写、后半节的「写尝试明细」又列了 7 次写，自己打自己。
            var probed = (r["write_test"] as JsonObject)?["requested"] is JsonValue rq
                         && rq.TryGetValue<bool>(out var want) && want;
            Wrap(probed
                ? "完整采集会临时写 EC 验证性能档与键盘背光（写前读原值、写完读回再恢复），"
                  + "风扇不碰；引导观察那一段只读不写，不动任何系统设置。只读采集全程一个字节都不写。"
                : "采集全程只读：不写 EC、不改配置、不动任何系统设置。");
        }

        public void WriteProgram(JsonObject r)
        {
            // ---------------- 程序 ----------------
            Head("程序");
            var app = r["app"] as JsonObject;
            Kv("版本", Str(app?["version"]));
            Kv("运行环境", Str(app?["runtime"]));
            Kv("端口", app?["port"]?.ToJsonString());
            Kv("系统", Str(app?["os"]));
            var env = app?["env"] as JsonObject;
            Kv("管理员", env?["admin"]?.ToJsonString() == "true" ? "是" : "否");
            Kv("EC 可写", env?["write_ok"]?.ToJsonString() == "true" ? "是" : "否");
        }

        public void WriteIdentity(JsonObject r)
        {
            // ---------------- 机型识别 ----------------
            Head("机型识别");
            var ident = r["identity"] as JsonObject;
            Kv("整机厂商", Str(ident?["system_vendor"]));
            Kv("整机型号", Str(ident?["system_product"]));
            Kv("整机版本", Str(ident?["system_version"]));
            Kv("产品家族", Str(ident?["system_family"]));
            Kv("主板", Join(" / ", Str(ident?["board_vendor"]), Str(ident?["board_product"])));
            Kv("BIOS", Join(" ", Str(ident?["bios_vendor"]), Str(ident?["bios_version"])));
            Kv("ACPI PNP0C14", Join(", ", Flat(ident?["acpi_pnp0c14"], 3)));

            var dev = r["device"] as JsonObject;
            Kv("命中档案", Join(" ", Str(dev?["id"]), "（" + Str(dev?["name"]) + "）"));
            Kv("已验证", dev?["verified"]?.ToJsonString() == "true" ? "是" : "否");
            Kv("识别依据", Join(", ", Flat(dev?["matched_by"], 6)));

            var wmi = Flat(ident?["wmi_classes"], 6);
            if (wmi.Count > 0) Kv("WMI 兼容类", Join(", ", wmi));

            var reg = Flat(ident?["vendor_registry"], 8);
            if (reg.Count > 0) Kv("已登记项目号", Join(", ", reg));

            var dnotes = Flat(dev?["notes"], 4);
            if (dnotes.Count > 0)
            {
                Line();
                Sub("档案备注：");
                foreach (var n in dnotes) Wrap("· " + n, 4, 6);
            }
        }

        public void WriteVendorCandidates(JsonObject r)
        {
            // ---------------- 候选项目号 ----------------
            Head("候选项目号（HKLM\\SOFTWARE 盲扫）");
            Wrap("原厂控制中心一定会在注册表里落一个以模具项目号命名的键（本机是 NL5）。"
                    + "下面是把 SOFTWARE 下所有「像项目号」的键都列出来的结果 —— 带 ControlCenter / EC "
                    + "字样子键的那个，就是你这台机器的模具代号。");
            Line();

            var cand = r["vendor_candidates"] as JsonObject;
            var shown = 0;
            foreach (var (code, node) in cand ?? new JsonObject())
            {
                if (shown++ >= 40) { Line("  …（还有更多，完整清单见 .json）"); break; }
                if (node is not JsonObject co) continue;
                var bits = Str(co["bits"]);
                var sub = Flat(co["sub"], 6);
                var val = Flat(co["val"], 6);
                Line($"  {code,-8} [{bits}]" + (sub.Count > 0 ? "  子键: " + Join(", ", sub) : "")
                                         + (val.Count > 0 ? "  值: " + Join(", ", val) : ""));
            }
            if (shown == 0)
                Line("  （没扫到形如项目号的键 —— 也许原厂控制中心没装，或模具代号规则不同）");

            var vp = Flat(r["vendor_processes"], 6);
            if (vp.Count > 0)
            {
                Line();
                Kv("原厂进程在跑", Join(", ", vp));
            }
        }

        public void WriteEc(JsonObject r)
        {
            // ---------------- EC ----------------
            Head("EC 原始帧");
            var ec = r["ec"] as JsonObject;
            Kv("传输类", Str(ec?["wmi_class"]));
            Kv("读 / 写组", Join("  /  ", Str(ec?["read_group"]), Str(ec?["write_group"])));
            Kv("连得上", ec?["available"]?.ToJsonString() == "true" ? "是" : "否");
            Kv("偏移已标定", ec?["layout_verified"]?.ToJsonString() == "true" ? "是" : "否（只回原始字节）");
            if (Str(ec?["error"]) is { Length: > 0 } ecErr) Kv("错误", ecErr);

            var frames = ec?["frames"] as JsonArray;
            if (frames is { Count: > 0 })
            {
                Line();
                Wrap("下面每条是 32 字节应答。DAT2..DAT8 是按 4 字节切出来的 u32（偏移 4/8/12/16/20/24/28）。"
                        + "标定温度/转速要在空载和烤机时各导一次，对比哪个偏移在动。");
                foreach (var f in frames)
                {
                    if (f is not JsonObject fo) continue;
                    Line();
                    Line($"  {Str(fo["sub"])} {Str(fo["name"])}");
                    foreach (var l in HexLines(Str(fo["resp"]))) Line("    " + l);
                    var u = fo["u32"] as JsonObject;
                    if (u is not null)
                        Line("    " + string.Join("  ", u.Select(kv => $"{kv.Key}={kv.Value?.ToJsonString()}")));
                    if (Str(fo["note"]) is { Length: > 0 } fn) Line("    ⚠ " + fn);
                }
            }
        }

        public void WritePawnIo(JsonObject r)
        {
            // ---------------- PawnIO ----------------
            // 放在 EC 后面：PCH 温度 / CPU 电压 / PL1·PL2 只有这一条来源，
            // 空着的时候必须能在这里看出是哪一环断了（没装驱动 / 没提权 / 不是 Intel）。
            if (r["pawnio"] is JsonObject pw)
            {
                Head("ring0 读数通道（PawnIO）");
                Kv("状态", pw["ok"]?.ToJsonString() == "true" ? "就绪" : "不可用");
                if (Str(pw["detail"]) is { Length: > 0 } pdet) Kv("说明", pdet);
                if (Str(pw["lib"]) is { Length: > 0 } plib) Kv("库", plib);
                if (pw["tjmax"] is { } tjv) Kv("TjMax", tjv.ToJsonString() + " ℃");
                if (pw["pch_route"] is { } prt)
                    Kv("PCH 路线", prt.ToJsonString() == "1" ? "PCI thermal BAR0" : "固定 PWRM 窗口");

                if (pw["reads"] is JsonObject preads)
                {
                    Line();
                    foreach (var (label, key) in new[]
                             {
                                 ("CPU 温度", "cpu_temp"), ("PCH 温度", "pch"),
                                 ("CPU 功耗", "cpu_power"), ("CPU 电压", "cpu_voltage"),
                                 ("PL1", "pl1"), ("PL2", "pl2"),
                             })
                    {
                        var pv2 = preads[key];
                        Line("  " + Pad(label, 16) + ": " + (pv2 is null ? "（无）" : pv2.ToJsonString()));
                    }
                }
            }
        }

        public void WriteAmdPower(JsonObject r)
        {
            // ---------------- AMD 功耗标定（只读） ----------------
            if (r["amd_power"] is JsonObject ap && ap["applicable"]?.ToJsonString() == "true")
            {
                Head("AMD 功耗标定（只读）");
                Kv("写入白名单", ap["supported_for_write"]?.ToJsonString() == "true" ? "命中" : "未命中（仅采集，不写入）");
                if (ap["verdict"] is JsonObject vd)
                {
                    Kv("适配判定", Str(vd["label"]) ?? "未知");
                    if (Str(vd["reason"]) is { Length: > 0 } vr) Line("    原因：" + vr);
                    if (Str(vd["next_step"]) is { Length: > 0 } vn) Line("    下一步：" + vn);
                    if (vd["apmd_by_mode"] is JsonObject apmd && apmd.Count > 0)
                    {
                        var parts = new List<string>();
                        foreach (var key in new[] { "office", "game", "beast" })
                            if (apmd[key] is JsonValue av && av.TryGetValue<int>(out var apv))
                                parts.Add($"{key}={apv}");
                        if (parts.Count > 0) Kv("原厂档位 APMD", string.Join(" / ", parts));
                    }
                    if (Str(vd["observation_note"]) is { Length: > 0 } on) Line("    " + on);
                    if (vd["suggested_amd_ppt"] is JsonObject sug) Line("    档案草稿：" + sug.ToJsonString());
                    if (Str(vd["suggested_amd_ppt_note"]) is { Length: > 0 } sn) Line("    " + sn);
                }
                if (ap["ec_ram"] is JsonObject er)
                {
                    if (er["ok"]?.ToJsonString() == "true")
                    {
                        Kv("EC RAM", "已读取 256 字节");
                        Line("    0x29 NSPL=" + er["nspl_0x29"]?.ToJsonString()
                             + "  0x2A NSPT=" + er["nspt_0x2A"]?.ToJsonString()
                             + "  0x2B NFPT=" + er["nfpt_0x2B"]?.ToJsonString()
                             + "  0x95 APMD=" + er["apmd_0x95"]?.ToJsonString());
                        foreach (var l in HexLines(Str(er["hex"]))) Line("    " + l);
                    }
                    else
                    {
                        Kv("EC RAM", "未读取：" + (Str(er["reason"]) ?? "原因未知"));
                    }
                }
                if (ap["smu"] is JsonObject sm)
                {
                    var smuOk = sm["ok"]?.ToJsonString() == "true";
                    Kv("SMU 探测", smuOk ? "已读取" : "未读取：" + (Str(sm["reason"]) ?? "原因未知"));
                    if (Str(sm["cpu"]) is { Length: > 0 } acpu) Kv("CPU", acpu);
                    if (Str(sm["board_manufacturer"]) is { Length: > 0 } || Str(sm["board_product"]) is { Length: > 0 })
                        Kv("主板", Join(" / ", Str(sm["board_manufacturer"]), Str(sm["board_product"])));
                    if (Str(sm["bios_version"]) is { Length: > 0 } abios) Kv("BIOS", abios);
                    if (sm["code_name"] is { } acode) Kv("SMU code", acode.ToJsonString());
                    if (Str(sm["smu_version"]) is { Length: > 0 } asv) Kv("SMU 版本", asv);
                    if (Str(sm["pm_table_version"]) is { Length: > 0 } apm) Kv("PM 表版本", apm);
                    if (sm["pm_table"] is JsonObject pt)
                    {
                        if (Str(pt["layout"]) is { Length: > 0 } layout && pt["fields"] is JsonObject pf)
                        {
                            var parts = new List<string>();
                            void AddProbeField(string key, string label, string unit)
                            {
                                if (pf[key] is { } node) parts.Add(label + " " + node.ToJsonString() + unit);
                            }
                            AddProbeField("ppt_limit_w", "PPT 限值", " W");
                            AddProbeField("ppt_power_w", "PPT 当前", " W");
                            AddProbeField("tdc_limit_a", "TDC 限值", " A");
                            AddProbeField("tdc_current_a", "TDC 当前", " A");
                            AddProbeField("edc_limit_a", "EDC 限值", " A");
                            AddProbeField("edc_current_a", "EDC 当前", " A");
                            AddProbeField("thermal_limit_c", "热限值", " °C");
                            Kv("PM 表探测", layout + (parts.Count > 0 ? "：" + string.Join(" / ", parts) : ""));
                        }
                        else if (pt["error"] is { } pe)
                        {
                            Kv("PM 表探测", "失败：" + pe.ToJsonString());
                        }
                        else
                        {
                            Kv("PM 表探测", "未识别字段布局");
                        }
                    }
                    if (smuOk)
                    {
                        Kv("当前限值", "STAPM " + sm["stapm_w"]?.ToJsonString() + " W / Slow "
                                      + sm["slow_w"]?.ToJsonString() + " W / Fast "
                                      + sm["fast_w"]?.ToJsonString() + " W");
                    }
                }
                Wrap("如需 DSDT / SSDT 辅助确认字段定义，可在同机调用 GET /api/debug/acpi 导出到 logs 目录"
                        + "（仅本地文件，不进采集包）。", 2, 4);
            }
        }

        public void WriteHardware(JsonObject r)
        {
            // ---------------- 硬件 ----------------
            Head("硬件档案");
            foreach (var g in r["hardware"] as JsonArray ?? new JsonArray())
            {
                if (g is not JsonObject go) continue;
                Line();
                Line("  " + Str(go["name"]));
                foreach (var row in go["rows"] as JsonArray ?? new JsonArray())
                {
                    if (row is not JsonObject ro) continue;
                    var k = Str(ro["k"]);
                    var v = Str(ro["v"]);
                    var sub2 = Str(ro["sub"]);
                    Line("    " + Pad(k, 12) + " " + v + (Blank(sub2) ? "" : "（" + sub2 + "）"));
                }
            }
        }

        public void WriteNotesAndPrivacy(JsonObject r)
        {
            // ---------------- 自检 ----------------
            Head("采集说明");
            var notes = r["self_check"] as JsonArray;
            if (notes is { Count: > 0 })
            {
                foreach (var n in notes) Wrap("· " + Str(n), 2, 4);
            }
            else
            {
                Line("  全部采集成功，没有异常。");
            }

            // ---------------- 隐私 ----------------
            Head("隐私说明");
            Wrap("本报告不含：机器序列号、整机 UUID、主板/硬盘序列号、网卡 MAC 与 IP、"
                    + "计算机名、用户名、任何本地文件路径、Wi-Fi 名称。");
            Wrap("报告里只有：机型号 / BIOS / 主板型号 / 内存与显卡与硬盘的型号 / "
                    + "注册表里像模具代号的键名 / EC 的 32 字节应答；AMD 机型另含 EC 256 字节 RAM 快照与 "
                    + "SMU 功耗表读数（只读，用于适配标定）。");
            Line();
        }
    }

    /// <summary>
    /// 按宽度折行。<paramref name="indent"/> = 首行缩进，<paramref name="hanging"/> = 续行缩进
    /// （列表项传更大的值，续行才会落在项目符号右边；不给就与首行对齐）。
    /// 中文按 2 列宽算，够用了。
    /// </summary>
    private static void Wrap(StringBuilder sb, string text, int indent = 2, int hanging = -1)
    {
        const int limit = 72;
        var first = new string(' ', indent);
        var rest = new string(' ', hanging >= 0 ? hanging : indent);
        var line = first;
        var used = indent;

        foreach (var ch in text)
        {
            var w = ch > 0x2E80 ? 2 : 1;      // 中日韩字符按双宽
            if (used + w > limit && ch != ' ')
            {
                sb.AppendLine(line);
                line = rest;
                used = rest.Length;
            }
            line += ch;
            used += w;
        }
        if (line.Trim().Length > 0) sb.AppendLine(line);
    }

    /// <summary>32 字节 → 每行 16 字节的两行（一行 95 字符塞进聊天窗口会被折得没法看）。</summary>
    private static IEnumerable<string> HexLines(string hex)
    {
        var parts = hex.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) { yield return "（空）"; yield break; }
        for (var i = 0; i < parts.Length; i += 16)
            yield return string.Join(' ', parts.Skip(i).Take(16));
    }

    // ---------------------------------------------------------------- 小工具

    private static string Str(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>只取"值为 true 的键名"或数组元素 —— vendor_registry / wmi_classes 都是 {名: bool} 形状。</summary>
    private static List<string> Flat(JsonNode? n, int cap)
    {
        var list = new List<string>();
        switch (n)
        {
            case JsonObject o:
                foreach (var (k, v) in o)
                    if (list.Count < cap && v is JsonValue vv && vv.TryGetValue<bool>(out var b) && b)
                        list.Add(k);
                break;
            case JsonArray a:
                foreach (var x in a)
                    if (list.Count < cap && Str(x) is { Length: > 0 } s) list.Add(s);
                break;
            default:
                if (Str(n) is { Length: > 0 } one && cap > 0) list.Add(one);
                break;
        }
        return list;
    }

    private static bool Blank(string? s) => string.IsNullOrWhiteSpace(s);

    private static string Join(string sep, params string?[] parts)
        => string.Join(sep, parts.Where(p => !Blank(p)));

    private static string Join(string sep, IEnumerable<string> parts)
        => string.Join(sep, parts.Where(p => !Blank(p)));

    /// <summary>中文按双宽对齐（`PadRight` 按字符数算，会把"整机厂商"和"版本"对不齐）。</summary>
    private static string Pad(string s, int width)
    {
        var used = s.Sum(c => c > 0x2E80 ? 2 : 1);
        return used >= width ? s : s + new string(' ', width - used);
    }
}
