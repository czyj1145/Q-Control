using System.Text.Json.Nodes;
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

    /// <summary>
    /// 采集用只读探测：不要求机型在写入白名单内，也不发送任何 SMU 设置命令。
    /// 返回 CPU/主板/BIOS 身份、白名单命中情况、RyzenSMU 识别到的 code name，
    /// 以及（仅当确认为 Dragon Range 且 PM 表版本匹配时）当前 STAPM / Slow / Fast 限值。
    /// 供机型采集包标定其它 AMD 机型用；只在用户主动采集时调用。
    /// </summary>
    public static JsonObject ProbeForCapture()
    {
        var o = new JsonObject();
        if (!CpuSensors.IsAmd)
        {
            o["ok"] = false;
            o["reason"] = "非 AMD 平台";
            return o;
        }
        o["cpu"] = CpuSensors.ProcessorName;
        string? maker = null, product = null, bios = null;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            maker = k?.GetValue("BaseBoardManufacturer") as string;
            product = k?.GetValue("BaseBoardProduct") as string;
            bios = k?.GetValue("BIOSVersion") as string;
        }
        catch { /* 注册表读不到就留空，不编造 */ }
        o["board_manufacturer"] = maker;
        o["board_product"] = product;
        o["bios_version"] = bios;
        var profile = AmdPowerDeviceProfile.Select(CpuSensors.ProcessorName, maker, product, bios);
        o["matched_profile"] = profile is null ? null : profile.WritePath.ToString();
        o["supported_for_write"] = IsSupported;

        PawnIoModule? module = null;
        Mutex? pci = null;
        var held = false;
        try
        {
            module = PawnIo.LoadModule("RyzenSMU") ?? throw new IOException(PawnIo.LastError ?? "加载 RyzenSMU 模块失败。");
            pci = new Mutex(false, PciMutexName);
            try { held = pci.WaitOne(TimeSpan.FromSeconds(2)); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) throw new TimeoutException("SMU 通道正被其他程序占用。");

            ulong[] Query(string name, int count)
            {
                if (!module.TryExecute(name, [], count, out var output, out var hr))
                    throw new IOException($"读取 SMU 失败（{name}，0x{hr:X8}）。");
                return output;
            }

            var code = Query("ioctl_get_code_name", 1);
            long? codeName = code.Length > 0 ? (long)code[0] : null;
            o["code_name"] = codeName;
            if (codeName != 28)
            {
                o["ok"] = false;
                o["reason"] = $"RyzenSMU 识别为 code {codeName?.ToString() ?? "未知"}，不是已标定的 Dragon Range（28）。";
                return o;
            }
            var pm = Query("ioctl_resolve_pm_table", 2);
            o["pm_table_version"] = pm.Length > 0 ? $"0x{pm[0]:X8}" : null;
            o["pm_table_address"] = pm.Length > 1 ? $"0x{pm[1]:X8}" : null;
            if (pm.Length < 2 || pm[0] != DragonRangePpt.Version)
            {
                o["ok"] = false;
                o["reason"] = $"PM 表版本或地址不匹配（期望 0x{DragonRangePpt.Version:X8}）。";
                return o;
            }
            Query("ioctl_update_pm_table", 0);
            var words = Query("ioctl_read_pm_table", 3);
            var limits = DragonRangePpt.Decode(DragonRangePpt.Version, words);
            var measured = DragonRangePowerValues.Decode(DragonRangePpt.Version, words);
            o["ok"] = true;
            o["stapm_w"] = Math.Round((double)limits.Stapm, 2);
            o["slow_w"] = Math.Round((double)limits.Slow, 2);
            o["fast_w"] = Math.Round((double)limits.Fast, 2);
            o["measured_stapm_w"] = measured.Stapm;
            o["measured_slow_w"] = measured.Slow;
            o["measured_fast_w"] = measured.Fast;
            return o;
        }
        catch (Exception ex)
        {
            o["ok"] = false;
            o["reason"] = ex.Message;
            return o;
        }
        finally
        {
            if (held) { try { pci?.ReleaseMutex(); } catch { } }
            pci?.Dispose();
            module?.Dispose();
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

    private static readonly Lazy<string?> Unsupported = new(ComputeUnsupportedReason);

    private static string? ComputeUnsupportedReason()
    {
        if (CpuSensors.VendorId != "AuthenticAMD") return "非 AMD 平台";

        string? maker = null, product = null, bios = null;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            maker = k?.GetValue("BaseBoardManufacturer") as string;
            product = k?.GetValue("BaseBoardProduct") as string;
            bios = k?.GetValue("BIOSVersion") as string;
        }
        catch { /* 注册表读不到按未知处理，下面会给出具体缺口 */ }

        var profile = AmdPowerDeviceProfile.Select(CpuSensors.ProcessorName, maker, product, bios);
        if (profile?.WritePath == AmdPowerWritePath.Ec) return null;

        var cpu = string.IsNullOrWhiteSpace(CpuSensors.ProcessorName) ? "未知 CPU" : CpuSensors.ProcessorName;
        var board = string.Join(" ", new[] { maker, product }.Where(x => !string.IsNullOrWhiteSpace(x)));
        if (board.Length == 0) board = "未知主板";
        var b = string.IsNullOrWhiteSpace(bios) ? "未知 BIOS" : bios;
        return $"CPU/主板/BIOS 未命中已标定 AMD 功耗档案（CPU {cpu} / 主板 {board} / BIOS {b}）";
    }

    /// <summary>不能写入时的人话原因；null = 已命中已标定档案。</summary>
    public static string? UnsupportedReason() => Unsupported.Value;

    public static bool IsSupported => Unsupported.Value is null;
}
