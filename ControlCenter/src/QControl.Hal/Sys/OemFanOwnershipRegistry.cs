using System.Globalization;
using Microsoft.Win32;

namespace QControl.Hal.Sys;

/// <summary>
/// 原厂 ControlCenter 的「风扇控制启用」标志：
/// <c>HKLM\SOFTWARE\WOW6432Node\NL5\ControlCenter\FanControlStatus</c>（DWORD，1 = 原厂启用风扇控制）。
///
/// <para>
/// 只读、不写：不清原厂设置。用于原厂进程名单之外的辅助争用证据 ——
/// 名单未命中但该值在运行期间从非 1 变成 1 时，仍暂停我们的 EC 通信。
/// 键或值不存在（非 NL5 / 没装原厂）返回 null，由调用方忽略。
/// </para>
/// </summary>
public static class OemFanOwnershipRegistry
{
    private const string RegistryPath = @"SOFTWARE\WOW6432Node\NL5\ControlCenter";
    private const string ValueName = "FanControlStatus";

    /// <summary>读当前值；键/值不存在、类型不对或读取失败都返回 null（不抛）。</summary>
    public static uint? ReadStatus()
    {
        try
        {
            using var root = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
            using var key = root.OpenSubKey(RegistryPath);
            var raw = key?.GetValue(ValueName);
            if (raw is null) return null;
            return uint.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture),
                       NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
                ? v
                : null;
        }
        catch
        {
            return null;
        }
    }
}
