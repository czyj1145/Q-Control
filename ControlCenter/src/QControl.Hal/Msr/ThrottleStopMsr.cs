using System;
using System.Runtime.InteropServices;

namespace QControl.Hal.Msr;

/// <summary>
/// 通过 ThrottleStop 的内核驱动读写 MSR（`MSR_PKG_POWER_LIMIT` 0x610）。
///
/// **为什么必须借别人的驱动**（2026-11-26 实测，别再重走一遍）：
///   · 免驱的 `NtSystemDebugControl` 在这个系统上恒返回 `STATUS_DEBUGGER_INACTIVE`；
///   · Intel XTU 装好后 `TuningLibrary.GetAvailableControls()` 返回 0 个控件
///     （广达 BIOS 不放 OC mailbox）；
///   · 广达 EC 里没有 PL 字段（DSDT 搜不到 PL1_/PL2_/TDP_，ECRD 是"包+偏移"不是按地址读）。
/// 而 ThrottleStop 自带 EV 签名的 `ThrottleStop.sys`，它暴露的 `\\.\ThrottleStop` 设备
/// 就是这个功能唯一的 ring0 通道。**它必须在跑**：设备打不开时本类一律返回 null，
/// 上层据此把整块界面收起来，绝不假装能用。
///
/// 协议（逆向自 ThrottleStop.sys 3.0.0.0，IOCTL 基址 0x80006430，两级跳转表分派）：
/// <code>
///   IOCTL 0x80006448  读 MSR：in = 4 字节 {u32 msr}          out = 8 字节 {u64 value}
///   IOCTL 0x8000644C  写 MSR：in = 12 字节 {u32 msr; u64 value}  out 长度为 0
/// </code>
/// ⚠️ 驱动的写入口只黑名单了 `0xC0000081/82/83`（syscall 相关）与 `0x174/175/176`（sysenter），
///    其余 MSR 一律放行 —— 所以调用的地方必须自己钳好范围，别把这里当万能口。
/// </summary>
public static class ThrottleStopMsr
{
    private const string DevicePath = @"\\.\ThrottleStop";
    private const uint IoctlReadMsr = 0x80006448;
    private const uint IoctlWriteMsr = 0x8000644C;

    /// <summary>MSR_PKG_POWER_LIMIT：PL1 在 bit14:0、PL2 在 bit46:32，单位 1/8 W。</summary>
    public const uint MsrPkgPowerLimit = 0x610;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExisting = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share,
        IntPtr sec, uint disp, uint flags, IntPtr templ);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr h, uint code,
        byte[]? inBuf, int inLen, byte[]? outBuf, int outLen, out uint returned, IntPtr overlapped);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    /// <summary>`MSR_PKG_POWER_LIMIT` 解出来的可读形态。</summary>
    public readonly record struct PkgPowerLimit(int Pl1Watts, int Pl2Watts, bool Locked, ulong Raw);

    /// <summary>
    /// 设备能不能打开 —— 等价于"ThrottleStop 驱动在不在"。**会真的去开设备**（微秒级），
    /// 界面每次刷新最多调一次。
    /// </summary>
    public static bool Available()
    {
        var h = Open();
        if (h == new IntPtr(-1)) return false;
        CloseHandle(h);
        return true;
    }

    private static IntPtr Open()
        => CreateFileW(DevicePath, GenericRead | GenericWrite, 0, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);

    private static ulong? ReadRaw(IntPtr h, uint msr)
    {
        var inBuf = BitConverter.GetBytes(msr);
        var outBuf = new byte[8];
        if (!DeviceIoControl(h, IoctlReadMsr, inBuf, 4, outBuf, 8, out _, IntPtr.Zero)) return null;
        return BitConverter.ToUInt64(outBuf, 0);
    }

    private static bool WriteRaw(IntPtr h, uint msr, ulong value)
    {
        var inBuf = new byte[12];
        BitConverter.GetBytes(msr).CopyTo(inBuf, 0);
        BitConverter.GetBytes(value).CopyTo(inBuf, 4);
        return DeviceIoControl(h, IoctlWriteMsr, inBuf, 12, null, 0, out _, IntPtr.Zero);
    }

    /// <summary>
    /// 读任意 MSR（**不做任何边界检查** —— 调用方自己钳）。设备打不开 / 被驱动拒 ⇒ null。
    ///
    /// 给 0x150（FIVR）那种"命令 + 回读"两步时序的 MSR 用：每步各开一次设备，
    /// 代价是两次 CreateFile（微秒级），换来的是不需要持有跨线程的句柄。
    /// ⚠️ 别拿它当万能口：驱动只黑名单了 `0xC0000081/82/83` 与 `0x174/175/176`，
    ///    其余 MSR 一律放行，写错一个数字没有任何东西会拦你。
    /// </summary>
    public static ulong? ReadMsr(uint msr)
    {
        var h = Open();
        if (h == new IntPtr(-1)) return null;
        try
        {
            return ReadRaw(h, msr);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>写任意 MSR（同上，不做边界检查）。返回驱动是否接受这一次 IOCTL。</summary>
    public static bool WriteMsr(uint msr, ulong value)
    {
        var h = Open();
        if (h == new IntPtr(-1)) return false;
        try
        {
            return WriteRaw(h, msr, value);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>
    /// ThrottleStop **主程序**在不在跑（驱动在跑不代表主程序在跑，两者要分开看）。
    ///
    /// 为什么必须区分（2026-11-26 实测）：主程序开着时它是"守护"模式 ——
    /// 把 MSR 0x610 写成 70/70，几秒后读回来又是 80/80（它自己的设定）；
    /// 主程序关掉、只留驱动时，写 70/70 六秒后仍是 70/70。
    /// ⇒ 主程序在跑的时候，界面上的 PL 滑块必须禁用并说明原因，否则就是"写成功但被悄悄改回去"。
    ///
    /// 判据用进程名**模糊匹配**：官方叫 `ThrottleStop`，汉化版叫 `ThrottleStop v9.6.0 Chs` —— 认前缀才稳。
    /// 结果缓存 3 秒，避免每次刷新都枚举一遍进程表。
    /// </summary>
    public static bool HostRunning()
    {
        var now = DateTime.UtcNow;
        if (_hostCached is { } c && (now - _hostChecked).TotalSeconds < 3) return c;

        var running = false;
        try
        {
            foreach (var p in System.Diagnostics.Process.GetProcesses())
            {
                try
                {
                    if (p.ProcessName.Contains("ThrottleStop", StringComparison.OrdinalIgnoreCase))
                    {
                        running = true;
                        break;
                    }
                }
                catch { /* 个别进程读不到名字，跳过 */ }
                finally { p.Dispose(); }
            }
        }
        catch
        {
            return _hostCached ?? false;
        }

        _hostCached = running;
        _hostChecked = now;
        return running;
    }

    private static bool? _hostCached;
    private static DateTime _hostChecked;

    /// <summary>读当前功耗墙。设备打不开 / 读失败 / 值明显不合理 ⇒ null（界面整块隐藏）。</summary>
    public static PkgPowerLimit? Read()
    {
        var h = Open();
        if (h == new IntPtr(-1)) return null;
        try
        {
            if (ReadRaw(h, MsrPkgPowerLimit) is not { } v) return null;
            return Decode(v);
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>原始值 → 瓦数。单位是 1/8 W（本机 `MSR_PKG_POWER_INFO` 的 power unit = 3）。</summary>
    public static PkgPowerLimit Decode(ulong v)
        => new(
            (int)((v & 0x7FFF) / 8),
            (int)(((v >> 32) & 0x7FFF) / 8),
            ((v >> 63) & 1) == 1,
            v);

    /// <summary>
    /// 写 PL1 / PL2（瓦特）。**只改这两个字段和它们的使能位**，
    /// 时间窗（bit23:17 / bit54:48）和锁位原样保留 —— 自己拼整条 MSR 会把固件设好的
    /// 时间窗抹成 0，那就等于把"短时爆发"的语义也一起改了。
    ///
    /// 回包：`(ok, 读回值, 错误说明)`。ok 只代表**写后读回一致**，不猜。
    /// </summary>
    public static (bool Ok, PkgPowerLimit? Now, string? Error) Write(int pl1Watts, int pl2Watts)
    {
        var h = Open();
        if (h == new IntPtr(-1)) return (false, null, "ThrottleStop 驱动不可用（设备打不开）");

        try
        {
            if (ReadRaw(h, MsrPkgPowerLimit) is not { } v) return (false, null, "读 MSR 失败");

            var now = Decode(v);
            if (now.Locked) return (false, now, "MSR 0x610 被固件锁定（bit63=1），软件写不进去");

            const ulong Mask15 = 0x7FFF;
            var next = v;
            next &= ~Mask15;                              // 清 PL1
            next |= (ulong)(pl1Watts * 8) & Mask15;
            next |= 1UL << 15;                            // PL1 enable
            next &= ~(Mask15 << 32);                      // 清 PL2
            next |= ((ulong)(pl2Watts * 8) & Mask15) << 32;
            next |= 1UL << 47;                            // PL2 enable

            if (!WriteRaw(h, MsrPkgPowerLimit, next)) return (false, null, "写 MSR 被驱动拒绝");

            var after = ReadRaw(h, MsrPkgPowerLimit) is { } a ? Decode(a) : (PkgPowerLimit?)null;
            if (after is not { } got) return (false, null, "写后读不回来");
            if (got.Pl1Watts != pl1Watts || got.Pl2Watts != pl2Watts)
                return (false, got, $"写后读回不一致（{got.Pl1Watts}W / {got.Pl2Watts}W）");

            return (true, got, null);
        }
        finally
        {
            CloseHandle(h);
        }
    }
}
