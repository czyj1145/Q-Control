using Microsoft.Win32;
using QControl.Core.Power;
using QControl.Hal.Sensors;

namespace QControl.Hal.PawnIo;

/// <summary>
/// Dragon Range 功耗表只读回读（Ryzen 7 8745HX / COLORFIRE R16 Pro DP118）。
/// 只做读：不发送任何 SMU 设置命令，启动 / 采样 / 重放路径都不会调用它；
/// 只在用户打开 CPU 调校界面、或 AMD 功耗配置写入后核对读回时按需调用。
/// </summary>
public static class AmdDragonRangePower
{
    public const int MinLimitW = DragonRangePpt.MinW;
    public const int MaxLimitW = DragonRangePpt.MaxW;

    private const string PciMutexName = "Global\\Access_PCI";
    private static readonly object Gate = new();

    /// <summary>读当前 SMU PM 表里的 STAPM / Slow / Fast 限值（W）。</summary>
    public static (DragonRangePpt? Limits, string Message) ReadLimits()
    {
        if (!IsSupported) return (null, "仅适用于 COLORFIRE R16 Pro DP118 的 Ryzen 7 8745HX。");
        lock (Gate)
        {
            try
            {
                using var session = new Session();
                var limits = session.Locked(session.Sample);
                return (limits, $"当前读回 {limits.Describe()}。未设置功耗。");
            }
            catch (Exception ex) { return (null, ex.Message); }
        }
    }

    private sealed class Session : IDisposable
    {
        public PawnIoModule Module { get; } = PawnIo.LoadModule("RyzenSMU")
            ?? throw new IOException(PawnIo.LastError ?? "加载 RyzenSMU 模块失败。");
        private readonly Mutex _pci = new(false, PciMutexName);
        private bool _resolved;

        public T Locked<T>(Func<T> work)
        {
            try
            {
                if (!_pci.WaitOne(TimeSpan.FromSeconds(2)))
                    throw new TimeoutException("SMU 通道正被其他程序占用。");
            }
            catch (AbandonedMutexException) { }
            try { return work(); }
            finally { _pci.ReleaseMutex(); }
        }

        private ulong[] Query(string name, int count)
        {
            if (!Module.TryExecute(name, [], count, out var output, out var hr))
            {
                throw new IOException($"读取 SMU 失败（{name}，0x{hr:X8}）。");
            }
            return output;
        }

        public DragonRangePowerValues Measured { get; private set; }

        public DragonRangePpt Sample()
        {
            if (!_resolved)
            {
                if (Query("ioctl_get_code_name", 1)[0] != 28)
                    throw new InvalidDataException("未识别为 Dragon Range。");
                var pm = Query("ioctl_resolve_pm_table", 2);
                if (pm[0] != DragonRangePpt.Version || pm[1] < 0x100000 || (pm[1] & 3) != 0)
                    throw new InvalidDataException($"功耗表版本或地址不匹配（0x{pm[0]:X8}）。");
                _resolved = true;
            }
            Query("ioctl_update_pm_table", 0);
            var words = Query("ioctl_read_pm_table", 3);
            var limits = DragonRangePpt.Decode(DragonRangePpt.Version, words);
            Measured = DragonRangePowerValues.Decode(DragonRangePpt.Version, words);
            return limits;
        }

        public void Dispose()
        {
            _pci.Dispose();
            Module.Dispose();
        }
    }

    private static readonly Lazy<bool> Supported = new(() =>
    {
        if (CpuSensors.VendorId != "AuthenticAMD") return false;
        try
        {
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            var profile = AmdPowerDeviceProfile.Select(CpuSensors.ProcessorName,
                bios?.GetValue("BaseBoardManufacturer") as string,
                bios?.GetValue("BaseBoardProduct") as string,
                bios?.GetValue("BIOSVersion") as string);
            return profile?.WritePath == AmdPowerWritePath.Ec;
        }
        catch { return false; }
    });

    public static bool IsSupported => Supported.Value;
}
