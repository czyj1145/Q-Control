using QControl.Core.Ec;
using QControl.Core.Power;

namespace QControl.Hal.PawnIo;

/// <summary>ACPI EC host window with bounded DP118 field writes.</summary>
public static class EcRamPort
{
    private const byte PortData = 0x62, PortStatus = 0x66, CmdReadEc = 0x80, CmdWriteEc = 0x81;
    private static readonly object Gate = new();
    private static string? _error;
    public static string? LastError { get { lock (Gate) return _error; } }

    public static byte[]? Read(int addr, int len) => ReadDetailed(addr, len).Data;

    /// <summary>一次分段读的结果：失败时也带回"读到第几个字节、第一处错在哪"。</summary>
    public readonly struct EcRamRead
    {
        /// <summary>成功时为全量数据；失败时为 null（不要拿它当"内容全 0"）。</summary>
        public byte[]? Data { get; init; }

        /// <summary>失败前已经读成功的字节数（判断"整条不通"还是"个别字节"）。</summary>
        public int OkCount { get; init; }

        public int Total { get; init; }

        /// <summary>第一处失败的地址；全成功时为 -1。</summary>
        public int FirstFailAddr { get; init; }

        /// <summary>第一处失败的原因（人话）。</summary>
        public string? Error { get; init; }

        public bool Ok => Data is not null;
    }

    public static EcRamRead ReadDetailed(int addr, int len)
    {
        if (addr is < 0 or > 255 || len <= 0 || len > 256 - addr)
            return new EcRamRead { Total = Math.Max(len, 0), FirstFailAddr = addr, Error = "地址越界" };

        lock (Gate)
        {
            var ok = 0;
            try
            {
                var data = WithReader(reader =>
                {
                    var bytes = new byte[len];
                    for (; ok < len; ok++) bytes[ok] = reader.ReadByte((byte)(addr + ok));
                    return bytes;
                });
                _error = null;
                return new EcRamRead { Data = data, OkCount = ok, Total = len, FirstFailAddr = -1 };
            }
            catch (Exception e)
            {
                _error = $"读 0x{addr + ok:X2} 失败：{e.Message}";
                return new EcRamRead { OkCount = ok, Total = len, FirstFailAddr = addr + ok, Error = _error };
            }
        }
    }

    /// <summary>Only for the explicit DP118 office diagnostic. No fallback scan or retry.</summary>
    public static (byte Apmd, byte Nspl, byte Nspt, byte Nfpt) ReadDp118Office(AmdPowerDeviceProfile? profile)
    {
        if (!AmdDragonRangePower.IsSupported(profile))
            throw new InvalidOperationException("仅限已声明 power.amd_ppt 且身份命中的机型。");
        if (!Monitor.TryEnter(Gate)) throw new IOException("已有 EC 读取正在进行。");
        try { return WithReader(reader => reader.ReadDp118Office()); }
        finally { Monitor.Exit(Gate); }
    }

    public static (byte Apmd, byte Nspl, byte Nspt, byte Nfpt) ReadDp118Power(AmdPowerDeviceProfile? profile)
    {
        if (!AmdDragonRangePower.IsSupported(profile))
            throw new InvalidOperationException("仅限已声明 power.amd_ppt 且身份命中的机型。");
        if (!Monitor.TryEnter(Gate)) throw new IOException("已有 EC 操作正在进行。");
        try { return WithReader(reader => reader.ReadDp118Power()); }
        finally { Monitor.Exit(Gate); }
    }

    /// <summary>
    /// 采集用只读五字节快照（0x95 / 0x29 / 0x2A / 0x2B，首尾各读一次 APMD 校验一致性）。
    /// 不做 0x00–0xFF 整段扫描：长窗口直读 EC 端口容易与 ACPI.sys 撞车并让 EC 超时。
    /// 不写任何字节，不授予写入权限。
    /// </summary>
    public static (byte Apmd, byte Nspl, byte Nspt, byte Nfpt) ReadPowerFields()
    {
        if (!Monitor.TryEnter(Gate)) throw new IOException("已有 EC 操作正在进行。");
        try { return WithReader(reader => reader.ReadDp118Power()); }
        finally { Monitor.Exit(Gate); }
    }

    /// <summary>
    /// Explicit one-shot diagnostic for the three DSDT byte fields at 0x29–0x2B.
    /// The 2026-12-17 baseline and single-byte trials showed NSPT→Slow and NFPT→Fast.
    /// NSPL is still exploratory: its zero value does not equal STAPM, and only zero or
    /// an explicitly bounded trial value is accepted so its original state can be checked.
    /// Not called by startup, sensors or the UI.
    /// </summary>
    public static (byte Apmd, byte Nspl, byte Nspt, byte Nfpt) WriteDp118PptByte(
        Dp118EcPowerField field, int watts, AmdPowerDeviceProfile? profile)
    {
        if (!AmdDragonRangePower.IsSupported(profile))
            throw new InvalidOperationException("仅限已声明 power.amd_ppt 且身份命中的机型。");
        // Zero is never an active request. It is the observed default/release sentinel used
        // when withdrawing a previously applied field and returning control to the EC.
        int max = field == Dp118EcPowerField.Nfpt ? AmdCpuProfile.HardFpptMaxW : 95;
        if (watts is < 0 or > 120 or (> 0 and < DragonRangePpt.MinW) || watts > max)
            throw new ArgumentOutOfRangeException(nameof(watts), field == Dp118EcPowerField.Nfpt
                ? "fPPT 只允许 15–120 W，或恢复默认的 0。" : "SPL/sPPT 只允许 15–95 W，或恢复默认的 0。");
        if (!Monitor.TryEnter(Gate)) throw new IOException("已有 EC 操作正在进行。");
        try
        {
            return WithDevice((reader, writer, _) =>
            {
                writer.WriteByte((byte)field, (byte)watts);
                return reader.ReadDp118Power();
            });
        }
        finally { Monitor.Exit(Gate); }
    }

    public sealed record EcRamDiagnosis(bool ModuleOk, bool AccessEcHeld, string StatusPattern,
        string DataPattern, bool ObSeen, bool IbfStuck, bool BurstStuck, int StatusDistinct, string Verdict,
        string? ModuleError = null);

    /// <summary>Read-only summary; never sends EC commands or scans EC memory.</summary>
    public static string Probe() => Diagnose().Verdict;

    public static EcRamDiagnosis Diagnose()
    {
        lock (Gate)
        {
            try
            {
                return WithDevice((_, _, input) =>
                {
                    var status = new Dictionary<byte, int>();
                    var data = new Dictionary<byte, int>();
                    var obSeen = false;
                    var ibfStuck = true;
                    var burstStuck = true;
                    const int samples = 40;
                    for (var i = 0; i < samples; i++)
                    {
                        var s = input(PortStatus);
                        var d = input(PortData);
                        status[s] = status.GetValueOrDefault(s) + 1;
                        data[d] = data.GetValueOrDefault(d) + 1;
                        obSeen |= (s & 0x01) != 0;
                        ibfStuck &= (s & 0x02) != 0;
                        // ACPI EC 状态位：bit 3 (0x08) = CMD，bit 4 (0x10) = BURST。
                        // 这里要看的是 BURST，写成 0x08 会把"命令位一直置着"误报成"突发事务一直占着"。
                        burstStuck &= (s & 0x10) != 0;
                        Thread.Sleep(5);
                    }

                    var statusPattern = Pattern(status);
                    var dataPattern = Pattern(data);
                    var verdict = ibfStuck
                        ? $"IBF 持续置位；状态采样 {statusPattern}。EC 正忙或端口未正确解码。"
                        : !obSeen
                            ? $"未观察到 OBF；状态采样 {statusPattern}，数据采样 {dataPattern}。"
                            : $"观察到 OBF；状态采样 {statusPattern}，数据采样 {dataPattern}。";
                    return new EcRamDiagnosis(true, true, statusPattern, dataPattern, obSeen,
                        ibfStuck, burstStuck, status.Count, verdict);
                });
            }
            catch (Exception e)
            {
                var error = e.Message;
                return new EcRamDiagnosis(false, false, "未采样", "未采样", false,
                    false, false, 0, $"EC 只读诊断失败：{error}", error);
            }
        }
    }

    private static string Pattern(Dictionary<byte, int> values) => values.Count == 0
        ? "无样本"
        : string.Join(" ", values.OrderByDescending(x => x.Value).ThenBy(x => x.Key)
            .Select(x => $"{x.Key:X2}×{x.Value}"));
    private static T WithReader<T>(Func<EcRamReader, T> read) => WithDevice((reader, _, _) => read(reader));

    private static T WithDevice<T>(Func<EcRamReader, EcRamWriter, Func<byte, byte>, T> work)
    {
        using var mod = PawnIo.LoadModule("LpcACPIEC")
            ?? throw new IOException(PawnIo.LastError ?? "LpcACPIEC 不可用。");
        var reader = new EcRamReader(() => Input(PortStatus), () => Output(PortStatus, CmdReadEc),
                                     address => Output(PortData, address), () => Input(PortData),
                                     () => Environment.TickCount64);
        var writer = new EcRamWriter(() => Input(PortStatus), () => Output(PortStatus, CmdWriteEc),
                                     data => Output(PortData, data), () => Environment.TickCount64);
        // Coordinates cooperating monitoring tools only. Windows ACPI.sys and AML do not
        // promise to take this mutex. Never fall back to a per-session mutex or unlocked I/O.
        using var mutex = new Mutex(false, @"Global\Access_EC");
        bool held;
        try { held = mutex.WaitOne(0); }
        catch (AbandonedMutexException)
        {
            mutex.ReleaseMutex();
            throw new IOException("上一个 EC 事务意外结束，取消读取。");
        }
        if (!held) throw new IOException("EC 互斥锁正被占用，未访问端口。");
        try { return work(reader, writer, Input); }
        finally { mutex.ReleaseMutex(); }

        byte Input(byte port)
        {
            if (!mod.TryExecute("ioctl_pio_read", [port], 1, out var result, out var hr)
                || result.Length != 1 || result[0] > 255)
                throw new IOException($"端口读 0x{port:X2} HR=0x{hr:X8}");
            return (byte)result[0];
        }

        void Output(byte port, byte data)
        {
            if (!mod.TryExecute("ioctl_pio_write", [port, data], 0, out _, out var hr))
                throw new IOException($"读请求 0x{port:X2} HR=0x{hr:X8}");
        }
    }
}
