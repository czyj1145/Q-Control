using System.Text.Json.Nodes;

namespace QControl.Core.Power;

/// <summary>
/// SMU PM 表的只读字段探测结果。字段值按合理量程过滤，超出范围的单项为 null；
/// 只从表里的镜像/遥测关系定位，不代表可以回写任何一项。
/// </summary>
public readonly record struct AmdPmTableReading(
    string Family,
    double? PptLimitW, double? PptPowerW,
    double? TdcLimitA, double? TdcCurrentA,
    double? EdcLimitA, double? EdcCurrentA,
    double? ThermalLimitC,
    double? CpuVidV, double? CpuTelV)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["family"] = Family };
        void Put(string key, double? value)
        {
            if (value is { } v) o[key] = v;
        }
        Put("ppt_limit_w", PptLimitW);
        Put("ppt_power_w", PptPowerW);
        Put("tdc_limit_a", TdcLimitA);
        Put("tdc_current_a", TdcCurrentA);
        Put("edc_limit_a", EdcLimitA);
        Put("edc_current_a", EdcCurrentA);
        Put("thermal_limit_c", ThermalLimitC);
        Put("cpu_vid_v", CpuVidV);
        Put("cpu_tel_v", CpuTelV);
        return o;
    }
}

/// <summary>
/// AMD SMU PM 表的只读布局探测（不依赖 PM 表版本号，也不授予写入权限）。
///
/// Zen4 / Zen5：表头 [19] 是 VID、[20] 是封装功耗；后段遥测组与这两个值镜像一致
/// （[base] = VID、[base+3] = 功耗、[base+2] > 0）。PPT / TDC 限值固定在 2 / 8，热限值在 10；
/// EDC 紧跟在遥测组之后（base+15 / base+16），随型号变化，只能从镜像定位。
/// Zen3：先校验热限/温度（4/5 在 15–115 °C）、VID 限/值（10/11 在 0.2–1.6 V）、
/// PPT/TDC/EDC 为正；遥测组还须满足 TEL × 电流 ≈ 功耗（误差 0.5%）。
/// 任一条件不成立就判未识别，不猜字段。
/// </summary>
public static class AmdPmTableProbe
{
    /// <summary>PM 表基地址 4 字节对齐且不在低地址段才可信。</summary>
    public static bool IsUsableLocation(uint version, ulong address)
        => version != 0 && address >= 0x100000 && (address & 3) == 0;

    /// <summary>PawnIO PM 表每次返回 8 字节（两个小端 float）。</summary>
    public static float[] WordsToFloats(ReadOnlySpan<ulong> words)
    {
        var floats = new float[words.Length * 2];
        for (int i = 0; i < words.Length; i++)
        {
            floats[2 * i] = BitConverter.UInt32BitsToSingle(unchecked((uint)words[i]));
            floats[2 * i + 1] = BitConverter.UInt32BitsToSingle(unchecked((uint)(words[i] >> 32)));
        }
        return floats;
    }

    /// <summary>按表头特征探测布局；识别不出返回 null。</summary>
    public static AmdPmTableReading? Probe(ReadOnlySpan<float> table)
        => ProbeZen4(table) ?? ProbeZen3(table);

    private static AmdPmTableReading? ProbeZen4(ReadOnlySpan<float> t)
    {
        if (t.Length < 40) return null;
        float vidRef = t[19], pwrRef = t[20];
        if (!IsVolt(vidRef) || !IsPositivePower(pwrRef)) return null;

        int baseIdx = -1;
        for (int i = 24; i + 3 < t.Length && i < 200; i++)
        {
            if (t[i] == vidRef && t[i + 3] == pwrRef && t[i + 2] > 0)
            {
                baseIdx = i;
                break;
            }
        }
        if (baseIdx < 0 || baseIdx + 16 >= t.Length) return null;

        double? ppt = PowerLimit(t[2]);
        if (ppt is null) return null;

        return new AmdPmTableReading(
            "zen4",
            ppt, Power(t[3]),
            CurrentLimit(t[8]), Current(t[9]),
            CurrentLimit(t[baseIdx + 15]), Current(t[baseIdx + 16]),
            ThermalLimit(t[10]),
            Volt(t[baseIdx]), Volt(t[baseIdx + 1]));
    }

    private static AmdPmTableReading? ProbeZen3(ReadOnlySpan<float> t)
    {
        if (t.Length < 16) return null;
        if (!IsTemp(t[4]) || !IsTemp(t[5])) return null;
        if (!IsVolt(t[10]) || !IsVolt(t[11])) return null;
        if (!(t[1] > 0) || !(t[3] > 0) || !(t[9] > 0)) return null;

        float vidRef = t[11];
        int baseIdx = -1;
        for (int i = 12; i + 3 < t.Length && i < 200; i++)
        {
            if (t[i] != vidRef) continue;
            float tel = t[i + 1], current = t[i + 2], power = t[i + 3];
            if (!IsVolt(tel) || current <= 0 || power <= 0) continue;
            if (Math.Abs(tel * (double)current - power) <= power * 0.005) { baseIdx = i; break; }
        }
        if (baseIdx < 0) return null;

        double? ppt = PowerLimit(t[0]);
        if (ppt is null) return null;

        return new AmdPmTableReading(
            "zen3",
            ppt, Power(t[1]),
            CurrentLimit(t[2]), Current(t[3]),
            CurrentLimit(t[8]), Current(t[9]),
            ThermalLimit(t[4]),
            Volt(t[baseIdx]), Volt(t[baseIdx + 1]));
    }

    private static bool IsVolt(float v) => v is >= 0.20f and <= 1.60f;
    private static bool IsTemp(float v) => v is >= 15f and <= 115f;
    private static bool IsPositivePower(float v) => v is >= 0.1f and <= 1000f;

    private static double? PowerLimit(float v) => v is >= 1f and <= 1000f ? Math.Round((double)v, 2) : null;
    private static double? Power(float v) => v is >= 0f and <= 1000f ? Math.Round((double)v, 2) : null;
    private static double? CurrentLimit(float v) => v is >= 1f and <= 2000f ? Math.Round((double)v, 2) : null;
    private static double? Current(float v) => v is >= 0f and <= 2000f ? Math.Round((double)v, 2) : null;
    private static double? ThermalLimit(float v) => v is >= 50f and <= 125f ? Math.Round((double)v, 2) : null;
    private static double? Volt(float v) => IsVolt(v) ? Math.Round((double)v, 3) : null;
}
