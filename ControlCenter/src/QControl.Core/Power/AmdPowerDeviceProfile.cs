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

    /// <summary>从机型档案的 <c>power</c> 节解析；缺项 / 写坏 / 未知写入路径 ⇒ null。</summary>
    public static AmdPowerDeviceProfile? FromPower(JsonNode? power)
    {
        if (power is not JsonObject p || p[ConfigKey] is not JsonObject a) return null;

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

        return new(cpu, maker, product, bios, path, protocol);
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
