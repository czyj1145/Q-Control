using System.Management;
using Microsoft.Win32;
using QControl.Hal.Sys;

namespace QControl.Hal.Msr;

/// <summary>
/// 只读判定 FIVR 欠压写入被拒时，本机究竟是哪个 Windows 开关在拦。
/// 只在写入确实被拒后调用一次；拿不到证据时返回 <see cref="Source.Unknown"/>，不猜成 BIOS。
/// </summary>
public static class UndervoltBlockProbe
{
    public enum Source
    {
        Unknown,
        MemoryIntegrity,
        Virtualization,
        Bios,
    }

    public static Source Detect()
    {
        var hvciReg = Reg.Int(Registry.LocalMachine,
            @"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity",
            "Enabled") == 1;
        var vbsReg = Reg.Int(Registry.LocalMachine,
            @"SYSTEM\CurrentControlSet\Control\DeviceGuard",
            "EnableVirtualizationBasedSecurity") == 1;

        var guard = First("SELECT SecurityServicesRunning, VirtualizationBasedSecurityStatus FROM Win32_DeviceGuard",
            "SecurityServicesRunning", "VirtualizationBasedSecurityStatus");
        var computer = First("SELECT HypervisorPresent FROM Win32_ComputerSystem", "HypervisorPresent");
        var services = Num(guard.GetValueOrDefault("SecurityServicesRunning"));
        var vbsStatus = Num(guard.GetValueOrDefault("VirtualizationBasedSecurityStatus"));
        var hypervisor = computer.GetValueOrDefault("HypervisorPresent") is { } hp
            ? (bool?)(hp.ToString() == "True") : null;

        // SecurityServicesRunning 的 bit1 = HVCI（内存完整性）正在运行
        if (hvciReg || services is { } s && (s & 2) != 0)
            return Source.MemoryIntegrity;

        // Hyper-V / VBS / WSL2 都会让 HypervisorPresent=True
        if (hypervisor == true || vbsReg || vbsStatus is > 0)
            return Source.Virtualization;

        // 只有确认 Windows 侧没有虚拟化在跑，才能点名 BIOS 欠压保护
        // （未启用 VBS 的系统上 Win32_DeviceGuard 类可能不存在，此时 vbsStatus 为 null）
        if (hypervisor == false && !hvciReg && !vbsReg && vbsStatus is null or 0)
            return Source.Bios;

        return Source.Unknown;
    }

    public static string Wire(Source s) => s switch
    {
        Source.MemoryIntegrity => "memory_integrity",
        Source.Virtualization => "virtualization",
        Source.Bios => "bios",
        _ => "unknown",
    };

    private static ulong? Num(object? v) => ulong.TryParse(v?.ToString(), out var n) ? n : null;

    private static Dictionary<string, object?> First(string query, params string[] fields)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                new ManagementScope(@"\\.\root\cimv2"), new ObjectQuery(query));
            using var rows = searcher.Get();
            foreach (ManagementObject mo in rows)
            {
                using (mo)
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    foreach (var f in fields)
                    {
                        try { row[f] = mo[f]; } catch { row[f] = null; }
                    }
                    return row;
                }
            }
        }
        catch
        {
            // WMI 不可用时不猜，交给注册表证据或 Unknown
        }
        return new(StringComparer.Ordinal);
    }
}
