using System.Text.Json.Nodes;

namespace QControl.Core.Devices;

/// <summary>
/// 机型显示名：把**本机实测身份**拼进名字里，而不是永远只写「未适配的广达机型（通用）」
/// /「广达 NL5」/「未识别的机型」—— 用户看不到自己是什么机器，报障时也说不清。
///
/// <para>
/// 两档，判据不同（别混）：
/// <list type="bullet">
///   <item><b>未适配机型</b>（档案写了 <c>name_from_ident: true</c>）：名字**整个**来自身份，
///         「MECHREVO GM6PQ（未适配）」。取字段优先级：板号 → 型号 → BIOS 版本里的型号码，厂商名前置。</item>
///   <item><b>已验证且确认过型号名</b>（<c>calibrated_for</c> 命中，见 <see cref="WithMachine"/>）：
///         档案名照旧当主体，后面挂一个括注本机型号 —— 「广达 NL5（G16 Pro）」。
///         同一份档案被多个牌子的同模具机型认领（七彩虹 G16 Pro / 神舟 战神 T10 Pro 都落
///         quanta-nl5）时，靠这个括注区分是哪台；型号名与档案名重复就不拼。</item>
/// </list>
/// </para>
/// <para>
/// 只靠模具码 / 板号**家族式**命中的机器不加括注：那种情况名字没确认过，
/// 把一台隐星 G15 标成「广达 NL5（G15）」之外的任何具体型号都是编的（2026-12-08）。
/// </para>
/// <para>
/// SMBIOS 的 <c>SystemProductName</c> 常被 OEM 整批填成营销名（本机三处都是 "G16 Pro"），
/// 板号更接近模具事实（`NLXB` / `GM6PQ`）；两个都是占位符时才去 BIOS 串里挖形如 `GM6PQ` 的 token。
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

    /// <summary>
    /// 已验证 ∧ 型号名确认过（`calibrated_for` 命中）的机器：档案名后面挂一个括注本机型号。
    ///
    /// <para>
    /// 「广达 NL5」+「G16 Pro」⇒「广达 NL5（G16 Pro）」，同模具换牌子的两台机器在顶栏、
    /// 关于页、采集报告里就能分出是哪台。主体仍是档案名（标定结论），只是多了"这台是谁"。
    /// </para>
    /// <para>
    /// 型号名与档案名重复就不拼（「雷神 ZERO」+「ZERO」保持原样），不制造
    /// 「雷神 ZERO（ZERO）」这种噪音。占位符（`To be filled by O.E.M.` / `Default string`）
    /// 当没填，退回板号、再退回 BIOS 里的型号码；都没有就原样返回。
    /// </para>
    /// <para>
    /// ⚠️ 这里**型号名优先**，与 <see cref="Compose"/> 的板号优先不同：那边问"这是哪条模具"
    /// （未知机型只能靠板号认），这里问"这是哪个型号"（板号 `NLZE` 对用户没有意义，
    /// 而且同一条板号会横跨多个型号 —— 猎刃16 / ZERO / G16 Pro 都是 NLZD/NLZE）。
    /// </para>
    /// <para>
    /// <paramref name="aliases"/> 是档案里的 `display_names`（正则 → 展示名）：SMBIOS 只写
    /// `G16 Pro`，而用户认的是「隐星G16 Pro」（隐星是七彩虹给这条产品线的系列名，BIOS 里没有）。
    /// 补的只是**系列前缀**，主体仍是 SMBIOS 报的型号 —— 档案没声明就照原样显示，不猜。
    /// </para>
    /// </summary>
    public static string WithMachine(string baseName, JsonObject ident, JsonObject? aliases = null)
    {
        var tag = Clean(ident, "system_product");
        if (tag.Length == 0) tag = Clean(ident, "board_product");
        if (tag.Length == 0) tag = MoldCodeIn(Text(ident, "bios_version"));
        if (tag.Length == 0) return baseName;

        tag = Alias(tag, aliases);

        // 比"折叠空白 + 转小写"后的串：`猎刃 16` 与 `猎刃16` 是同一个名字。
        if (Squash(baseName).Contains(Squash(tag), StringComparison.Ordinal)) return baseName;

        return baseName + "（" + tag + "）";
    }

    /// <summary>
    /// 档案 `display_names` 里的展示名：键是**正则**（与 `match` 同一套写法、忽略大小写），
    /// 值是原样显示的字串。按声明顺序取第一条命中的；没有就返回 tag 本身。
    /// 写坏的正则当没写（一条都不命中），不让它把显示名搞崩。
    /// </summary>
    private static string Alias(string tag, JsonObject? aliases)
    {
        if (aliases is null || aliases.Count == 0) return tag;

        foreach (var (pattern, node) in aliases)
        {
            if (node is not JsonValue v || !v.TryGetValue<string>(out var label) || label.Length == 0)
                continue;
            try
            {
                if (System.Text.RegularExpressions.Regex.IsMatch(tag, pattern,
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    return label;
            }
            catch
            {
                // 正则写错：跳过这条，别把整个显示名带崩（档案是手改的）
            }
        }
        return tag;
    }

    private static string Squash(string s)
    {
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (var c in s)
            if (!char.IsWhiteSpace(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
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
