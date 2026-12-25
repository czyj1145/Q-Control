namespace QControl.Hal.PawnIo;

/// <summary>
/// 官方 PawnIO <c>Nvidia.bin</c> 两路 ioctl 输出的纯解码（不碰 Windows API，单测直接链接本文件）。
///
/// 字段布局来自 <c>Nvidia.p</c>（PawnIO.Modules 0.2.12）：
/// <list type="bullet">
/// <item><c>ioctl_read_thermal_registers</c>（in 3 / out 6）：6 个 DWORD，
///   channel 0 是 HWMonitor 显示的热点；要求 bit30 有效，温度 = <c>(raw &amp; 0xFFFF) / 256.0</c>。</item>
/// <item><c>ioctl_read_memory_temperatures</c>（in 3 / out 50）：
///   <c>out[0]</c>=topology、<c>out[1]</c>=传感器数、<c>out[2..49]</c>=逐路整数摄氏度，
///   不可用位置是 <c>INT32_MIN</c>（64 位输出里为 <c>0xFFFFFFFF80000000</c>）。</item>
/// </list>
/// 解码失败一律返回 null，由上层整键隐藏，绝不给 0 或占位。
/// </summary>
internal static class GpuThermalDecode
{
    internal const ulong ThermalValidBit = 1UL << 30;
    internal const ulong MemTempUnavailable = 0x80000000UL;
    internal const double MaxPlausibleC = 125.0;

    internal static double? Hotspot(ulong[] o)
    {
        if (o.Length < 1) return null;
        var raw = o[0];
        if ((raw & ThermalValidBit) == 0) return null;
        var t = (raw & 0xFFFF) / 256.0;
        return t is > 0 and <= MaxPlausibleC ? Math.Round(t, 1) : null;
    }

    internal static double? MemTemp(ulong[] o)
    {
        // out[0] = topology, out[1] = sensor count, out[2..49] = 逐路温度
        double? max = null;
        for (var i = 2; i < o.Length; i++)
        {
            var low = o[i] & 0xFFFFFFFFUL;
            if (low == MemTempUnavailable) continue;
            var t = (int)low;
            if (t <= 0 || t > MaxPlausibleC) continue;
            max = max is null ? t : Math.Max(max.Value, t);
        }
        return max;
    }
}
