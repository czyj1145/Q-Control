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
    private const int ProbeWordsFallback = 128;   // 1024 字节，小于已知最小的 AMD PM 表（0x514）
    private const int HeaderFloats = 20;          // 过期 / 全零判定看前 20 个 float
    private const int ResolveAttempts = 6;
    private const int ResolveRetryMs = 15;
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
    /// 另附 SMU 版本与按表头特征探测到的 PM 表字段（只读证据，不授予写入）。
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
        var profile = MatchProfile(devicePower);
        o["matched_profile"] = profile is null ? null : profile.WritePath.ToString();
        if (profile is not null) o["matched_protocol"] = profile.Protocol;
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

            try
            {
                var sv = Query("ioctl_get_smu_version", 1);
                if (sv.Length > 0)
                {
                    uint v = unchecked((uint)sv[0]);
                    o["smu_version"] = $"{v >> 16 & 0xFF}.{v >> 8 & 0xFF}.{v & 0xFF}";
                }
            }
            catch { /* 版本号是附加证据，读不到不影响原有字段 */ }

            var smuProfile = AmdSmuPmProfile.ForCodeName(codeName);
            if (smuProfile is not null) o["protocol"] = smuProfile.Protocol;

            var (version, address, _) = ResolvePmTable(Query);
            o["pm_table_version"] = version != 0 ? $"0x{version:X8}" : null;
            o["pm_table_address"] = address != 0 ? $"0x{address:X8}" : null;

            if (smuProfile is null)
            {
                o["ok"] = false;
                o["reason"] = $"RyzenSMU 识别为 code {codeName?.ToString() ?? "未知"}，尚未收录对应的 SMU PM 表协议。";
                ProbeTableBestEffort(o, Query, version, address, ProbeWordsFallback, complete: false);
                return o;
            }

            if (version != smuProfile.PmTableVersion || !AmdPmTableProbe.IsUsableLocation(version, address))
            {
                o["ok"] = false;
                o["reason"] = version == 0 || address == 0
                    ? "PM 表版本或地址未解析。"
                    : $"PM 表版本或地址不匹配（期望 0x{smuProfile.PmTableVersion:X8}）。";
                ProbeTableBestEffort(o, Query, version, address, ProbeWordsFallback, complete: false);
                return o;
            }

            int words = smuProfile.TableBytes > 0 ? (smuProfile.TableBytes + 7) / 8 : ProbeWordsFallback;
            var data = ReadTableFresh(Query, words, null);
            var limits = smuProfile.DecodeLimits(data);
            var measured = smuProfile.DecodeMeasured(data);
            o["ok"] = true;
            o["stapm_w"] = Math.Round((double)limits.Stapm, 2);
            o["slow_w"] = Math.Round((double)limits.Slow, 2);
            o["fast_w"] = Math.Round((double)limits.Fast, 2);
            o["measured_stapm_w"] = measured.Stapm;
            o["measured_slow_w"] = measured.Slow;
            o["measured_fast_w"] = measured.Fast;
            o["pm_table"] = BuildPmTableInfo(words * 8, complete: true, data);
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

    /// <summary>只读探测：PM 表版本未知或与白名单不匹配时，仍尽力读一段做字段布局识别。</summary>
    private static void ProbeTableBestEffort(JsonObject o, Func<string, int, ulong[]> query,
                                             uint version, ulong address, int words, bool complete)
    {
        if (!AmdPmTableProbe.IsUsableLocation(version, address)) return;
        try
        {
            var data = ReadTableFresh(query, words, null);
            o["pm_table"] = BuildPmTableInfo(words * 8, complete, data);
        }
        catch (Exception ex)
        {
            o["pm_table"] = new JsonObject { ["error"] = ex.Message };
        }
    }

    private static JsonObject BuildPmTableInfo(int bytes, bool complete, ulong[] data)
    {
        var floats = AmdPmTableProbe.WordsToFloats(data);
        var reading = AmdPmTableProbe.Probe(floats);
        var pm = new JsonObject
        {
            ["bytes"] = bytes,
            ["floats"] = complete ? (bytes + 3) / 4 : floats.Length,
            ["complete"] = complete,
        };
        if (reading is { } r)
        {
            pm["layout"] = r.Family;
            pm["fields"] = r.ToJson();
        }
        return pm;
    }

    /// <summary>
    /// 其他程序共用 SMU 时单次解析可能被污染：连续两次版本与地址一致才采信，
    /// 不一致时间隔重试；始终不一致则退回最后一次可用的非零结果。
    /// </summary>
    private static (uint Version, ulong Address, bool Confirmed) ResolvePmTable(Func<string, int, ulong[]> query)
    {
        uint lastV = 0, prevV = 0;
        ulong lastA = 0, prevA = 0;
        bool confirmed = false;
        for (int attempt = 0; attempt < ResolveAttempts; attempt++)
        {
            if (attempt >= 2) Thread.Sleep(ResolveRetryMs);
            // 未知 code name 的采集包也要走这里；单次 ioctl 失败不能把已读到的身份与
            // code_name 一起带崩，按"这一拍没解析到"继续重试即可。
            ulong[] pm;
            try { pm = query("ioctl_resolve_pm_table", 2); }
            catch { prevV = 0; prevA = 0; continue; }
            if (pm.Length < 2) { prevV = 0; prevA = 0; continue; }
            uint v = unchecked((uint)pm[0]);
            ulong a = pm[1];
            if (!AmdPmTableProbe.IsUsableLocation(v, a)) { prevV = 0; prevA = 0; continue; }
            lastV = v;
            lastA = a;
            if (attempt > 0 && v == prevV && a == prevA) { confirmed = true; break; }
            prevV = v;
            prevA = a;
        }
        return (lastV, lastA, confirmed);
    }

    /// <summary>
    /// 先更新再读；读到全零或前 20 个 float 与上次完全相同（表没刷新）时再更新重读一次。
    /// </summary>
    private static ulong[] ReadTableFresh(Func<string, int, ulong[]> query, int words, float[]? prevHeader)
    {
        ulong[] Read()
        {
            query("ioctl_update_pm_table", 0);
            return query("ioctl_read_pm_table", words);
        }

        var data = Read();
        var first = FirstFloats(data, HeaderFloats);
        bool allZero = first.Length > 0 && first.All(x => x == 0f);
        bool unchanged = prevHeader is { Length: > 0 } p
                         && first.Length >= p.Length
                         && first.AsSpan(0, p.Length).SequenceEqual(p);
        return allZero || unchanged ? Read() : data;
    }

    private static float[] FirstFloats(ulong[] data, int count)
    {
        var all = AmdPmTableProbe.WordsToFloats(data);
        return all.Length <= count ? all : all[..count];
    }

    private sealed class Session : IDisposable
    {
        public PawnIoModule Module { get; } = PawnIo.LoadModule("RyzenSMU")
            ?? throw new IOException(PawnIo.LastError ?? "加载 RyzenSMU 模块失败。");
        private readonly Mutex _pci = new(false, PciMutexName);
        private readonly AmdSmuPmProfile _profile;
        private bool _resolved;
        private float[]? _prevHeader;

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
                var (version, address, _) = ResolvePmTable(Query);
                if (version != _profile.PmTableVersion || !AmdPmTableProbe.IsUsableLocation(version, address))
                    throw new InvalidDataException($"功耗表版本或地址不匹配（0x{version:X8}）。");
                _resolved = true;
            }
            int words = Math.Max(_profile.WordCount, 10);
            var data = ReadTableFresh(Query, words, _prevHeader);
            _prevHeader = FirstFloats(data, HeaderFloats);
            var limits = _profile.DecodeLimits(data);
            Measured = _profile.DecodeMeasured(data);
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

    /// <summary>按本机 CPU / 主板 / BIOS 从档案白名单里挑出命中的那条；没有命中返回 null。</summary>
    public static AmdPowerDeviceProfile? MatchProfile(JsonNode? devicePower)
    {
        var id = CurrentIdentity.Value;
        return AmdPowerDeviceProfile.AllFromPower(devicePower)
            .FirstOrDefault(p => p.Matches(id.Cpu, id.Maker, id.Product, id.Bios));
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
        var profiles = AmdPowerDeviceProfile.AllFromPower(devicePower);
        if (profiles.Count == 0) return "机型档案未声明 power.amd_ppt（AMD 功耗白名单）";

        var profile = profiles.FirstOrDefault(p => p.Matches(id.Cpu, id.Maker, id.Product, id.Bios));
        if (profile is null)
        {
            var board = string.Join(" ", new[] { id.Maker, id.Product }.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (board.Length == 0) board = "未知主板";
            var listed = string.Join("；", profiles.Select(p =>
                $"{p.Cpu} / {p.BoardManufacturer} {p.BoardProduct} / BIOS {p.BiosVersion}"));
            return $"power.amd_ppt 身份未命中本机（档案 {listed}；本机 CPU {id.Cpu ?? "未知"} / 主板 {board} "
                   + $"/ BIOS {id.Bios ?? "未知"}）";
        }

        if (profile.WritePath != AmdPowerWritePath.Ec || AmdSmuPmProfile.ForProtocol(profile.Protocol) is null)
        {
            var supported = string.Join(" / ", AmdSmuPmProfile.All.Select(p => p.Protocol));
            return $"power.amd_ppt 协议暂不支持（write_path={profile.WritePath} / protocol={profile.Protocol}；"
                   + $"当前只支持 ec / {supported}）";
        }
        return null;
    }
}
