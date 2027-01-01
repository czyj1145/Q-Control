namespace QControl.Core.Lights;

public static class BacklightEffectSwitch
{
    public static bool IsLevelChange(bool wasEnabled, bool enabled) =>
        wasEnabled && enabled;

    private static bool IsG16Pro(string deviceId, string? product) =>
        deviceId == "quanta-nl5" && string.Equals(product?.Replace(" ", ""), "G16Pro", StringComparison.OrdinalIgnoreCase);

    // 本机亮度全局生效。校验保存的整张配色，避免把一次复合编辑误判成单独调亮度。
    public static bool CanUseMiddleZone(string deviceId, string? product, int level, int? effect,
        IReadOnlyList<(int Addr, int[] Rgb)> zones, Devices.BacklightProfile? saved)
    {
        if (!IsG16Pro(deviceId, product) || level is < 0 or > 2 || effect is not (1 or 3 or 6 or 7)
            || saved is null || saved.Effect != effect || saved.Zones.Length != 3 || zones.Count != 3)
            return false;
        foreach (var addr in new[] { 5, 4, 3 })
        {
            var rgb = zones.FirstOrDefault(z => z.Addr == addr).Rgb;
            var prior = saved.Zones.FirstOrDefault(z => z.Addr == addr).Rgb;
            if (rgb is not { Length: 3 } || prior is null || !rgb.SequenceEqual(prior)) return false;
        }
        return true;
    }

    // 原厂 EventLEDMode 只向 LED3 提交模式。任何分区的旧值不确定时走常规下发。
    public static bool CanUseRightZone(string deviceId, string? product, int level, int effect,
        IReadOnlyList<(int Addr, int[] Rgb)> zones,
        IReadOnlyDictionary<int, (int Color, int Level, int Effect)> cache)
    {
        if (!IsG16Pro(deviceId, product)
            || level is not (1 or 2) || effect is not (1 or 3 or 6 or 7)
            || zones.Count != 3 || !cache.TryGetValue(3, out var right)
            || right.Effect is not (1 or 3 or 6 or 7) || right.Effect == effect) return false;

        var mask = 0;
        foreach (var (addr, rgb) in zones)
        {
            if (addr is < 3 or > 5 || rgb.Length != 3 || rgb.Any(c => c is < 0 or > 255)
                || !cache.TryGetValue(addr, out var old) || old.Level != level || old.Effect != right.Effect
                || old.Color != ((rgb[0] << 16) | (rgb[1] << 8) | rgb[2])) return false;
            mask |= 1 << (addr - 3);
        }
        return mask == 7;
    }
}
