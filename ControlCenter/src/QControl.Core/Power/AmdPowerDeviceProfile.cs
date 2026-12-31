using System.Text.Json.Nodes;

namespace QControl.Core.Power;

/// <summary>Write path selected only by an exact, calibrated AMD platform identity.</summary>
public enum AmdPowerWritePath { None, Ec, Smu }

/// <summary>
/// AMD 功耗写入白名单的一条记录，来自机型档案的 <c>power.amd_ppt</c>。
///
/// 2026-12-18 起从代码搬到档案：同一协议的机型只需在档案里写清
/// CPU / 主板厂 / 板名 / BIOS 与协议版本，不必再改 C# 重编译。
/// ⚠️ 当前只支持 <see cref="Dp118EcProtocol"/>（DP118 EC 0x29/0x2A/0x2B + SMU PM 表回读）；
///    别的 EC 字段或 PM 表版本不是改这个 JSON 就能支持，仍需先标定新协议。
/// </summary>
public sealed record AmdPowerDeviceProfile(
    string Cpu, string BoardManufacturer, string BoardProduct, string BiosVersion,
    AmdPowerWritePath WritePath, string Protocol)
{
    public const string ConfigKey = "amd_ppt";
    public const string Dp118EcProtocol = "dp118-ec-v1";
    public const string Dp113EcProtocol = "dp113-ec-v1";

    /// <summary>
    /// 可选：该变体**实测**的按档固件默认功耗（<c>ppt_by_mode</c>，键 <c>beast</c> / <c>game</c> / <c>office</c>，
    /// 值 <c>spl_w</c> / <c>sppt_w</c> / <c>fppt_w</c>，原始读数，可 &gt;95 W）。与整机共用的
    /// <c>power.amd_ppt_by_mode</c> 区分：同型号不同 CPU / BIOS 的固件默认不同，优先用变体这一份。
    /// </summary>
    public JsonObject? PptByMode { get; init; }

    /// <summary>该变体在该档位的实测固件默认功耗（超量程按可写上限收）；没写 / 写坏 ⇒ null。</summary>
    public AmdCpuProfile? DefaultsForMode(string? modeKey)
        => modeKey is { Length: > 0 } && PptByMode?[modeKey] is { } node
            ? AmdCpuProfile.ParseFirmware(node)
            : null;

    /// <summary>从机型档案的 <c>power</c> 节解析第一条白名单；缺项 / 写坏 / 未知写入路径 ⇒ null。</summary>
    public static AmdPowerDeviceProfile? FromPower(JsonNode? power)
        => AllFromPower(power).FirstOrDefault();

    /// <summary>
    /// 解析全部白名单条目。<c>power.amd_ppt</c> 既支持单个对象（旧档案），
    /// 也支持数组（同一机型多个 CPU / BIOS 变体，如 R16 Pro 的 8745HX/DP118 与 9850HX/DP113）。
    /// 数组里写坏的条目逐条跳过，不影响其它条目。
    /// </summary>
    public static IReadOnlyList<AmdPowerDeviceProfile> AllFromPower(JsonNode? power)
    {
        if (power is not JsonObject p || p[ConfigKey] is not { } node) return [];
        if (node is JsonObject one) return Parse(one) is { } parsed ? [parsed] : [];
        if (node is JsonArray arr)
        {
            var list = new List<AmdPowerDeviceProfile>();
            foreach (var item in arr)
                if (item is JsonObject o && Parse(o) is { } parsed) list.Add(parsed);
            return list;
        }
        return [];
    }

    private static AmdPowerDeviceProfile? Parse(JsonObject a)
    {
        var protocol = Str(a["protocol"])?.Trim();
        var path = Str(a["write_path"])?.Trim().ToLowerInvariant() switch
        {
            "ec" => AmdPowerWritePath.Ec,
            "smu" => AmdPowerWritePath.Smu,
            _ => AmdPowerWritePath.None,
        };
        var cpu = Str(a["cpu"])?.Trim();
        var maker = Str(a["board_manufacturer"])?.Trim();
        var product = Str(a["board_product"])?.Trim();
        var bios = Str(a["bios_version"])?.Trim();

        if (protocol is not { Length: > 0 } || path == AmdPowerWritePath.None
            || cpu is not { Length: > 0 } || maker is not { Length: > 0 }
            || product is not { Length: > 0 } || bios is not { Length: > 0 })
            return null;

        return new(cpu, maker, product, bios, path, protocol)
        {
            PptByMode = a["ppt_by_mode"] as JsonObject,
        };
    }

    /// <summary>本机 CPU / 主板 / BIOS 是否精确命中这条白名单（CPU 沿用包含匹配）。</summary>
    public bool Matches(string? cpu, string? boardManufacturer, string? boardProduct, string? biosVersion)
        => cpu?.Contains(Cpu, StringComparison.OrdinalIgnoreCase) == true
           && string.Equals(boardManufacturer?.Trim(), BoardManufacturer, StringComparison.OrdinalIgnoreCase)
           && string.Equals(boardProduct?.Trim(), BoardProduct, StringComparison.OrdinalIgnoreCase)
           && string.Equals(biosVersion?.Trim(), BiosVersion, StringComparison.OrdinalIgnoreCase);

    private static string? Str(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
