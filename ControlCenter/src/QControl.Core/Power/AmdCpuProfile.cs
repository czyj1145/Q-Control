using System.Text.Json.Nodes;

namespace QControl.Core.Power;

/// <summary>
/// 一套 AMD CPU 功耗配置：SPL(STAPM) / sPPT(Slow) / fPPT(Fast)，整瓦。
/// 三个字段必须同时存在；null 配置表示该套不覆盖，由固件默认值接管。
/// 只接受实测过的 15–95 W 范围与 sPPT ≤ fPPT；不用于保存原厂 &gt;95 W 的默认值。
/// </summary>
public sealed record AmdCpuProfile(int SplW, int SpptW, int FpptW)
{
    public const int MinW = 15, SplMaxW = 95, SpptMaxW = 95, NormalFpptMaxW = 108, HardFpptMaxW = 120;

    public static bool Valid(int spl, int sppt, int fppt)
        => spl is >= MinW and <= SplMaxW && sppt is >= MinW and <= SpptMaxW
           && fppt is >= MinW and <= HardFpptMaxW && sppt <= fppt;

    public static bool AboveNormalFppt(int fppt) => fppt > NormalFpptMaxW;

    /// <summary>
    /// 把本机 SMU 读到的固件限值（整瓦）转成可保存的配置：超出界面量程的按上限收
    /// （如 9850HX 狂暴档实测 100/100/108 ⇒ 95/95/108），不合理（非正、sPPT &gt; fPPT）⇒ null。
    /// 只用于初始值填充，不参与写入校验。
    /// </summary>
    public static AmdCpuProfile? FromFirmware(int spl, int sppt, int fppt)
    {
        if (spl < 1 || sppt < 1 || fppt < 1 || fppt > 300 || sppt > fppt) return null;
        var s = Math.Clamp(spl, MinW, SplMaxW);
        var p = Math.Clamp(sppt, MinW, SpptMaxW);
        var f = Math.Clamp(fppt, MinW, NormalFpptMaxW);
        p = Math.Min(p, f);
        return Valid(s, p, f) ? new(s, p, f) : null;
    }

    /// <summary>解析一份固件读数 JSON（spl_w / sppt_w / fppt_w 整瓦）并按 <see cref="FromFirmware"/> 收上限。</summary>
    public static AmdCpuProfile? ParseFirmware(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        int? Get(string name)
        {
            if (o[name] is not JsonValue v) return null;
            return v.TryGetValue<int>(out var x) ? x : v.TryGetValue<double>(out var d)
                && d == Math.Truncate(d) && d is >= int.MinValue and <= int.MaxValue ? (int)d : null;
        }
        if (Get("spl_w") is not { } spl || Get("sppt_w") is not { } sppt || Get("fppt_w") is not { } fppt)
            return null;
        return FromFirmware(spl, sppt, fppt);
    }

    public static AmdCpuProfile? Parse(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        int? Get(string name)
        {
            if (o[name] is not JsonValue v) return null;
            return v.TryGetValue<int>(out var x) ? x : v.TryGetValue<double>(out var d)
                && d == Math.Truncate(d) && d is >= int.MinValue and <= int.MaxValue ? (int)d : null;
        }
        if (Get("spl_w") is not { } spl || Get("sppt_w") is not { } sppt || Get("fppt_w") is not { } fppt)
            return null;
        return Valid(spl, sppt, fppt) ? new(spl, sppt, fppt) : null;
    }

    public JsonObject ToJson() => new()
    {
        ["spl_w"] = SplW, ["sppt_w"] = SpptW, ["fppt_w"] = FpptW
    };

    /// <summary>
    /// 从机型档案的 <c>power.amd_ppt_by_mode[档]</c> 取该档固件默认功耗。
    /// 档位键：<c>beast</c> / <c>game</c> / <c>office</c>；缺项或写坏 ⇒ null（不猜）。
    /// </summary>
    public static AmdCpuProfile? ParseMode(JsonNode? power, string? modeKey)
    {
        if (power is not JsonObject p || string.IsNullOrEmpty(modeKey)) return null;
        if (p["amd_ppt_by_mode"] is not JsonObject modes) return null;
        return Parse(modes[modeKey]);
    }

    /// <summary>EC 性能档 APMD → 系统模式键（0 狂暴 / 1 游戏 / 2 办公，与 0x0300 同值）。</summary>
    public static string? ModeKeyForApmd(int apmd)
        => apmd switch { 0 => "beast", 1 => "game", 2 => "office", _ => null };

    public string Summary() => $"SPL {SplW} / sPPT {SpptW} / fPPT {FpptW} W";
}
