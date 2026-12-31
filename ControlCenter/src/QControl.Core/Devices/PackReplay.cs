using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace QControl.Core.Devices;

/// <summary>离线回放的结论。</summary>
public enum ReplayVerdict
{
    /// <summary>重算结果与包里记的结论逐项一致。</summary>
    Consistent,

    /// <summary>能读能算，但和包里的结论对不上（导入有阻塞项 / findings 有差异）。</summary>
    Mismatch,

    /// <summary>不是一份能回放的采集包（导入失败，或观察段的结构坏了）。</summary>
    Invalid,
}

/// <summary>
/// 离线回放的结果：结论（一致 / 有差异 / 包读不了）+ 给人和 CI 看的摘要行 + 差异清单。
///
/// <see cref="Differences"/> 为空 ⇔ <see cref="Consistent"/>：每一条差异都是一句能直接
/// 贴进 issue 的话（哪一项、包里记的是什么、重算出来是什么）。
/// </summary>
public sealed record PackReplayResult(
    ReplayVerdict Verdict,
    string? Error,
    IReadOnlyList<string> Summary,
    IReadOnlyList<string> Differences)
{
    /// <summary>是否一致（= <see cref="Verdict"/> 为 <see cref="ReplayVerdict.Consistent"/>）。</summary>
    public bool Consistent => Verdict == ReplayVerdict.Consistent;

    /// <summary>这次是否真的重跑了 <see cref="AdoptGuide.Analyze"/> 并比对了 findings。</summary>
    public bool GuideReplayed { get; init; }
}

/// <summary>
/// 「采集包离线回放」：把用户发来的 `adopt-*.json` 当成**输入**，用当前代码把结论重算一遍，
/// 再和包里记着的结论逐项比对 —— 纯逻辑，不碰磁盘、不碰 EC、不碰任何本机配置。
///
/// 为什么要有这一步：`--import-pack` 只回答"这份包能不能并成档案"，包里的
/// `observation.guide`（引导推断的 findings）是**采集那一刻**用旧代码算出来的；
/// 之后推断逻辑一改（APMD 映射、分区裁剪、风扇槽位判据…），同一条写帧序列会算出
/// 不同的结论 —— 只看导入能不能过，这种回归一个字都看不出来。CI 里没有真机、
/// 没有原厂控制中心，只有这一份包：把写帧 / 标记 / 显卡证据重建回去重跑
/// <see cref="AdoptGuide.Analyze"/>，包内记录与实际算法就能在无硬件环境下对账。
///
/// 三条纪律：
///   · **只算包里有的**：`gfx_probe` / 已确认分区表这类采集期来自本机的输入，包里有就
///     按同一口径重建、没有就按 null 并把这件事写进摘要 —— 不拿默认值冒充"当时就是这样"；
///   · **差异要说清是哪一项**：缺结论 / 多结论 / 哪个字段不一样，逐条给出包内值与重算值；
///   · **不是包就别硬算**：导入都失败（缺 identity / profile_draft、类型都不对）直接
///     <see cref="ReplayVerdict.Invalid"/>，不产出一堆没有意义的差异。
/// </summary>
public static class PackReplay
{
    /// <summary>采集包里时间戳的口径（与 <c>MachineObserve.Stamp</c> 一致：本地时间 + 毫秒）。</summary>
    public const string StampFormat = "yyyy-MM-dd HH:mm:ss.fff";

    /// <summary>findings 每一项要比对的字段（与 <c>AdoptGuide.ToJson</c> 的结构一一对应）。</summary>
    private static readonly string[] FindingFields =
        ["step", "title", "marked", "skipped", "frames", "value", "why"];

    /// <summary>
    /// 差异文案里显示 JSON 值用的选项：**不转义中文**。默认编码器会把 findings 里的中文
    /// 全写成 `\u9ED8\u8BA4...`，那种差异贴进 issue 没人看得懂，也对不起"人能读"这条要求。
    /// </summary>
    private static readonly JsonSerializerOptions ShowOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 回放一份采集包。永不抛异常：结构怪异的输入要么进 <see cref="PackReplayResult.Differences"/>，
    /// 要么判 <see cref="ReplayVerdict.Invalid"/>（见 <see cref="PackImport.Import"/> 的兜底）。
    /// </summary>
    public static PackReplayResult Replay(JsonObject pack)
    {
        var summary = new List<string>();
        var diffs = new List<string>();

        // ---------------------------------------------------------------- 1. 导入
        var import = PackImport.Import(pack);
        if (import.Error is not null)
        {
            // 导入自己都说不清这是什么（缺 identity / profile_draft、字段类型不对）⇒ 不是能回放的包。
            diffs.Add("导入失败：" + import.Error);
            summary.Add("导入      : 失败 —— 这不是一份能导入的采集包");
            return new PackReplayResult(ReplayVerdict.Invalid, import.Error, summary, diffs);
        }

        summary.Add(import.Review.Ready
            ? "导入      : 通过（无阻塞项）"
            : $"导入      : 有 {import.Review.Blockers.Count} 项阻塞");
        foreach (var b in import.Review.Blockers) diffs.Add("导入阻塞项：" + b);

        // 草案的 id 与导入产出的档案 id 必须是同一个（导入不该悄悄换名字）。
        var packId = Str(pack["profile_draft"]?["id"]);
        var importedId = Str(import.Profile?["id"]);
        if (packId.Length == 0)
            summary.Add("档案 id   : 包内没有 profile_draft.id，未比对");
        else if (importedId.Length == 0)
            summary.Add($"档案 id   : 包内 {packId}；导入没有产出档案（见阻塞项），未比对");
        else if (packId == importedId)
            summary.Add($"档案 id   : 一致（{packId}）");
        else
        {
            diffs.Add($"档案 id：包内 {packId}，导入后 {importedId}");
            summary.Add($"档案 id   : 不一致（包内 {packId} → 导入后 {importedId}）");
        }

        // ---------------------------------------------------------------- 2. 观察段
        if (pack["observation"] is not JsonObject obs)
        {
            // 有的包里只有 profile_draft.adopt.observation（写命令摘要，不含 marks / guide），
            // 那也回放不了推断 —— 说清是"没观察"还是"只有摘要"，别都写同一句。
            summary.Add(pack["profile_draft"]?["adopt"]?["observation"] is JsonObject
                ? "推断回放  : 跳过 —— observation 只有摘要（profile_draft.adopt.observation），没有 marks / guide"
                : "推断回放  : 跳过 —— 包里没有 observation（这次采集没观察原厂）");
            return Finish(summary, diffs, guideReplayed: false);
        }

        if (obs["guide"] is not JsonArray recorded)
        {
            summary.Add("推断回放  : 跳过 —— observation 里没有 guide findings（没走引导，或旧版采集包）");
            return Finish(summary, diffs, guideReplayed: false);
        }

        // ---------------------------------------------------------------- 3. 重建输入
        if (!TryStamp(Str(obs["started"]), out var started))
            return Invalid(summary, diffs,
                "observation.started 缺失或不是 yyyy-MM-dd HH:mm:ss.fff 格式的时间");

        // 写帧：与 MachineObserve 写进包里的字段一一对应（gwf0 / gwf1 = "0xFB00"，raw = 32 个十六进制字节）。
        var writes = new List<ObservedWrite>();
        if (obs["write_cmds"] is JsonArray cmds)
        {
            for (var i = 0; i < cmds.Count; i++)
            {
                var why = ReadWrite(cmds[i], out var w);
                if (why is not null) return Invalid(summary, diffs, $"observation.write_cmds[{i}]：{why}");
                writes.Add(w);
            }
        }

        // 标记：只有真点过标记才有 guide（见 MachineAdopt 3.92）—— 有 guide 却没 marks 的包动不了。
        if (obs["marks"] is not JsonArray markArr || markArr.Count == 0)
            return Invalid(summary, diffs,
                "observation 里有 guide 却没有 marks：引导标记是切分时间窗的唯一依据，无法回放");

        var marks = new List<GuideMark>();
        for (var i = 0; i < markArr.Count; i++)
        {
            var why = ReadMark(markArr[i], out var m);
            if (why is not null) return Invalid(summary, diffs, $"observation.marks[{i}]：{why}");
            marks.Add(m);
        }

        // 显卡读数：采集时 MachineAdopt 把 GfxProbe.Read 的结果同时挂在 observation.gfx_probe
        // 与顶层 gfx_probe 上，两处同源；按 App 侧 GfxProbe.ToEvidence 的口径翻成 GfxRead。
        var probe = obs["gfx_probe"] as JsonObject ?? pack["gfx_probe"] as JsonObject;
        GfxRead? gfx = null;
        string gfxText;
        if (probe is null)
        {
            gfxText = "包里没有 gfx_probe ⇒ 按 null 处理（读数佐证不参与回放，显卡那行备注可能对不上）";
        }
        else
        {
            gfx = GfxEvidence(probe);
            var g = gfx.Value;
            var where = obs["gfx_probe"] is JsonObject ? "observation.gfx_probe" : "顶层 gfx_probe";
            JsonNode? modeNode = g.Mode is { } mode ? JsonValue.Create(mode) : null;
            gfxText = $"按包内 {where} 重建（mode={Show(modeNode)}、"
                      + $"ok={Lower(g.ReadOk)}、stable={Lower(g.Stable)}、"
                      + $"核显={Lower(g.HasIgpu)}、独显={Lower(g.HasDgpu)}）";
        }

        // 已确认的键盘分区表：采集时读的是用户本机 model.json（`backlight.zone_addrs_confirmed`
        // 为真才算），包里没有原样抄一份；能重建的唯一来源是草案里已经算出来的
        // `presets_overrides.backlight.zones`（AdoptGuide 的结果 + 3.58 的合并）。
        // 它和采集当时的配置不一定逐字相同 —— 但对"全部分区都点到"与"只点一部分"两种情形
        // 都是幂等的（裁过的地址集合再喂回去只会得到同一结论）；包里没有就按 null。
        var known = KnownZones(pack);
        var knownText = known is null
            ? "包里没有已确认的背光分区表 ⇒ 按 null 处理（原采集读的是本机 model.json，包里只留下它算出的结果）"
            : $"由 profile_draft.presets_overrides.backlight 重建（{string.Join("/", known)}）";

        // ---------------------------------------------------------------- 4. 重算 + 比对
        GuideResult guide;
        try
        {
            guide = AdoptGuide.Analyze(writes, marks, started, gfx, known);
        }
        catch (Exception e)
        {
            return Invalid(summary, diffs, "重跑 AdoptGuide.Analyze 失败：" + e.Message);
        }

        var before = diffs.Count;
        CompareFindings(recorded, guide.Findings, diffs);

        summary.Add($"写帧/标记 : {writes.Count} 条写命令、{marks.Count} 个引导标记"
                    + $"（起点 {started.ToString(StampFormat, CultureInfo.InvariantCulture)}）");
        summary.Add("显卡证据  : " + gfxText);
        summary.Add("已知分区表: " + knownText);
        summary.Add(diffs.Count == before
            ? $"findings  : 重算 {guide.Findings.Count} 项，与包内记录逐项一致"
            : $"findings  : 重算 {guide.Findings.Count} 项，有 {diffs.Count - before} 处与包内记录不同");

        return Finish(summary, diffs, guideReplayed: true);
    }

    // ================================================================ 差异比对

    /// <summary>
    /// 把包内记录的 findings 与重算结果按 <c>step</c> 对齐逐项比对：
    /// 缺结论（重算有、包里没有）、多结论（包里有、重算没有）、同一步里哪个字段不同。
    /// </summary>
    private static void CompareFindings(JsonArray recorded, JsonArray recomputed, List<string> diffs)
    {
        var byStep = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var node in recorded)
        {
            if (node is not JsonObject ro)
            {
                diffs.Add("包里 guide 有一项不是 JSON 对象：" + Show(node));
                continue;
            }

            var step = Str(ro["step"]);
            if (step.Length == 0)
            {
                diffs.Add("包里 guide 有一项没有 step：" + Show(ro));
                continue;
            }

            if (!byStep.TryAdd(step, ro))
                diffs.Add($"包里 guide 多出一项重复的 step={step}");
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in recomputed)
        {
            if (node is not JsonObject co) continue;
            var step = Str(co["step"]);
            seen.Add(step);

            if (!byStep.TryGetValue(step, out var ro))
            {
                diffs.Add($"缺少结论 step={step}：重算有（value={Show(co["value"])}），包里没有");
                continue;
            }

            foreach (var field in FindingFields)
                if (!JsonNode.DeepEquals(ro[field], co[field]))
                    diffs.Add($"step={step}.{field}：包内 {Show(ro[field])}，重算 {Show(co[field])}");
        }

        foreach (var step in byStep.Keys)
            if (!seen.Contains(step))
                diffs.Add($"多出结论 step={step}：包里有，重算没有");
    }

    // ================================================================ 包内输入的重建

    /// <summary>
    /// 按 App 侧 <c>GfxProbe.ToEvidence</c> 的口径把包里的 `gfx_probe` 翻成 <see cref="GfxRead"/>。
    /// Core 不引用 App（GfxProbe 在 App 层），所以这几行只能在这里再写一遍 —— 判据保持逐字一致：
    /// `mode` 必须是整数、`ok` / `stable` / `igpu` / `has_dgpu` 只认布尔真值（缺键 / null 一律 false）。
    /// </summary>
    private static GfxRead GfxEvidence(JsonObject probe) => new(
        probe["mode"] is JsonValue mv && mv.TryGetValue<int>(out var m) ? m : null,
        Bool(probe["ok"]),
        Bool(probe["stable"]),
        Bool(probe["igpu"]),
        Bool(probe["has_dgpu"]));

    /// <summary>
    /// 从草案里重建"已确认的键盘分区地址"。口径同 <c>MachineAdopt.KnownZoneAddrs</c>：
    /// `zone_addrs_confirmed` 为真才算，地址只收 1..255；任何一项不满足就当没有（null）。
    /// </summary>
    private static IReadOnlyList<int>? KnownZones(JsonObject pack)
    {
        if (pack["profile_draft"]?["presets_overrides"]?["backlight"] is not JsonObject bl) return null;
        if (!Bool(bl["zone_addrs_confirmed"])) return null;
        if (bl["zones"] is not JsonArray zones || zones.Count == 0) return null;

        var list = new List<int>();
        foreach (var z in zones)
            if (z is JsonObject zo && Int(zo["addr"]) is { } addr && addr is > 0 and <= 0xFF)
                list.Add(addr);
        return list.Count > 0 ? list : null;
    }

    private static string? ReadWrite(JsonNode? node, out ObservedWrite write)
    {
        write = null!;
        if (node is not JsonObject c) return "不是 JSON 对象";

        var g0 = Str(c["gwf0"]);
        var g1 = Str(c["gwf1"]);
        if (!TryHex(g0, out var gwf0) || !TryHex(g1, out var gwf1))
            return $"gwf0 / gwf1 不是十六进制（\"{g0}\" / \"{g1}\"）";

        if (!TryRaw(Str(c["raw"]), out var raw)) return "raw 不是空格分隔的十六进制字节";

        var t = Str(c["t"]);
        if (!TryStamp(t, out var at)) return $"t 不是 yyyy-MM-dd HH:mm:ss.fff（\"{t}\"）";

        write = new ObservedWrite(gwf0, gwf1, raw, at);
        return null;
    }

    private static string? ReadMark(JsonNode? node, out GuideMark mark)
    {
        mark = null!;
        if (node is not JsonObject m) return "不是 JSON 对象";

        var step = Str(m["step"]);
        if (step.Length == 0) return "没有 step";

        var atText = Str(m["at"]);
        if (!TryStamp(atText, out var at)) return $"at 不是 yyyy-MM-dd HH:mm:ss.fff（\"{atText}\"）";

        mark = new GuideMark(step, at, Bool(m["skipped"]));
        return null;
    }

    private static bool TryStamp(string text, out DateTimeOffset at)
        => DateTimeOffset.TryParseExact(text, StampFormat, CultureInfo.InvariantCulture,
                                        DateTimeStyles.AssumeLocal, out at);

    /// <summary>`"0xFB00"`（<c>CmdTable.Hex</c> 的口径）或裸十六进制；解析不了就 false。</summary>
    private static bool TryHex(string text, out ushort value)
    {
        value = 0;
        var t = text.Trim();
        if (t.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) t = t[2..];
        return t.Length > 0
               && ushort.TryParse(t, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>`"00 FB 00 03 …"` → 字节数组（至少一个字节、逐个都得是两位十六进制）。</summary>
    private static bool TryRaw(string text, out byte[] raw)
    {
        raw = [];
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return false;

        var buf = new byte[parts.Length];
        for (var i = 0; i < parts.Length; i++)
            if (!byte.TryParse(parts[i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out buf[i]))
                return false;

        raw = buf;
        return true;
    }

    // ================================================================ 小工具

    private static PackReplayResult Finish(List<string> summary, List<string> diffs, bool guideReplayed)
        => new(diffs.Count == 0 ? ReplayVerdict.Consistent : ReplayVerdict.Mismatch,
               null, summary, diffs) { GuideReplayed = guideReplayed };

    private static PackReplayResult Invalid(List<string> summary, List<string> diffs, string why)
    {
        diffs.Add(why);
        summary.Add("推断回放  : 无法进行 —— " + why);
        return new PackReplayResult(ReplayVerdict.Invalid, why, summary, diffs);
    }

    /// <summary>差异文案里怎么显示一个 JSON 值：null / 缺键都写 `null`（比对里两者等价），其余原样。</summary>
    private static string Show(JsonNode? node)
        => node is null ? "null" : node.ToJsonString(ShowOptions);

    private static string Lower(bool v) => v ? "true" : "false";

    private static string Str(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static bool Bool(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static int? Int(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;
}
