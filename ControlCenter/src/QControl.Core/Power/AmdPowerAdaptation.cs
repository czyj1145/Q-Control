using System.Globalization;
using System.Text.Json.Nodes;

namespace QControl.Core.Power;

/// <summary>
/// AMD 采集包的「适配判定卡」：把散落的 SMU / EC 证据翻成作者一眼能看懂的结论。
///
/// 只做只读判定，**不授予任何写入权限**；`ready` 也只代表命中现有白名单，
/// 不代表这台机器已经跑过应用/复位回归。
/// </summary>
public readonly record struct AmdAdaptationVerdict(
    string Status, string Label, string Reason, string NextStep,
    bool CodeNameMatch, bool PmTableMatch, bool EcFieldsZero, bool Whitelisted)
{
    public JsonObject ToJson() => new()
    {
        ["status"] = Status,
        ["label"] = Label,
        ["reason"] = Reason,
        ["next_step"] = NextStep,
        ["code_name_match"] = CodeNameMatch,
        ["pm_table_match"] = PmTableMatch,
        ["ec_fields_zero"] = EcFieldsZero,
        ["whitelisted"] = Whitelisted,
    };
}

public static class AmdPowerAdaptation
{
    public static bool TryParsePmTableVersion(string? text, out uint version)
    {
        version = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out version);
    }

    public static AmdAdaptationVerdict Evaluate(
        bool isAmd, bool smuRead, long? codeName, string? pmTableVersion,
        bool ecRead, int? nspl, int? nspt, int? nfpt, bool whitelisted)
    {
        if (!isAmd)
            return new("not_applicable", "非 AMD 平台", "本机不是 AMD 平台，不需要 AMD 功耗适配。",
                "无需处理。", false, false, false, false);

        if (!smuRead)
            return new("insufficient", "证据不足", "SMU 探测未成功（没提权、PawnIO 不可用或原厂占用）。",
                "先恢复 SMU 只读通道，再重新采集。", false, false, false, whitelisted);

        var known = AmdSmuPmProfile.ForCodeName(codeName);
        var codeOk = known is not null;
        var pmOk = known is not null
                   && TryParsePmTableVersion(pmTableVersion, out var pm)
                   && pm == known.PmTableVersion;
        if (!codeOk || !pmOk)
        {
            var actual = $"code_name {codeName?.ToString() ?? "未知"} / PM 表 {pmTableVersion ?? "未知"}";
            var expected = string.Join(" 或 ", AmdSmuPmProfile.All
                .Select(p => $"code {p.CodeName} / 0x{p.PmTableVersion:X}"));
            return new("new_smu", "需新 SMU 解码",
                $"SMU 平台与现有判据不匹配（{actual}；已收录 {expected}）。",
                "按新的 code name / PM 表版本补只读解码，再谈写入。", codeOk, pmOk, false, whitelisted);
        }

        if (!ecRead)
            return new("insufficient", "证据不足", "EC RAM 未读到，无法确认 0x29/0x2A/0x2B 的默认值。",
                "解决 EC 读取（管理员 / 原厂占用 / 采集权限）后重新采集。", true, true, false, whitelisted);

        var zero = nspl == 0 && nspt == 0 && nfpt == 0;
        if (!zero)
        {
            return new("new_ec", "需新 EC 映射",
                $"EC 覆盖字段当前不全为 0（0x29={nspl?.ToString() ?? "?"} / 0x2A={nspt?.ToString() ?? "?"} / 0x2B={nfpt?.ToString() ?? "?"}），"
                + "可能不是这套字段或当前档位带覆盖。",
                "对照 DSDT / 原厂行为逐档确认字段语义与 0 值哨兵。", true, true, false, whitelisted);
        }

        if (!whitelisted)
            return new("reusable", "可复用现有判据",
                "SMU 与 EC 字段都符合现有 Dragon Range 判据，但身份白名单未命中。",
                "补精确 CPU/主板/BIOS 白名单，并在真机跑应用/复位/重启重放。", true, true, true, false);

        return new("ready", "已适配", "已命中现有白名单，可直接做应用/复位/基线回归。",
            "无需适配，直接验证。", true, true, true, true);
    }

    /// <summary>
    /// 判定为「可复用现有判据」时，从采集到的 CPU / 主板 / BIOS 生成一段 power.amd_ppt 草稿，
    /// 方便作者粘进机型档案。**只写进采集包，不会写档案、不会启用写入**。
    /// </summary>
    public static void AttachSuggestedProfile(JsonObject verdict, JsonObject smu)
    {
        static string? Str(JsonObject o, string key)
            => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        var cpu = Str(smu, "cpu");
        var maker = Str(smu, "board_manufacturer");
        var product = Str(smu, "board_product");
        var bios = Str(smu, "bios_version");
        if (string.IsNullOrWhiteSpace(cpu) || string.IsNullOrWhiteSpace(maker)
            || string.IsNullOrWhiteSpace(product) || string.IsNullOrWhiteSpace(bios)) return;

        var protocol = Str(smu, "protocol");
        if (AmdSmuPmProfile.ForProtocol(protocol) is null)
            protocol = AmdSmuPmProfile.All[0].Protocol;
        verdict["suggested_amd_ppt"] = new JsonObject
        {
            ["protocol"] = protocol,
            ["write_path"] = "ec",
            ["cpu"] = cpu,
            ["board_manufacturer"] = maker,
            ["board_product"] = product,
            ["bios_version"] = bios,
        };
        verdict["suggested_amd_ppt_note"] =
            "可复制到机型档案 power 节；仍须作者复核并把档案标为 verified、补 calibrated_for，程序不会自动启用写入。";
    }

    /// <summary>
    /// 采集后段（原厂观察完成）再把三档 APMD 附到判定卡上。EC 字段的逐档值不在本次采样里，
    /// 文案必须说清「没采样」，不能让作者以为已经自动证明了字段语义。
    /// </summary>
    public static void AttachObservation(JsonObject verdict, JsonObject? observation)
    {
        var perf = observation?["guide_evidence"] is JsonObject ge ? ge["perf"] as JsonObject : null;
        var modes = new JsonObject();
        if (perf is not null)
        {
            foreach (var key in new[] { "office", "game", "beast" })
            {
                if (perf[key] is JsonObject m && m["apmd"] is JsonValue av
                    && av.TryGetValue<int>(out var apmd))
                    modes[key] = apmd;
            }
        }

        verdict["apmd_by_mode"] = modes;
        verdict["perf_modes_observed"] = modes.Count;
        verdict["observation_note"] = modes.Count > 0
            ? "已记录原厂三档的 APMD；EC 0x29/0x2A/0x2B 的逐档值本次未采样，需作者对照 DSDT 或实机逐档读取确认。"
            : "本次未观察到原厂三档切换（未开原厂或没走引导）；EC 功耗字段随档位变化仍需逐档确认。";
    }
}
