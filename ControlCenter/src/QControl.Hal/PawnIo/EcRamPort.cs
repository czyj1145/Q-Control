using System.Runtime.InteropServices;

namespace QControl.Hal.PawnIo;

/// <summary>
/// 直接读写 ACPI EC 的 RAM（端口 0x62 / 0x66，走 PawnIO 的官方 <c>LpcACPIEC</c> 模块）。
///
/// **为什么需要它**：WMI 那条 <c>RW_GMWMI</c> 通道（0xFA00 读 / 0xFB00 写）只放行固件
/// 写死的那十来条命令（0x0100 背光、0x0200~0x0207 状态、0x0300 性能、0x0400）。
/// DSDT 里 EC 的字段表（<c>ERAM</c>，见 <c>_tmp/acpi</c> 的解析）另有 250 字节原始 RAM ——
/// 电池容量、风扇占空比、面板型号都在里面，其中一部分 ACPI 从不引用，只有直接读 RAM 才看得到。
/// 想验证「固件到底有没有留充电上限」这类问题，这是唯一的只读手段。
///
/// ⚠️ **协议**：0x62 = 数据，0x66 = 状态/命令；0x66 bit0 = OBF、bit1 = IBF。
///    读：等 IBF 清 → 0x62 写地址 → 等 IBF 清 → 0x66 写 0x80(RD_EC) → 等 OBF 置 → 读 0x62。
/// ⚠️ **必须和 ACPI.sys 互斥**：拿 <c>Global\Access_EC</c> 互斥体（RW 系工具的惯例）。
///    拿不到也别死等 —— 顶多读到一次脏数据，不写的话没有副作用。
/// ⚠️ 这里**只提供读**。写 EC RAM 会直接改风扇/灯效/性能这些活字段，没有白名单就是拿整机赌。
/// </summary>
public static class EcRamPort
{
    private const byte PortData = 0x62;
    private const byte PortStatus = 0x66;
    private const byte CmdReadEc = 0x80;

    private static readonly object Gate = new();
    private static PawnIoModule? _mod;
    private static bool _tried;
    private static string? _error;

    /// <summary>上一次失败的原因（人话）。</summary>
    public static string? LastError { get { lock (Gate) return _error; } }

    private static PawnIoModule? Ensure()
    {
        if (_tried) return _mod;
        _tried = true;
        _mod = PawnIo.LoadModule("LpcACPIEC");
        if (_mod is null) _error = PawnIo.LastError ?? "加载 LpcACPIEC 模块失败";
        return _mod;
    }

    /// <summary>
    /// 读一段 EC RAM。<paramref name="addr"/> + <paramref name="len"/> 必须落在 0x00~0xFF。
    /// 失败返回 null（原因见 <see cref="LastError"/>），**绝不返回全 0 冒充数据**。
    /// </summary>
    public static byte[]? Read(int addr, int len)
    {
        if (addr < 0 || len <= 0 || addr + len > 0x100) { _error = "地址越界"; return null; }

        lock (Gate)
        {
            var mod = Ensure();
            if (mod is null) return null;

            using var ecLock = EcMutex.Acquire();
            var buf = new byte[len];
            for (var i = 0; i < len; i++)
            {
                if (!TryReadByte(mod, (byte)(addr + i), out buf[i], out var why))
                {
                    _error = $"读 0x{addr + i:X2} 失败：{why}";
                    return null;
                }
            }
            _error = null;
            return buf;
        }
    }

    /// <summary>
    /// 诊断：把状态口 / 数据口的原始读数打出来（读失败时用）。
    /// 正常机器上 status 应有 bit3(ACPI 模式) 之类固定位；全 0 说明端口根本没被 LPC 解码到。
    /// </summary>
    public static string Probe()
    {
        lock (Gate)
        {
            var mod = Ensure();
            if (mod is null) return "模块不可用：" + _error;

            using var ecLock = EcMutex.Acquire();
            var sb = new System.Text.StringBuilder();
            sb.Append("status(0x66)=");
            for (var i = 0; i < 5; i++)
            {
                if (!ReadPort(mod, PortStatus, out var s, out var why)) { sb.Append(" ERR:" + why); break; }
                sb.Append($" {s:X2}");
                Thread.Sleep(2);
            }
            sb.Append("; data(0x62)=");
            for (var i = 0; i < 3; i++)
            {
                if (!ReadPort(mod, PortData, out var d, out var why)) { sb.Append(" ERR:" + why); break; }
                sb.Append($" {d:X2}");
                Thread.Sleep(2);
            }

            // 状态 bit3 = burst 模式。恒 1 说明上一次会话把 burst 开着没关（或端口根本不是 EC）。
            // 试着发 BD_EC(0x83) 关掉，再看状态是否回落。
            if (WritePort(mod, PortStatus, 0x83, out var wb))
            {
                Thread.Sleep(20);
                if (ReadPort(mod, PortStatus, out var s3, out _)) sb.Append($"; after 0x83(BD_EC) status={s3:X2}");
            }
            else sb.Append("; 0x83 写失败：" + wb);

            // 试着发「读 ACPI 版本」0x84，看 OBF 会不会立起来
            if (WritePort(mod, PortStatus, 0x84, out var w))
            {
                Thread.Sleep(30);
                if (ReadPort(mod, PortStatus, out var s2, out _))
                {
                    sb.Append($"; after 0x84 status={s2:X2}");
                    if (ReadPort(mod, PortData, out var d2, out _)) sb.Append($" data={d2:X2}");
                }
            }
            else sb.Append("; 0x84 写失败：" + w);

            return sb.ToString();
        }
    }

    private static bool TryReadByte(PawnIoModule mod, byte addr, out byte value, out string why)
    {
        value = 0;
        why = "";

        if (!WaitStatus(mod, ibfClear: true, out why)) return false;
        if (!WritePort(mod, PortData, addr, out why)) return false;
        if (!WaitStatus(mod, ibfClear: true, out why)) return false;
        if (!WritePort(mod, PortStatus, CmdReadEc, out why)) return false;
        if (!WaitStatus(mod, ibfClear: false, out why)) return false;
        if (!ReadPort(mod, PortData, out var v, out why)) return false;

        value = (byte)v;
        return true;
    }

    private static bool WaitStatus(PawnIoModule mod, bool ibfClear, out string why)
    {
        why = "";
        var deadline = Environment.TickCount64 + 60;
        var want = ibfClear ? 0x02 : 0x01;
        while (Environment.TickCount64 < deadline)
        {
            if (!ReadPort(mod, PortStatus, out var s, out why)) return false;
            var ok = ibfClear ? (s & want) == 0 : (s & want) != 0;
            if (ok) return true;
            Thread.Sleep(1);
        }
        why = ibfClear ? "IBF 一直不清（EC 忙 / ACPI 正在访问）" : "OBF 一直不来（EC 没有应答）";
        return false;
    }

    private static bool ReadPort(PawnIoModule mod, byte port, out int value, out string why)
    {
        why = "";
        if (mod.TryExecute("ioctl_pio_read", [(ulong)port], 1, out var o, out var hr))
        {
            value = (int)(o[0] & 0xFF);
            return true;
        }
        value = 0;
        why = $"端口读 0x{port:X2} HR=0x{hr:X8}";
        return false;
    }

    private static bool WritePort(PawnIoModule mod, byte port, byte val, out string why)
    {
        why = "";
        if (mod.TryExecute("ioctl_pio_write", [(ulong)port, val], 0, out _, out var hr)) return true;
        why = $"端口写 0x{port:X2} HR=0x{hr:X8}";
        return false;
    }

    /// <summary>和 ACPI.sys 抢 EC 用的互斥体；拿不到就继续（读操作宁可脏一次也不阻塞采样）。</summary>
    private readonly struct EcMutex : IDisposable
    {
        private readonly Mutex? _m;
        private readonly bool _held;

        private EcMutex(Mutex? m, bool held) { _m = m; _held = held; }

        public static EcMutex Acquire()
        {
            foreach (var name in new[] { @"Global\Access_EC", "Access_EC" })
            {
                try
                {
                    var m = Mutex.OpenExisting(name);
                    return new EcMutex(m, m.WaitOne(500));
                }
                catch (WaitHandleCannotBeOpenedException) { }
                catch (UnauthorizedAccessException) { }
                catch (AbandonedMutexException) { return new EcMutex(null, false); }
            }
            return new EcMutex(null, false);
        }

        public void Dispose()
        {
            if (_m is null) return;
            if (_held) { try { _m.ReleaseMutex(); } catch { } }
            _m.Dispose();
        }
    }
}
