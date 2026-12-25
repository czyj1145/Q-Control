namespace QControl.Hal.Nvml;

/// <summary>
/// NVAPI 私有热通道（<c>0x65FE3AAD</c>）输出的纯解码（不碰 Windows API，单测直接链接本文件）。
///
/// 这里的 <c>temps</c> 是 32 路 Q8.8 定点摄氏度（<c>raw / 256.0</c>），来自
/// <c>NvApiThermals</c>（version + mask + 32 字节保留 + temps[32]）；早期 40 槽位数组
/// 的前 8 个 int 是保留字，所以旧 <c>values[9]</c> 对应这里的 <c>temps[1]</c>。
///
/// <para>开源依据：</para>
/// <list type="bullet">
/// <item>LACT <c>nvapi.rs</c>：<c>0x0BC8163D</c> 的 <c>primary_channel_idx[1]</c> 定位 hotspot，
///       <c>0x65FE3AAD</c> 读 <c> temps[channel] / 256</c>，过滤 <c>0 &lt; v &lt; 255</c>；</item>
/// <item>MangoHud PR #2128 / #2241：Ampere（GA107）与 Ada（AD102）上 hotspot 为 <c>temps[1]</c>，
///       与 BAR0 MMIO 和 LACT 交叉核实；Blackwell 的热通道被锁，不能走这条路径。</item>
/// </list>
///
/// 解码失败一律返回 null，由上层整键隐藏，绝不给 0 或 255 顶替。
/// </summary>
internal static class NvApiHotspotDecode
{
    /// <summary>驱动不支持通道元数据时，Ampere / Ada 上 hotspot 的槽位（旧数组 values[9]）。</summary>
    internal const int LegacyHotspotChannel = 1;

    /// <summary>Blackwell 门控哨兵所在槽位：GB203 上 <c>primary_channel_idx[1] = 0</c>，该路恒为 255 ℃。</summary>
    internal const int GatedSentinelIndex = 0;

    internal const int FixedPointScale = 256;
    internal const int GatedSentinel = 0xFF00;
    internal const double MaxPlausibleC = 125.0;

    internal static double? Hotspot(int[] temps, int channel = LegacyHotspotChannel)
    {
        if (temps is null || channel < 0 || channel >= temps.Length) return null;
        // Blackwell 上通道 0 被锁成 0xFF00；此时即使元数据指向 0 也不得当成热点。
        if (temps.Length > GatedSentinelIndex && temps[GatedSentinelIndex] == GatedSentinel)
            return null;
        return Decode(temps[channel]);
    }

    internal static double? Decode(int raw)
    {
        // 0xFF00 / 256 = 255 ℃：无效哨兵，不是温度
        if (raw == GatedSentinel) return null;
        var t = raw / (double)FixedPointScale;
        return t is > 0 and <= MaxPlausibleC ? Math.Round(t, 1) : null;
    }
}
