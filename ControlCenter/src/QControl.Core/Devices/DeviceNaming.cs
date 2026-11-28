using System.Text.Json.Nodes;

namespace QControl.Core.Devices;

/// <summary>
/// 未适配机型的显示名：把**本机实测身份**拼进机型名，而不是永远只写
/// 「未适配的广达机型（通用）」/「未识别的机型」—— 用户看不到自己是什么机器，
/// 报障时也说不清（2026-11-28 用户要求）。
///
/// <para>
/// 只在档案写了 <c>name_from_ident: true</c> 时生效（目前是 `quanta-gmwmi-generic`
/// 与 `device.unsupported.json`）。已标定的档案不动：它们的名字是标定结论
/// （「广达 NL5」），不该被 SMBIOS 的营销名盖掉。
/// </para>
/// <para>
/// 取字段的优先级：**板号 → 型号 → BIOS 版本里的型号码**，厂商名前置。
/// SMBIOS 的 <c>SystemProductName</c> 常被 OEM 整批填成营销名（本机三处都是
/// "G16 Pro"），板号更接近模具事实（`NLXB` / `GM6PQ`）；两个都是占位符时才去
/// BIOS 串里挖形如 `GM6PQ` 的 token。
/// </para>
/// <para>
/// 一个可用字段都没有 ⇒ **原样返回档案名**。宁可显示「通用」，也不编一个名字出来。
/// </para>
/// </summary>
public static class DeviceNaming
{
    /// <summary>
    /// 被 OEM 当"没填"用的占位串（大小写不敏感）。这些出现时**当没填**——
    /// 显示「To be filled by O.E.M.（未适配）」等于没给信息，还会让人以为识别出了什么。
    /// </summary>
    private static readonly HashSet<string> Placeholders = new(StringComparer.OrdinalIgnoreCase)
    {
        "to be filled by o.e.m.", "to be filled by o.e.m", "to be filled by oem",
        "default string", "system product name", "system manufacturer", "system version",
        "base board product", "base board manufacturer", "baseboard product",
        "not available", "not applicable", "not specified", "unknown", "none", "n/a", "na",
        "oem", "o.e.m.", "chassis serial number",
    };

    /// <summary>
    /// 组显示名。<paramref name="baseName"/> 是档案里的 `name`，身份一个都用不上时原样返回。
    /// </summary>
    /// <param name="suffix">
    /// 括在后缀上的结论（档案 `name_suffix`，缺省「（未适配）」）。
    /// 「未适配」= 认得出是广达家族但没标定；「未识别」= 连家族都不确定。
    /// </param>
    public static string Compose(string baseName, JsonObject ident, string suffix = "（未适配）")
    {
        var vendor = Clean(ident, "system_vendor");
        var product = Clean(ident, "system_product");
        var board = Clean(ident, "board_product");

        var tag = board.Length > 0 ? board
                : product.Length > 0 ? product
                : MoldCodeIn(Text(ident, "bios_version"));

        if (tag.Length == 0)
            return vendor.Length > 0 ? vendor + suffix : baseName;

        // 品牌已在型号串里（"COLORFUL G16 Pro" 这种）就不重复拼
        return Join(vendor, tag) + suffix;
    }

    private static string Clean(JsonObject ident, string key)
    {
        var s = Text(ident, key).Trim();
        return s.Length == 0 || Placeholders.Contains(s) ? "" : s;
    }

    private static string Text(JsonObject ident, string key)
        => ident[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static string Join(string a, string b)
    {
        if (b.Length == 0) return a;
        if (a.Length == 0) return b;
        if (b.Contains(a, StringComparison.OrdinalIgnoreCase)) return b;
        if (a.Contains(b, StringComparison.OrdinalIgnoreCase)) return a;
        return a + " " + b;
    }

    /// <summary>
    /// BIOS 版本串里形如 `GM6PQ` / `NLXB` / `DP241` 的 token（与原厂项目号同形状：
    /// 3~6 位、首字符字母、全大写字母数字）。可能是模具码，也可能只是 BIOS 代号 ——
    /// 只在前两个字段都不可用时才拿它兜底，且明说"参考"。
    /// </summary>
    private static string MoldCodeIn(string bios)
    {
        if (bios.Length == 0) return "";

        foreach (var token in bios.Split([' ', '_', '-', '/', '\\', ',', ';', '(', ')', '+'],
                                         StringSplitOptions.RemoveEmptyEntries))
        {
            if (token.Length is < 3 or > 6) continue;
            if (!char.IsAsciiLetterUpper(token[0])) continue;
            if (!token.All(c => char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c))) continue;
            return token;
        }
        return "";
    }
}
