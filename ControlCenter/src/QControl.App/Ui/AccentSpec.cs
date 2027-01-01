namespace QControl.App.Ui;

/// <summary>
/// 主题色 token 解析与自定义色派生 —— **不含任何 WPF 类型**（托盘菜单/后端与界面共用）。
///
/// <c>presets.ui.accent</c> 现在有两种值：预设 key（default / endfield / …）或
/// <c>#RRGGBB</c> 自定义色。整条链路（UiTheme、UiPalette、TrayPalette、设置页落盘）
/// 都走这里归一，非法值一律回退 <see cref="Default"/>，不产生半套配色。
///
/// 自定义色只决定强调色与数据系列色，底板/文字/描边沿用默认深浅两套中性色 ——
/// 改色不该把花费很久调出来的可读性一起改掉。强调色按明暗做必要亮度夹紧：
/// 暗底上太黑会看不见，亮底上太白会看不见；用户选的主色在可读范围内原样保留。
/// </summary>
internal static class AccentSpec
{
    public const string Default = "default";
    public const string CustomKey = "custom";

    /// <summary>把配置里的 token 归一为预设 key 或大写 <c>#RRGGBB</c>；非法一律 default。</summary>
    public static string Normalize(string? token)
        => TryNormalize(token, out var normalized) ? normalized : Default;

    /// <summary>严格校验并归一：只认预设 key 或 6 位十六进制，非法值供落盘处直接拒绝。</summary>
    public static bool TryNormalize(string? token, out string normalized)
    {
        normalized = Default;
        if (string.IsNullOrWhiteSpace(token)) return false;
        var s = token.Trim();
        if (TryHex(s, out var hex)) { normalized = hex; return true; }
        foreach (var preset in UiPalette.Presets)
            if (string.Equals(preset.Key, s, StringComparison.OrdinalIgnoreCase))
            {
                normalized = preset.Key;
                return true;
            }
        return false;
    }

    /// <summary>严格解析 6 位十六进制（可带 #），归一为大写 <c>#RRGGBB</c>。</summary>
    public static bool TryHex(string? raw, out string hex)
    {
        hex = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        var s = raw.Trim();
        if (s.StartsWith('#')) s = s[1..];
        if (s.Length != 6) return false;
        foreach (var c in s)
            if (!Uri.IsHexDigit(c)) return false;
        hex = "#" + s.ToUpperInvariant();
        return true;
    }

    public static string Hex(Rgb c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static Rgb? CustomRgb(string? token) => TryHex(token, out var hex) ? Rgb.Hex(hex) : null;

    public static bool IsCustom(string? token) => CustomRgb(token) is not null;

    /// <summary>任意 token → 暗/亮方案；default 返回 null（沿用基础配色）。</summary>
    public static UiPalette.Scheme? Scheme(string? token, bool light)
    {
        var normalized = Normalize(token);
        if (CustomScheme(normalized, light) is { } custom) return custom;
        if (normalized == Default) return null;
        var preset = UiPalette.Presets.FirstOrDefault(p => p.Key == normalized);
        return light ? preset?.Day : preset?.Night;
    }

    /// <summary>从用户选的 #RRGGBB 派生整套方案；非自定义色返回 null。</summary>
    public static UiPalette.Scheme? CustomScheme(string? token, bool light)
    {
        if (CustomRgb(token) is not { } rgb) return null;
        var (h, s, l) = ToHsl(rgb);
        // 主色只做可读性夹紧，不改色相/饱和度 —— 用户点的是什么就是什么。
        var inkL = light ? Math.Clamp(l, 0.24, 0.46) : Math.Clamp(l, 0.62, 0.78);
        var fillL = light ? Math.Clamp(inkL, 0.28, 0.48) : Math.Clamp(inkL, 0.60, 0.72);
        var ink = Hex(FromHsl(h, s, inkL));
        var fill = Hex(FromHsl(h, s, fillL));
        // 渐变末端与图表色在色相上错开，灰主色也给一点彩度，保证数据系列能分清。
        var sideS = Math.Max(s, 0.25);
        var secondary = Hex(FromHsl(h + 38, sideS, light ? Math.Clamp(inkL + 0.04, 0.32, 0.52) : Math.Clamp(inkL + 0.03, 0.62, 0.80)));
        var chart = Hex(FromHsl(h - 75, sideS, light ? 0.36 : 0.66));
        var detail = Hex(FromHsl(h + 125, sideS, light ? 0.38 : 0.68));
        return light
            ? new UiPalette.Scheme(ink, fill, secondary, chart, detail,
                "#dce2ee", "#f4f7fc", "#e3e9f3", "#edf1f8", "#f0f4fa", "#bfc8d9", "#1b2230", "#3b4553")
            : new UiPalette.Scheme(ink, fill, secondary, chart, detail,
                "#101114", "#202226", "#2B2E34", "#191B1F", "#17191D", "#393D45", "#F0F2F5", "#B2B8C2");
    }

    /// <summary>
    /// 渐变按钮上的文字取黑还是白：按两个渐变端里**较差**的对比度选，
    /// 保证整条渐变上都能读清（浅色系自动配深字，深色系自动配白字）。
    /// </summary>
    public static string ReadableInk(Rgb a, Rgb b)
    {
        var dark = Rgb.Hex("#0b0d12");
        var light = Rgb.Hex("#ffffff");
        var darkMin = Math.Min(Contrast(a, dark), Contrast(b, dark));
        var lightMin = Math.Min(Contrast(a, light), Contrast(b, light));
        return darkMin >= lightMin ? "#0b0d12" : "#ffffff";
    }

    private static double Contrast(Rgb a, Rgb b)
    {
        var la = Luminance(a);
        var lb = Luminance(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double Luminance(Rgb c)
    {
        static double Ch(byte v)
        {
            var x = v / 255.0;
            return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Ch(c.R) + 0.7152 * Ch(c.G) + 0.0722 * Ch(c.B);
    }

    private static (double H, double S, double L) ToHsl(Rgb c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0;
        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var l = (max + min) / 2;
        var d = max - min;
        if (d <= 1e-9) return (0, 0, l);
        var s = l > 0.5 ? d / (2 - max - min) : d / (max + min);
        var h = max == r ? (g - b) / d + (g < b ? 6 : 0)
               : max == g ? (b - r) / d + 2
               : (r - g) / d + 4;
        return (h * 60, s, l);
    }

    private static Rgb FromHsl(double h, double s, double l)
    {
        h = ((h % 360) + 360) % 360;
        s = Math.Clamp(s, 0, 1);
        l = Math.Clamp(l, 0, 1);
        var c = (1 - Math.Abs(2 * l - 1)) * s;
        var x = c * (1 - Math.Abs((h / 60) % 2 - 1));
        var m = l - c / 2;
        double r = 0, g = 0, b = 0;
        switch ((int)(h / 60))
        {
            case 0: r = c; g = x; break;
            case 1: r = x; g = c; break;
            case 2: g = c; b = x; break;
            case 3: g = x; b = c; break;
            case 4: r = x; b = c; break;
            default: r = c; b = x; break;
        }
        return new Rgb(
            (byte)Math.Round((r + m) * 255),
            (byte)Math.Round((g + m) * 255),
            (byte)Math.Round((b + m) * 255));
    }
}
