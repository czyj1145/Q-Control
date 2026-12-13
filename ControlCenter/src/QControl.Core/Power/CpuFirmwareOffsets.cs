namespace QControl.Core.Power;

/// <summary>
/// 本次开机**固件（BIOS / XTU）写进 MSR 0x150 的六路偏移**（mV）—— 我们的「不偏移」要回到它。
///
/// 为什么要有这份基线：0 mV 不是"什么都不设"，而是一个真实的写入值。用户在 BIOS 里设了
/// -50 mV 时，固件开机就把它写进 0x150；我们再发一个 0 就是把这 -50 抹掉（电压升高、
/// 温度上去），而 BIOS 里的设置本身没变，重启后才会被固件重新写回来 —— 于是只要软件开着
/// 总开关，就变成"每次开机都清一遍"。2026-12-13 用户问的就是这条。
///
/// 采集时机（见 `CpuPowerBoot.CaptureFirmwareOffsets`）：**本次开机第一次启动**、ThrottleStop
/// 没在跑、六路都读得到。同一开机的第二次启动一定不采 —— 那时寄存器里可能已经是
/// 我们自己重放进去的值，把它当"固件值"比没有更糟（同 `BootSession` 的口径）。
///
/// 每一路都可能 null（那一拍没读到）：null = 不知道，写入侧就不动那一路。
/// </summary>
public readonly record struct CpuFirmwareOffsets(
    int? Core, int? Cache, int? Gt, int? GtUnslice, int? Sa, int? ECache)
{
    /// <summary>一路都不知道（= 没有基线）。</summary>
    public bool IsEmpty
        => Core is null && Cache is null && Gt is null
           && GtUnslice is null && Sa is null && ECache is null;
}
