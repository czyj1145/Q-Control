using Microsoft.Win32;
using QControl.Core.Power;
using QControl.Hal.Sensors;

namespace QControl.Hal.PawnIo;

/// <summary>
/// Dragon Range PPT control for the Ryzen 7 8745HX in COLORFIRE R16 Pro.
/// This class is deliberately opt-in. Nothing calls it during startup, sensor polling,
/// profile replay, or recovery. Calling SetLimits sends SMU mailbox commands.
/// </summary>
public static class AmdDragonRangePower
{
    public const int MinLimitW = DragonRangePpt.MinW;
    public const int MaxLimitW = DragonRangePpt.MaxW;

    private const uint Mp1Message = DragonRangeMailbox.MessageRegister;
    private const uint Mp1Response = DragonRangeMailbox.ResponseRegister;
    private const uint Mp1Arguments = DragonRangeMailbox.ArgumentRegister;
    private const uint SetFastPpt = 0x3E;
    private const uint SetSlowPpt = 0x5F;
    private const string PciMutexName = "Global\\Access_PCI";
    private static readonly object Gate = new();

    // Explicit diagnostic only. Never open the PM table or issue mailbox commands.
    public static void ObserveOfficeMailbox(Action check, Action<double, DragonRangeMailbox> record)
    {
        if (!IsSupported || !Monitor.TryEnter(Gate)) throw new IOException("Device mismatch or SMU in use.");
        try
        {
            check();
            using var gate = new Mutex(false, PciMutexName);
            using var module = PawnIo.LoadModule("RyzenSMU")
                ?? throw new IOException(PawnIo.LastError ?? "RyzenSMU unavailable.");
            var timer = System.Diagnostics.Stopwatch.StartNew();
            uint ReadOnly(uint address)
            {
                if (timer.ElapsedMilliseconds >= 5000) throw new TimeoutException();
                if (!module.TryExecute("ioctl_read_smu_register", [address], 1, out var data, out var hr)
                    || data.Length != 1 || data[0] > uint.MaxValue)
                    throw new IOException($"MP1 read failed 0x{hr:X8}.");
                return (uint)data[0];
            }
            for (int i = 0; i < 50; ++i)
            {
                if (i > 0) Thread.Sleep(100);
                if (timer.ElapsedMilliseconds >= 4950) break;
                check();
                if (timer.ElapsedMilliseconds >= 4950) break;
                try
                {
                    if (!gate.WaitOne(0)) throw new IOException("PCI busy.");
                }
                catch (AbandonedMutexException)
                {
                    gate.ReleaseMutex();
                    throw new IOException("Abandoned PCI mutex.");
                }
                DragonRangeMailbox value;
                try { value = DragonRangeMailbox.Observe(ReadOnly); }
                finally { gate.ReleaseMutex(); }
                record(timer.Elapsed.TotalMilliseconds, value);
            }
        }
        finally { Monitor.Exit(Gate); }
    }

    // Neither the UI timer nor startup refreshes the PM table.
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

    public readonly record struct Reading(int DueMs, double ElapsedMs, DragonRangePpt Limits,
                                          DragonRangePowerValues Measured, long UnixMs);
    public sealed record Result(bool Ok, string Message, DragonRangePpt? Before,
                                IReadOnlyList<PptCommand> Accepted, IReadOnlyList<Reading> Samples);

    public static Result SetLimits(int fastWatts, int slowWatts, DragonRangePpt? expected = null,
                                   Action<Reading>? observe = null)
    {
        DragonRangePpt? before = null;
        var accepted = new List<PptCommand>();
        var samples = new List<Reading>();
        Result Fail(string reason) => new(false, reason, before, accepted, samples);
        if (!IsSupported) return Fail("仅适用于 COLORFIRE R16 Pro DP118 的 Ryzen 7 8745HX。");
        if (!DragonRangePpt.ValidRequest(fastWatts, slowWatts))
            return Fail($"需满足 {MinLimitW} W ≤ Slow ≤ Fast ≤ {MaxLimitW} W。");

        lock (Gate)
        {
            var attempted = false;
            try
            {
                using var session = new Session();
                var initial = expected ?? session.Locked(session.Sample);
                if (expected is null) Thread.Sleep(100);
                var clock = new System.Diagnostics.Stopwatch();
                Reading Capture(int due)
                {
                    var limits = session.Sample();
                    return new(due, clock.Elapsed.TotalMilliseconds, limits, session.Measured,
                               DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                }

                session.Locked(() =>
                {
                    var current = session.Sample();
                    before = current;
                    if (!initial.SameLimits(current))
                        throw new InvalidDataException("写入前限值已变动。");

                    PptCommand.Apply(current, fastWatts, slowWatts, command =>
                    {
                        // If the second setting depends on the first, verify it
                        // reached the table before crossing the old limit.
                        if (accepted.Count != 0 && (slowWatts > current.Fast || fastWatts < current.Slow))
                        {
                            var live = session.Sample();
                            if (!live.ValidBaseline || (command.Window == PptWindow.Slow
                                    ? live.Fast + 0.001f < slowWatts : live.Slow > fastWatts + 0.001f))
                                throw new InvalidDataException("前一项读回未满足 Slow ≤ Fast。");
                        }
                        attempted = true;
                        Send(session.Module, command);
                        accepted.Add(command);
                    });
                    clock.Start();
                    samples.Add(Capture(0));
                    return true;
                });

                // Observers run only after releasing the PCI mutex. Keep the original schedule.
                observe?.Invoke(samples[^1]);
                // Deadlines are relative to the last ACK. Never sleep with the PCI mutex held.
                foreach (var due in new[] { 25, 100, 250, 500, 750, 1000, 1500, 2000, 3000 })
                {
                    var left = due - (int)clock.ElapsedMilliseconds;
                    if (left > 0) Thread.Sleep(left);
                    samples.Add(session.Locked(() => Capture(due)));
                    observe?.Invoke(samples[^1]);
                }

                var check = DragonRangePpt.Evaluate(fastWatts, slowWatts, samples.Select(s => s.Limits).ToArray());
                var summary = accepted.Count == 0 ? "已是目标值，未重复写入。"
                    : $"SMU 已接受 {string.Join("、", accepted.Select(c => c.Window))}。";
                for (int i = 1; i < samples.Count; i++)
                {
                    if (!samples[i - 1].Limits.Matches(fastWatts, slowWatts)
                        || samples[i].Limits.Matches(fastWatts, slowWatts)) continue;
                    summary += $"{samples[i - 1].ElapsedMs:0.#} ms 仍匹配，{samples[i].ElapsedMs:0.#} ms 首次偏离。";
                    break;
                }
                if (before is { } baseline && DragonRangePpt.DescribeReversion(
                        baseline, fastWatts, slowWatts, samples.Select(s => s.Limits)) is { } reversion)
                    summary += reversion;
                if (samples.Any(s => Math.Abs(s.Limits.Stapm - initial.Stapm) >= 0.01f))
                    return Fail(summary + check.Message + " STAPM 也发生了变化，平台状态未保持。");
                return new(check.Ok, summary + check.Message, before, accepted, samples);
            }
            catch (Exception ex)
            {
                return Fail((attempted ? $"已确认 {accepted.Count} 项，最终限值未知。" : "未写入。") + ex.Message);
            }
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

    private static void Send(PawnIoModule module, PptCommand command)
    {
        uint message = command.Window switch
        {
            PptWindow.Slow => SetSlowPpt,
            PptWindow.Fast => SetFastPpt,
            _ => throw new InvalidDataException("不支持的功耗窗口。")
        };
        if (!TrySend(module, message, command.Milliwatts, out var error))
            throw new IOException(error);
    }

    private static bool TrySend(PawnIoModule module, uint message, uint milliwatts, out string error)
    {
        if (message is not (SetSlowPpt or SetFastPpt) || milliwatts < MinLimitW * 1000u || milliwatts > MaxLimitW * 1000u)
            throw new InvalidDataException("SMU 命令或功耗参数超出允许范围。");
        error = "";
        // Match the published Dragon Range mailbox flow and wait for an idle response
        // before clearing the response register, so we do not overwrite another command.
        var idle = false;
        for (var i = 0; i < 8192; i++)
        {
            if (!Read32(module, Mp1Response, out var current))
            {
                error = "PawnIO 无法读取 SMU 当前状态。";
                return false;
            }
            if (current != 0)
            {
                idle = true;
                break;
            }
        }
        if (!idle)
        {
            error = "SMU 邮箱没有进入空闲状态。";
            return false;
        }
        if (!Write32(module, Mp1Response, 0))
        {
            error = "PawnIO 无法清除 SMU 应答寄存器。";
            return false;
        }

        // Fill all six mailbox argument words. Only arg0 carries the requested mW,
        // while zeroing the remaining words avoids inheriting stale data from another client.
        for (var i = 0; i < 6; i++)
            if (!Write32(module, Mp1Arguments + (uint)(i * 4), i == 0 ? milliwatts : 0))
            {
                error = "PawnIO 无法写入 SMU 参数寄存器。";
                return false;
            }
        if (!Write32(module, Mp1Message, message))
        {
            error = "PawnIO 无法发送 SMU 命令。";
            return false;
        }

        for (var i = 0; i < 8192; i++)
        {
            if (!Read32(module, Mp1Response, out var response))
            {
                error = "PawnIO 无法读取 SMU 应答。";
                return false;
            }
            if (response == 0) continue;
            if (response == 1) return true;
            error = $"SMU 返回状态 0x{response:X}。";
            return false;
        }

        error = "SMU 在轮询期限内没有应答。";
        return false;
    }

    private static bool Read32(PawnIoModule module, uint address, out uint value)
    {
        value = 0;
        if (!module.TryExecute("ioctl_read_smu_register", [address], 1, out var output, out _)) return false;
        value = unchecked((uint)output[0]);
        return true;
    }

    private static bool Write32(PawnIoModule module, uint address, uint value)
        => module.TryExecute("ioctl_write_smu_register", [address, value], 0, out _, out _);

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
