namespace QControl.Core.Power;

/// <summary>
/// CPU 厂商。只用来回答一件事件：**这台机器的 CPU 是不是 Intel** ——
/// 因为功耗墙（MSR 0x610）与六路欠压（MSR 0x150）都是 Intel 专有语义，
/// 非 Intel 平台（典型是 AMD）连寄存器都不存在，界面上那两个块只能是灰的。
/// </summary>
public enum CpuVendor
{
    /// <summary>认不出来（拿不到注册表 / 名字也不认识）。不要猜成 Intel。</summary>
    Unknown,
    Intel,
    Amd,
    /// <summary>认得出不是 Intel，但也认不出是谁（高通 ARM64 之类）。</summary>
    Other,
}

/// <summary>
/// 厂商判定的**唯一口径**（2026-11-28）。
///
/// 数据源是注册表 `HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor\0\VendorIdentifier`：
/// Intel = `GenuineIntel`，AMD = `AuthenticAMD`。这是 CPUID 厂商串，比型号名稳
/// （型号名会被 OEM 改写，`AMD Ryzen 9 7945HX with Radeon Graphics` 这种前缀也不固定）。
/// 拿不到厂商串时回落到型号名，再判不出来就是 <see cref="CpuVendor.Unknown"/> ——
/// 宁可说"认不出"，也不要把一台 AMD 说成 Intel（那会让人以为只是驱动没装好）。
/// </summary>
public static class CpuVendors
{
    public static CpuVendor Classify(string? vendorIdentifier, string? name = null)
    {
        var id = vendorIdentifier?.Trim() ?? "";
        if (id.Contains("GenuineIntel", StringComparison.OrdinalIgnoreCase)) return CpuVendor.Intel;
        if (id.Contains("AuthenticAMD", StringComparison.OrdinalIgnoreCase)) return CpuVendor.Amd;
        if (id.Length > 0) return CpuVendor.Other;   // 有厂商串但不是这两家（ARM64 等）

        // 没有厂商串：只能看型号名
        var n = name?.Trim() ?? "";
        if (n.Length == 0) return CpuVendor.Unknown;
        if (n.Contains("Intel", StringComparison.OrdinalIgnoreCase)) return CpuVendor.Intel;
        if (n.Contains("AMD", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Ryzen", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Threadripper", StringComparison.OrdinalIgnoreCase)
            || n.Contains("EPYC", StringComparison.OrdinalIgnoreCase)
            || n.Contains("Athlon", StringComparison.OrdinalIgnoreCase)) return CpuVendor.Amd;
        return CpuVendor.Other;
    }

    /// <summary>回包 / 前端用的短串：`intel` / `amd` / `other`；认不出来给 null（不放假值）。</summary>
    public static string? ToWire(CpuVendor vendor) => vendor switch
    {
        CpuVendor.Intel => "intel",
        CpuVendor.Amd => "amd",
        CpuVendor.Other => "other",
        _ => null,
    };

    /// <summary>界面文案里怎么称呼它。</summary>
    public static string Display(CpuVendor vendor) => vendor switch
    {
        CpuVendor.Intel => "Intel",
        CpuVendor.Amd => "AMD",
        CpuVendor.Other => "非 Intel",
        _ => "未知厂商",
    };
}
