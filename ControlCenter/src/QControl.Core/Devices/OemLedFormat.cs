using System.Globalization;

namespace QControl.Core.Devices;

/// <summary>
/// 原厂 ControlCenter 灯效注册表值的编解码 —— **纯函数，不碰注册表、不碰 EC**。
///
/// 值形状（反编译 <c>MY_DATA_LED_GROUP.str_format</c> + 本机实测双向对齐）：
/// <code>
/// "12ff0000;12ff0000;1200FFFF;1200FFFF;1200FFFF"
///   │          │          │
///   │          │          └─ 段 3/4/5 = 键盘 1..3（daemon 的 LED1/LED2/LED3）
///   │          └──────────── 段 2 = TRUNK（整条灯带，原厂那套"神光同步"）
///   └─────────────────────── 段 1 = LOGO
/// </code>
/// 每段 8 个十六进制字符：<c>{dt3d:X2}{RRGGBB}</c>，
/// <c>dt3d = (effect &lt;&lt; 4) | level</c>（<c>12ff0000</c> = 常亮 / 高亮 / 纯红）。
///
/// 为什么单独抽出来：段顺序写错一位，daemon 就会把键盘染成 Logo 那个颜色，
/// 而且只在它下次启动时才看得见 —— 必须有单测把它钉住。
/// </summary>
public static class OemLedFormat
{
    // NL5 ControlCenter 3.0.0.36 MyScenario_reload_Click。AUDIO 对应 PowerSaving。
    // 固定按 LED1/2/3 地址解码，不能把办公档的零亮度当成缺省值。
    public static BacklightProfile? ResetProfile(string? device, string? mode, int[] addresses)
    {
        if (device != "quanta-nl5" || !addresses.Order().SequenceEqual(new[] { 3, 4, 5 })) return null;
        var raw = mode switch
        {
            "office" => "1000FFFF;1000FFFF;10FF0000;1000FF00;100000FF",
            "game" => "61FF0080;61FF0080;61FF0080;61FF0080;61FF0080",
            "custom" => string.Join(";", Enumerable.Repeat(FallbackSegment, SegmentCount)),
            "beast" => "12FF0000;12FF0000;12FF0000;12FF0000;12FF0000",
            _ => null,
        };
        return Parse(raw, [5, 4, 3]);
    }

    /// <summary>原厂值里的段数（LOGO / TRUNK / KB1..3）。</summary>
    public const int SegmentCount = 5;

    /// <summary>段 1 = LOGO 灯（EC 槽位 8）。</summary>
    public const int LogoSlot = 0;

    /// <summary>
    /// 段 2 = TRUNK —— 原厂 <c>REG_LED.TRUNK</c> = EC 槽位 7，也就是雷神 ZERO 机身后侧那条**尾灯**。
    /// （NL5 那代没有尾灯，这条灯带被当成"整条"用，所以旧注释写的是"整条灯带"。）
    /// </summary>
    public const int TrunkSlot = 1;

    /// <summary>原厂没写过时它自己的出厂值：常亮(1) / 50%(1) / 青色。</summary>
    public const string FallbackSegment = "1100FFFF";

    /// <summary>
    /// 档案 → 原厂 5 段值。
    ///
    /// <list type="bullet">
    /// <item><b>TRUNK</b>：**声明了独立尾灯**的机型（`profile.Tail` 有值）用它自己的颜色与灯效；
    ///   没有尾灯的机型（NL5 那代段 2 是"整条灯带"）才跟键盘主色走 ——
    ///   以前一律写键盘主色，在有尾灯的机器上等于"改键盘，尾灯跟着变色"（2026-12-04 报的 bug）。</item>
    /// <item><b>LOGO</b> 有档案色才覆盖，没有就保留 <paramref name="old"/> 里那一段
    ///   （没声明独立灯珠的机型不该被我们改）。</item>
    /// <item>每段自己的 <c>dt3d</c> 用那一路的灯效（<see cref="BacklightModes.EffectOf"/>）；
    ///   键盘三段按 <paramref name="profile"/> 里地址降序（本机 5/4/3 = A/B/C），
    ///   不足三段就重复最后一段（单区机型原厂只读段 3）。</item>
    /// </list>
    /// </summary>
    public static string Build(string? old, BacklightProfile profile)
    {
        var parts = (old ?? string.Empty).Split(';', StringSplitOptions.TrimEntries);
        var slot = new string[SegmentCount];
        for (var i = 0; i < slot.Length; i++)
            slot[i] = i < parts.Length && parts[i].Length > 0 ? parts[i] : FallbackSegment;

        var zones = profile.Zones.OrderByDescending(z => z.Addr).ToList();

        // dt3d 是**每条命令自己的**：灯效与亮度按地址各记一份（每段各存各的 dt3d）⇒ 逐段拼。
        string Hex(int[] rgb, int effect, int level)
            => $"{(byte)(((effect & 0x0F) << 4) | (level & 0x0F)):X2}{rgb[0]:X2}{rgb[1]:X2}{rgb[2]:X2}";
        string HexKb(int[] rgb) => Hex(rgb, profile.Effect, profile.Level);

        // 键盘没有分区的机型（ZERO NLZE 退路）：只有段 1（LOGO）与段 2（TRUNK/尾灯）可写，
        // 键盘三段原样保留 —— 那三条在这台机器上没有对应的灯。
        if (zones.Count == 0)
        {
            if (profile.Logo is { } onlyLogo)
                slot[LogoSlot] = Hex(onlyLogo, BacklightModes.EffectOf(profile, "logo"),
                                     BacklightModes.LevelOf(profile, "logo"));
            if (profile.Tail is { } onlyTail)
                slot[TrunkSlot] = Hex(onlyTail, BacklightModes.EffectOf(profile, "tail"),
                                      BacklightModes.LevelOf(profile, "tail"));
            return string.Join(';', slot);
        }

        slot[1] = profile.Tail is { } tail
            ? Hex(tail, BacklightModes.EffectOf(profile, "tail"),
                  BacklightModes.LevelOf(profile, "tail"))          // 真有尾灯：它自己的颜色，不跟键盘
            : HexKb(zones[0].Rgb);                                  // 没有尾灯：段 2 = 整条灯带，跟主色
        if (profile.Logo is { } logo)                           // 没有就保留原厂 LOGO 段
            slot[0] = Hex(logo, BacklightModes.EffectOf(profile, "logo"),
                          BacklightModes.LevelOf(profile, "logo"));

        for (var i = 0; i < 3; i++)
            slot[2 + i] = HexKb(zones[Math.Min(i, zones.Count - 1)].Rgb);

        return string.Join(';', slot);
    }

    /// <summary>
    /// 原厂 5 段值 → 档案。段 3/4/5 依次对应 <paramref name="addrs"/>（降序的键盘地址）；
    /// 段全 0（原厂没设过）的跳过，一条都解不出来 ⇒ null（调用方保持"缺档不凑"）。
    /// 亮度和灯效取第一段有效的 <c>dt3d</c>。
    /// </summary>
    public static BacklightProfile? Parse(string? raw, IReadOnlyList<int> addrs, int maxZones = 0)
    {
        if (string.IsNullOrWhiteSpace(raw) || addrs.Count == 0) return null;

        var parts = raw.Split(';', StringSplitOptions.TrimEntries);
        var zones = new List<(int Addr, int[] Rgb)>();
        int level = 2, effect = 1;

        for (var i = 0; i < 3 && i < addrs.Count; i++)
        {
            if (2 + i >= parts.Length) break;
            if (!uint.TryParse(parts[2 + i], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)
                || v == 0)
                continue;

            var dt3d = (int)((v >> 24) & 0xFF);
            if (zones.Count == 0)
            {
                level = dt3d & 0x0F;
                effect = (dt3d >> 4) & 0x0F;
            }

            zones.Add((addrs[i],
            [
                (int)((v >> 16) & 0xFF),
                (int)((v >> 8) & 0xFF),
                (int)(v & 0xFF),
            ]));

            if (maxZones > 0 && zones.Count >= maxZones) break;
        }

        if (zones.Count == 0) return null;
        return new BacklightProfile(Math.Clamp(level, 0, 2), Math.Clamp(effect, 0, 15), zones.ToArray());
    }

    /// <summary>
    /// 只取两路独立灯珠（段 1 = LOGO、段 2 = TRUNK/尾灯）的颜色，外加第一段有效的档位/灯效。
    ///
    /// 给"键盘没有分区、只有这两颗灯"的机型用：那台机器上原厂存的就是这两段，
    /// 读出来就能第一次就显示灯现在的颜色（EC 本身读不回）。
    /// 全是 0 的段当作"原厂没设过"，返回 null。
    /// </summary>
    public static (int[]? Logo, int[]? Tail, int? Level, int? Effect) LightsOf(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (null, null, null, null);

        var parts = raw.Split(';', StringSplitOptions.TrimEntries);

        int[]? Seg(int index)
        {
            if (index >= parts.Length) return null;
            if (!uint.TryParse(parts[index], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)
                || v == 0) return null;
            return [(int)((v >> 16) & 0xFF), (int)((v >> 8) & 0xFF), (int)(v & 0xFF)];
        }

        int? level = null, effect = null;
        foreach (var index in (int[])[LogoSlot, TrunkSlot, 2, 3, 4])
        {
            if (index >= parts.Length) continue;
            if (!uint.TryParse(parts[index], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v)
                || v == 0) continue;
            var dt3d = (int)((v >> 24) & 0xFF);
            level = dt3d & 0x0F;
            effect = (dt3d >> 4) & 0x0F;
            break;
        }

        return (Seg(LogoSlot), Seg(TrunkSlot), level, effect);
    }
}
