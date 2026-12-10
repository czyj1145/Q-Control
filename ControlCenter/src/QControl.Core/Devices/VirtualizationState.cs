namespace QControl.Core.Devices;

/// <summary>
/// 硬件页「虚拟化」一项的判据。
///
/// <para>
/// 只读 `Win32_Processor.VirtualizationFirmwareEnabled` 会误报：开启 Hyper-V / VBS / WSL2 后，
/// 系统 hypervisor 已经接管 VT-x，这个字段反而变成 False。此时
/// `Win32_ComputerSystem.HypervisorPresent` 为 True，说明虚拟化确实在运行。
/// </para>
/// <para>
/// 两个来源任一指向"已启用"就直接说已启用；只有两者都明确为假才说未启用。
/// 任一来源读不到且无法判定时返回 null，由调用方整行隐藏，不猜。
/// </para>
/// </summary>
public static class VirtualizationState
{
    /// <summary>虚拟化是否启用；无法判定时 null。</summary>
    /// <param name="firmwareEnabled">固件是否启用虚拟化（WMI 的 VirtualizationFirmwareEnabled）。</param>
    /// <param name="hypervisorPresent">系统 hypervisor 是否在运行（WMI 的 HypervisorPresent）。</param>
    public static string? Describe(bool? firmwareEnabled, bool? hypervisorPresent)
    {
        if (hypervisorPresent == true) return "已启用（系统虚拟化正在运行）";
        if (firmwareEnabled == true) return "已启用";
        if (firmwareEnabled == false && hypervisorPresent == false) return "未启用";
        return null;
    }
}
