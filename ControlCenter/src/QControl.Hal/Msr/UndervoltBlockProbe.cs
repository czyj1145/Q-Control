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

        // Win32_DeviceGuard 在 DeviceGuard 命名空间，不在 root\cimv2
        var guard = First(@"root\Microsoft\Windows\DeviceGuard",
            "SELECT SecurityServicesRunning, VirtualizationBasedSecurityStatus FROM Win32_DeviceGuard",
            "SecurityServicesRunning", "VirtualizationBasedSecurityStatus");
        var computer = First(@"root\cimv2",
            "SELECT HypervisorPresent FROM Win32_ComputerSystem", "HypervisorPresent");
        // SecurityServicesRunning 是 uint16 数组，**含 2** 才代表 HVCI（内存完整性）正在运行
        var hvciRunning = Contains(guard.GetValueOrDefault("SecurityServicesRunning"), 2);
        var vbsStatus = Num(guard.GetValueOrDefault("VirtualizationBasedSecurityStatus"));
        var hypervisor = computer.GetValueOrDefault("HypervisorPresent") is { } hp
            ? (bool?)(hp.ToString() == "True") : null;
        return Classify(hvciReg, vbsReg, hvciRunning, vbsStatus, hypervisor);
    }

    /// <summary>
    /// 纯判定，便于回归测试：拿不到证据时一律 Unknown；只有确认没有任何 Windows 虚拟化在跑
    /// 才点名 BIOS 欠压保护。
    /// </summary>
    public static Source Classify(bool hvciReg, bool vbsReg, bool? hvciRunning,
                                  ulong? vbsStatus, bool? hypervisor)
    {
        if (hvciReg || hvciRunning == true)
            return Source.MemoryIntegrity;

        // Hyper-V / VBS / WSL2 都会让 HypervisorPresent=True
        if (hypervisor == true || vbsReg || vbsStatus is > 0)
            return Source.Virtualization;

        // （未启用 VBS 的系统上 Win32_DeviceGuard 类可能不存在，此时 vbsStatus 为 null）
        if (hypervisor == false && !hvciReg && !vbsReg && hvciRunning == false && vbsStatus is null or 0)
            return Source.Bios;

        return Source.Unknown;
    }

    /// <summary>
    /// 判断 WMI 返回的数组 / 标量里是否含指定值；解析不了返回 null（不当"已确认没有"）。
    /// </summary>
    public static bool? Contains(object? value, ulong want)
    {
        if (value is null) return null;
        if (value is string text) return ulong.TryParse(text, out var n) ? n == want : null;
        if (value is System.Collections.IEnumerable items)
        {
            var found = false;
            foreach (var item in items)
            {
                if (Num(item) is not { } n) return null;
                if (n == want) found = true;
            }
            return found;
        }
        return Num(value) is { } single ? single == want : null;
    }

    public static string Wire(Source s) => s switch
    {
        Source.MemoryIntegrity => "memory_integrity",
        Source.Virtualization => "virtualization",
        Source.Bios => "bios",
        _ => "unknown",
    };

    private static ulong? Num(object? v) => ulong.TryParse(v?.ToString(), out var n) ? n : null;

    private static Dictionary<string, object?> First(string scope, string query, params string[] fields)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(
                new ManagementScope(@"\\.\" + scope), new ObjectQuery(query));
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
