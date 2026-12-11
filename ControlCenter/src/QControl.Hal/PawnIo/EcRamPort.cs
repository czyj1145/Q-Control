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
        var r = ReadDetailed(addr, len);
        return r.Ok ? r.Data : null;
    }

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

    /// <summary>
    /// 和 <see cref="Read"/> 一样，但**失败也留进度**。
    ///
    /// 为什么要这个：以前只有"整段成功 / 整段失败"两态，日志里就一句"读不到 EC RAM"，
    /// 分不清是端口根本没被 LPC 解码（本机实测状态口恒 0x08、OBF 永不来）、
    /// EC 真忙（IBF 常置）、还是读了几十个字节才断（时序/争用）。
    /// </summary>
    public static EcRamRead ReadDetailed(int addr, int len)
    {
        if (addr < 0 || len <= 0 || addr + len > 0x100)
            return new EcRamRead { Total = Math.Max(len, 0), FirstFailAddr = addr, Error = "地址越界" };

        lock (Gate)
        {
            var mod = Ensure();
            if (mod is null)
                return new EcRamRead { Total = len, FirstFailAddr = addr, Error = _error ?? "PawnIO 不可用" };

            using var ecLock = EcMutex.Acquire();
            var buf = new byte[len];
            var ok = 0;
            for (var i = 0; i < len; i++)
            {
                if (!TryReadByte(mod, (byte)(addr + i), out buf[i], out var why))
                {
                    _error = $"读 0x{addr + i:X2} 失败：{why}";
                    return new EcRamRead
                    {
                        Total = len, OkCount = ok, FirstFailAddr = addr + i, Error = _error,
                    };
                }
                ok++;
            }
            _error = null;
            return new EcRamRead { Data = buf, OkCount = ok, Total = len, FirstFailAddr = -1 };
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

            // ⚠️ 没抢到 Access_EC 就**到此为止**：下面两条是会改 EC 会话状态的命令，
            //    ACPI.sys 的事务跑到一半时插进去，打断的是它那条（读可以脏一次，写不行）。
            //    本类开头"拿不到也别死等"的前提是只做读，别把它当成写端口的通行证。
            if (!ecLock.Held)
                return sb.Append("; 0x83/0x84 未尝试（没拿到 Access_EC，写端口会打断 ACPI 的事务）").ToString();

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

    /// <summary>
    /// 只读诊断：**不写任何端口**，只连续看一段时间状态口/数据口，然后给一句人话结论。
    ///
    /// 和 <see cref="Probe"/> 的分工：Probe 会往 0x66 写 0x83（BD_EC 清 burst）和 0x84，
    /// 属于"试着救一下"；这个方法只观察，用来回答"到底是哪一环不通"。
    /// </summary>
    public static EcRamDiagnosis Diagnose()
    {
        lock (Gate)
        {
            var mod = Ensure();
            if (mod is null)
            {
                return new EcRamDiagnosis
                {
                    ModuleOk = false,
                    ModuleError = _error,
                    Verdict = "PawnIO 不可用：" + (_error ?? "未知原因")
                              + "（没装驱动、或进程不是管理员 —— 这个口子要 ring0）",
                };
            }

            using var ecLock = EcMutex.Acquire();
            var held = ecLock.Held;

            var st = new Dictionary<byte, int>();
            var dt = new Dictionary<byte, int>();
            var obSeen = false;
            var ibfStuck = true;
            var burstStuck = true;
            var anyError = (string?)null;
            const int samples = 40;

            for (var i = 0; i < samples; i++)
            {
                if (!ReadPort(mod, PortStatus, out var s, out var why)) { anyError = why; break; }
                if (!ReadPort(mod, PortData, out var d, out var why2)) { anyError = why2; break; }

                var sb = (byte)s;
                var db = (byte)d;
                st[sb] = st.TryGetValue(sb, out var c1) ? c1 + 1 : 1;
                dt[db] = dt.TryGetValue(db, out var c2) ? c2 + 1 : 1;

                if ((sb & 0x01) != 0) obSeen = true;   // OBF：EC 有输出
                if ((sb & 0x02) == 0) ibfStuck = false; // IBF：EC 在收
                if ((sb & 0x08) == 0) burstStuck = false; // bit3 = burst
                Thread.Sleep(5);
            }

            if (anyError is not null)
            {
                return new EcRamDiagnosis
                {
                    ModuleOk = true, AccessEcHeld = held, ModuleError = anyError,
                    Verdict = "端口读失败：" + anyError + "（模块拒绝或不支持这个端口）",
                };
            }

            var statusPattern = Pattern(st);
            var dataPattern = Pattern(dt);
            var firstStatus = st.Keys.OrderByDescending(k => st[k]).First();

            string verdict;
            if (ibfStuck)
            {
                verdict = $"状态口 bit1(IBF) 常置（恒 0x{firstStatus:X2}）：EC 一直被占着 —— "
                          + "要么 ACPI 正在跑事务，要么别的进程在轮询。这不是端口不通，"
                          + "先把控制中心/原厂软件停掉再读。";
            }
            else if (!obSeen && st.Count == 1 && burstStuck)
            {
                verdict = $"状态口恒 0x{firstStatus:X2}（bit3 = burst 常置）、IBF/OBF 从不翻转、"
                          + $"数据口恒 {dataPattern} ⇒ 两种可能，且都不是「EC 忙」："
                          + "① 上一次会话把 burst 开着没关（Probe 里那条 BD_EC 0x83 可以试着清）；"
                          + "② 0x62/0x66 根本没被 LPC 解码到 EC —— 本机读数走的是 GMWMI 那条路，"
                          + "ACPI 端口是另一条，不通也不影响正常采样。";
            }
            else if (!obSeen && st.Count > 1)
            {
                verdict = $"端口在动（状态采样到 {st.Count} 种值：{statusPattern}），但 OBF 没为我们立起来 —— "
                          + $"多半抢不到 Access_EC（本次{(held ? "拿到了" : "没拿到")}）。"
                          + "先停掉控制中心再试。";
            }
            else if (!obSeen)
            {
                verdict = $"状态口恒 0x{firstStatus:X2}、数据口恒 {dataPattern}，端口没有任何应答 ⇒ 不是时序问题。";
            }
            else
            {
                verdict = "能看到 OBF 翻转（说明端口是活的），失败原因在读取时序/争用："
                          + $"状态采样 {statusPattern}。";
            }

            return new EcRamDiagnosis
            {
                ModuleOk = true,
                AccessEcHeld = held,
                StatusPattern = statusPattern,
                StatusDistinct = st.Count,
                BurstStuck = burstStuck,
                IbfStuck = ibfStuck,
                ObSeen = obSeen,
                DataPattern = dataPattern,
                Verdict = verdict,
            };
        }
    }

    /// <summary>把"采样到的值 → 次数"压成 `08×37 00×3` 这种一行字。</summary>
    private static string Pattern(Dictionary<byte, int> m)
        => string.Join(" ", m.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key:X2}×{kv.Value}"));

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

    /// <summary>
    /// 一次只读观察的结论。字段都是"给排障看的证据"，UI 直接展示 <see cref="Verdict"/> 即可。
    /// </summary>
    public sealed class EcRamDiagnosis
    {
        /// <summary>PawnIO 模块是否可用（false 时 <see cref="ModuleError"/> 是原因）。</summary>
        public bool ModuleOk { get; init; }

        public string? ModuleError { get; init; }

        /// <summary>是否拿到了 ACPI 的 `Global\Access_EC` 互斥体（拿不到就是和 ACPI.sys 抢）。</summary>
        public bool AccessEcHeld { get; init; }

        /// <summary>状态口 0x66 的采样分布，例如 `08×40`。</summary>
        public string StatusPattern { get; init; } = "";

        public int StatusDistinct { get; init; }

        /// <summary>bit3 是否常置（burst 没退出）。</summary>
        public bool BurstStuck { get; init; }

        /// <summary>bit1 是否常置（EC 一直在"收"，即被占）。</summary>
        public bool IbfStuck { get; init; }

        /// <summary>这段时间里有没有见过 bit0（EC 回过数据）。</summary>
        public bool ObSeen { get; init; }

        /// <summary>数据口 0x62 的采样分布。</summary>
        public string DataPattern { get; init; } = "";

        /// <summary>一句人话结论 —— 排障时只读这一行。</summary>
        public string Verdict { get; init; } = "";
    }

    /// <summary>和 ACPI.sys 抢 EC 用的互斥体；拿不到就继续（读操作宁可脏一次也不阻塞采样）。</summary>
    private readonly struct EcMutex : IDisposable
    {
        private readonly Mutex? _m;
        private readonly bool _held;

        private EcMutex(Mutex? m, bool held) { _m = m; _held = held; }

        /// <summary>这次有没有真的拿到（拿不到说明 ACPI 正在跑事务，读到的可能是残影）。</summary>
        public bool Held => _held;

        public static EcMutex Acquire()
        {
            foreach (var name in new[] { @"Global\Access_EC", "Access_EC" })
            {
                Mutex? m;
                try
                {
                    m = Mutex.OpenExisting(name);
                }
                catch (WaitHandleCannotBeOpenedException) { continue; }
                catch (UnauthorizedAccessException) { continue; }

                try
                {
                    return new EcMutex(m, m.WaitOne(500));
                }
                catch (AbandonedMutexException)
                {
                    // ⚠️ 这个异常不是"没拿到"：它表示**本线程已经取得**了互斥体
                    //    （上一个持有者崩溃时没放）。当成没拿到 = 线程永久持有它而不释放，
                    //    而持有者是长驻的采样线程 ⇒ ACPI.sys 的 EC 事务（含关机那一条）全被堵死。
                    return new EcMutex(m, true);
                }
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
