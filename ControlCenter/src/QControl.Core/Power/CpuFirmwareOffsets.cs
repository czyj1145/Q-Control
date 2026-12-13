namespace QControl.Core.Power;

/// <summary>
/// 本次开机**固件（BIOS / XTU）写进 MSR 0x150 的六路偏移**（mV）—— 给界面说清「不偏移」的含义。
///
/// 为什么要有这份基线：0 mV 不是"什么都不设"，而是一个真实的写入值。我们在配置里把某一路设成
/// 「不偏移」，做法是**那一路上一个字节都不发**；而用户在 BIOS 里设的 -50 mV 依然由固件写进
/// 0x150、继续生效。界面必须把这件事说出来，否则用户会以为"软件里写着不偏移，所以偏移被抹了"。
///
/// 采集时机（见 `CpuPowerBoot.CaptureFirmwareOffsets`）：**本次开机第一次启动**、ThrottleStop
/// 没在跑、六路都读得到。同一开机的第二次启动一定不采 —— 那时寄存器里可能已经是
/// 我们自己重放进去的值，把它当"固件值"比没有更糟（同 `BootSession` 的口径）。
///
/// 每一路都可能 null（那一拍没读到）：null = 不知道，界面就不展示。
/// </summary>
public readonly record struct CpuFirmwareOffsets(
    int? Core, int? Cache, int? Gt, int? GtUnslice, int? Sa, int? ECache)
{
    /// <summary>一路都不知道（= 没有基线）。</summary>
    public bool IsEmpty
        => Core is null && Cache is null && Gt is null
           && GtUnslice is null && Sa is null && ECache is null;
}
