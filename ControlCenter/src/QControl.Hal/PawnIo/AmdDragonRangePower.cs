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
    public static (DragonRangePpt? Limits, string Message) ReadLimits(AmdPowerDeviceProfile? profile)
    {
        if (profile is null || !IsSupported(profile) || AmdSmuPmProfile.ForProtocol(profile.Protocol) is not { } pm)
            return (null, "仅适用于已声明 power.amd_ppt 且身份命中的已收录 SMU 协议。");
        lock (Gate)
        {
            try
            {
                using var session = new Session(pm);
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
    public static JsonObject ProbeForCapture(JsonNode? devicePower = null)
    {
        var o = new JsonObject();
        if (!CpuSensors.IsAmd)
        {
            o["ok"] = false;
            o["reason"] = "非 AMD 平台";
            return o;
        }
        var id = CurrentIdentity.Value;
        o["cpu"] = id.Cpu;
        o["board_manufacturer"] = id.Maker;
        o["board_product"] = id.Product;
        o["bios_version"] = id.Bios;
        var profile = AmdPowerDeviceProfile.FromPower(devicePower);
        o["matched_profile"] = profile is null ? null : profile.WritePath.ToString();
        o["supported_for_write"] = IsSupported(profile);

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
            var smuProfile = AmdSmuPmProfile.ForCodeName(codeName);
            if (smuProfile is null)
            {
                o["ok"] = false;
                o["reason"] = $"RyzenSMU 识别为 code {codeName?.ToString() ?? "未知"}，尚未收录对应的 SMU PM 表协议。";
                return o;
            }
            o["protocol"] = smuProfile.Protocol;
            var pm = Query("ioctl_resolve_pm_table", 2);
            o["pm_table_version"] = pm.Length > 0 ? $"0x{pm[0]:X8}" : null;
            o["pm_table_address"] = pm.Length > 1 ? $"0x{pm[1]:X8}" : null;
            if (pm.Length < 2 || pm[0] != smuProfile.PmTableVersion)
            {
                o["ok"] = false;
                o["reason"] = $"PM 表版本或地址不匹配（期望 0x{smuProfile.PmTableVersion:X8}）。";
                return o;
            }
            Query("ioctl_update_pm_table", 0);
            var words = Query("ioctl_read_pm_table", smuProfile.WordCount);
            var limits = smuProfile.DecodeLimits(words);
            var measured = smuProfile.DecodeMeasured(words);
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
        private readonly AmdSmuPmProfile _profile;
        private bool _resolved;

        public Session(AmdSmuPmProfile profile) => _profile = profile;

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
                if (Query("ioctl_get_code_name", 1)[0] != (ulong)_profile.CodeName)
                    throw new InvalidDataException($"未识别为已收录的 SMU 协议 {_profile.Protocol}（code {_profile.CodeName}）。");
                var pm = Query("ioctl_resolve_pm_table", 2);
                if (pm[0] != _profile.PmTableVersion || pm[1] < 0x100000 || (pm[1] & 3) != 0)
                    throw new InvalidDataException($"功耗表版本或地址不匹配（0x{pm[0]:X8}）。");
                _resolved = true;
            }
            Query("ioctl_update_pm_table", 0);
            var words = Query("ioctl_read_pm_table", _profile.WordCount);
            var limits = _profile.DecodeLimits(words);
            Measured = _profile.DecodeMeasured(words);
            return limits;
        }

        public void Dispose()
        {
            _pci.Dispose();
            Module.Dispose();
        }
    }

    public readonly record struct HardwareIdentity(string? Cpu, string? Maker, string? Product, string? Bios);

    private static readonly Lazy<HardwareIdentity> CurrentIdentity = new(ReadIdentity);

    private static HardwareIdentity ReadIdentity()
    {
        string? maker = null, product = null, bios = null;
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            maker = k?.GetValue("BaseBoardManufacturer") as string;
            product = k?.GetValue("BaseBoardProduct") as string;
            bios = k?.GetValue("BIOSVersion") as string;
        }
        catch { /* 注册表读不到按未知处理，下面会给出具体缺口 */ }
        return new(CpuSensors.ProcessorName, maker, product, bios);
    }

    /// <summary>
    /// 这条档案白名单是否能在本机写入：协议必须已收录、写入路径为 EC，且硬件身份精确命中。
    /// 白名单来自机型档案的 power.amd_ppt，协议与解码器来自 <see cref="AmdSmuPmProfile"/>。
    /// </summary>
    public static bool IsSupported(AmdPowerDeviceProfile? profile)
        => profile is { WritePath: AmdPowerWritePath.Ec }
           && AmdSmuPmProfile.ForProtocol(profile.Protocol) is not null
           && profile.Matches(CurrentIdentity.Value.Cpu, CurrentIdentity.Value.Maker,
                              CurrentIdentity.Value.Product, CurrentIdentity.Value.Bios);

    /// <summary>不能写入时的人话原因；null = 白名单协议与硬件身份都命中。</summary>
    public static string? UnsupportedReason(JsonNode? devicePower)
    {
        if (CpuSensors.VendorId != "AuthenticAMD") return "非 AMD 平台";

        var id = CurrentIdentity.Value;
        var profile = AmdPowerDeviceProfile.FromPower(devicePower);
        if (profile is null) return "机型档案未声明 power.amd_ppt（AMD 功耗白名单）";

        if (profile.WritePath != AmdPowerWritePath.Ec || AmdSmuPmProfile.ForProtocol(profile.Protocol) is null)
        {
            var supported = string.Join(" / ", AmdSmuPmProfile.All.Select(p => p.Protocol));
            return $"power.amd_ppt 协议暂不支持（write_path={profile.WritePath} / protocol={profile.Protocol}；"
                   + $"当前只支持 ec / {supported}）";
        }

        if (!profile.Matches(id.Cpu, id.Maker, id.Product, id.Bios))
        {
            var board = string.Join(" ", new[] { id.Maker, id.Product }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (board.Length == 0) board = "未知主板";
            return $"power.amd_ppt 身份未命中本机（档案 CPU {profile.Cpu} / 主板 {profile.BoardManufacturer} "
                   + $"{profile.BoardProduct} / BIOS {profile.BiosVersion}；本机 CPU {id.Cpu ?? "未知"} / 主板 {board} "
                   + $"/ BIOS {id.Bios ?? "未知"}）";
        }
        return null;
    }
}
