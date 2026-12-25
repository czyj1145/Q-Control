// EC 一次性取证工具 —— 目的只有一个：卡死时在磁盘上留下"凶手是谁"。
//
// 编译（不需要装 .NET SDK，用系统自带的 csc）：
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /optimize+ ^
//     /r:System.Management.dll /out:EcForensic.exe EcForensic.cs
//
// 用法（按阶段，别跳）：
//   EcForensic.exe                   只读通读（默认，不含 0x0207、不含任何写）
//   EcForensic.exe --allow-sys       额外发一条 0x0207（高危，放最后）
//   EcForensic.exe --allow-write     额外做一次 0x0300 写回原值（最高危）
//   EcForensic.exe --peek            只读一次 BufferBytes，不 Put —— 卡死后用它分层
//
// 产出：C:\ProgramData\ec-forensic\journal.tsv   （每次运行覆盖，先自动备份上一次）
//       C:\ProgramData\ec-forensic\wedge.txt     （只有卡死时才会出现）
//
// 退出码（**别把 4 当成卡死**）：
//   0 = 全部通过      1 = 探针失败/通道不稳      3 = 真的卡死（wedge.txt 同时出现）
//   4 = 某条命令的帧不可信（回显/长度不符）      9 = 其它异常      2 = 原厂进程在跑，拒绝运行
//
// 三条设计红线，改代码时别动：
//   1. SEND 行必须**先落盘再 Put**（write-ahead）。Put 不返回时，磁盘上最后一条
//      没有配对 RESP 的 SEND 就是凶手 —— 这是唯一能对抗"卡住后进程动不了"的办法。
//   2. 每条新命令之前必发一条 0x0200 探针。探针成功 → 候选 → 断崖，则唯一变化的
//      变量就是那条候选，"嫌疑"才变成"因果"。
//   3. 看门狗用**独立线程 + 独立文件**，2 秒不动就写 wedge.txt 并硬退。
//      不走 finally、不 Dispose、不碰缓冲区、不重试 —— 任何"优雅收尾"都可能
//      在已经卡住的通道上再 Put 一次。

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Text;
using System.Threading;

static class EcForensic
{
    const string NS = @"root\WMI";
    const string CLS = "RW_GMWMI";
    const string INST = @"ACPI\PNP0C14\0x1_0";

    /// <summary>一次往返超过这个毫秒数就判定通道卡住。正常 10~15 ms，慢也到不了 300。</summary>
    const int RttLimitMs = 2000;

    static readonly string Dir = @"C:\ProgramData\ec-forensic";
    static readonly string JournalPath = Path.Combine(Dir, "journal.tsv");
    static readonly string WedgePath = Path.Combine(Dir, "wedge.txt");

    static ManagementScope _scope;
    static ManagementClass _cls;
    static string _instPath;
    static FileStream _fs;
    static StreamWriter _log;
    static readonly Stopwatch _clock = Stopwatch.StartNew();

    // 看门狗只读这两个值，不碰任何 COM / 锁
    static long _inflightSeq;     // 0 = 当前没有在途命令
    static long _inflightStart;   // _clock.ElapsedTicks

    static bool _allowWrite, _allowSys, _peekOnly;
    /// <summary>
    /// 把不回显的那几条读命令的应答解出来（a0/a1/a2 都是 **uint16 字**，不是 uint32）。
    ///
    /// <para>
    /// 0x0201：a0 = 能力等级（原厂按 &gt;=260 显示页 / &gt;=262 新模式 / &gt;=512 自定义风扇三段门控），
    /// a2 = SKU。0x0202：a0 = 另一个能力号，a4/a5/a6 是 HSR/DDS/Camera 状态位。
    /// 依据见机型档案的 notes 与 2026-12-09 G15 实测（0x0201 → 00 02 | 00 00 | 3A 00 ⇒ 512 / 58）。
    /// </para>
    /// </summary>
    static void Decode(ushort sub)
    {
        var r = _lastResp;
        if (r == null || r.Length != 32) return;
        var a0 = BitConverter.ToUInt16(r, 0);
        var a1 = BitConverter.ToUInt16(r, 2);
        var a2 = BitConverter.ToUInt16(r, 4);
        var line = "      ⇒ a0=" + a0 + " a1=" + a1 + " a2=" + a2;
        if (sub == 0x0201) line += "   [能力等级=" + a0 + "  SKU=" + a2 + " (0x" + a2.ToString("X2") + ")]";
        Console.WriteLine(line);
        Emit(0, "DECODE", Hex(sub), "", 0, "a0=" + a0 + " a1=" + a1 + " a2=" + a2);
        FlushHard();
    }

    static byte[] _lastResp;

    static int Main(string[] args)
    {
        _peekOnly = args.Contains("--peek");
        _allowSys = args.Contains("--allow-sys");
        _allowWrite = args.Contains("--allow-write");

        Directory.CreateDirectory(Dir);
        if (File.Exists(JournalPath))
            File.Copy(JournalPath, JournalPath + "." + DateTime.Now.ToString("HHmmss") + ".bak", true);

        if (_peekOnly) return PeekOnly();

        if (VendorRunning(out var who))
        {
            Console.WriteLine("拒绝运行：原厂进程还在跑 —— " + who);
            Console.WriteLine("请先全部退出（ControlCenter.exe / ControlCenterDaemon.exe / CdsOSrv.exe）。");
            return 2;
        }

        _fs = new FileStream(JournalPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite);
        _log = new StreamWriter(_fs, new UTF8Encoding(false));

        StartWatchdog();

        try
        {
            Connect();
            Emit(0, "BEGIN", "", "", 0,
                "ver=1 allowSys=" + _allowSys + " allowWrite=" + _allowWrite +
                " admin=" + IsAdmin() + " plan=" + Plan());

            // ── 第一段：先证明通道稳。连续三次状态读 ────────────────────────
            for (var i = 0; i < 3; i++)
            {
                if (!Probe("baseline" + (i + 1))) return Finish(1);
                Thread.Sleep(1000);      // 原厂是 6.3 秒一次，1 秒已是最低
            }

            // ── 第二段：只读命令逐条引入，每条前面带探针 ────────────────────
            ushort[] reads = { 0x0201, 0x0202, 0x0203 };   // sku / read_perf / gfx
            foreach (var sub in reads)
            {
                if (!Probe("before-" + Hex(sub))) return Finish(1);
                if (!Step(0xFA00, sub, null, true, "read")) return Finish(4);
                Decode(sub);
                Thread.Sleep(3000);
            }

            // ── 第三段：0x0207（本次重点嫌疑，默认不发）─────────────────────
            if (_allowSys)
            {
                if (!Probe("before-0207")) return Finish(1);
                if (!Step(0xFA00, 0x0207, null, true, "read-sys")) return Finish(4);
                Thread.Sleep(3000);
            }

            // ── 第四段：0x0300 写回原值（默认不做）──────────────────────────
            if (_allowWrite)
            {
                var cur = ReadPerfMode();
                if (cur == null)
                {
                    Emit(0, "SKIP", "", "", 0, "读不到当前性能档 ⇒ 不做写测试（没有原值就没法写回）");
                }
                else
                {
                    if (!Probe("before-0300")) return Finish(1);
                    if (!Step(0xFB00, 0x0300, Frame(0xFB00, 0x0300, (uint)cur.Value), false,
                              "write-perf-restore-" + cur.Value)) return Finish(4);
                    Thread.Sleep(3000);
                    if (!Probe("after-0300")) return Finish(1);
                }
            }

            Emit(0, "END", "", "", 0, "全部通过");
            return Finish(0);
        }
        catch (Exception e)
        {
            try { Emit(0, "FATAL", "", "", 0, e.GetType().Name + ": " + e.Message); } catch { }
            return Finish(9);
        }
    }

    // ============================================================ 单条命令

    /// <summary>0x0200 探针：通道活着吗、这一帧可信吗。</summary>
    static bool Probe(string why)
    {
        if (!Step(0xFA00, 0x0200, null, true, "probe/" + why)) return false;
        var r = _lastResp;
        if (r == null) return false;

        // 帧完成判据：实测 EC 是逐字节往共享缓冲区里填的，[20]=0 说明还没填完
        if (r[20] == 0)
        {
            Emit(0, "DROP", Hex(0x0200), ToHex(r), 0, "byte20=0 ⇒ 这一帧没填完，丢弃");
            return false;
        }
        var cpu = r[4];
        var gpu = r[8];
        var f1 = BitConverter.ToUInt32(r, 12);
        var f2 = BitConverter.ToUInt32(r, 16);
        if (cpu > 110 || gpu > 110 || f1 > 8000 || f2 > 8000)
        {
            Emit(0, "DROP", Hex(0x0200), ToHex(r), 0,
                 "越界 cpu=" + cpu + " gpu=" + gpu + " f1=" + f1 + " f2=" + f2);
            return false;
        }
        return true;
    }

    /// <summary>发一条命令。返回 false = 通道已经不可用，调用方必须立刻收手。</summary>
    static bool Step(ushort grp, ushort sub, byte[] req, bool verifyEcho, string tag)
    {
        if (req == null) req = Frame(grp, sub, 0);
        var seq = ++_seq;

        // ① 先落盘，再 Put —— 顺序不能反
        Emit(seq, "SEND", ToHex(req), "", 0,
             tag + " grp=" + grp.ToString("X4") + " sub=" + sub.ToString("X4"));
        FlushHard();

        Volatile.Write(ref _inflightStart, _clock.ElapsedTicks);
        Interlocked.Exchange(ref _inflightSeq, seq);

        var sw = Stopwatch.StartNew();
        byte[] resp;
        try
        {
            resp = ExchangeOnce(req);
        }
        catch (Exception e)
        {
            Interlocked.Exchange(ref _inflightSeq, 0);
            Emit(seq, "ERR", ToHex(req), "", sw.Elapsed.TotalMilliseconds,
                 e.GetType().Name + ": " + e.Message);
            FlushHard();
            Console.WriteLine("[" + seq + "] 失败：" + e.GetType().Name + " — 已停手，不再重试。");
            return false;
        }
        Interlocked.Exchange(ref _inflightSeq, 0);
        sw.Stop();

        var rtt = sw.Elapsed.TotalMilliseconds;
        Emit(seq, "RESP", "", ToHex(resp), rtt, resp.Length == 32 ? "len=32" : "len=" + resp.Length);
        FlushHard();

        if (resp.Length != 32)
        {
            Console.WriteLine("[" + seq + "] 回帧长度 " + resp.Length + "，不是 32");
            return false;
        }
        var echoed = Echo(resp, grp, sub);
        if (verifyEcho && EchoVerified(sub) && !echoed)
        {
            // 只有档案 ec.echo_verified 里的命令才"应该回显"（NL5 只有 0x0200）。
            // 其余读命令的应答**故意不 echo group/cmd** —— 把它们的首 4 字节当回显校验，
            // 会把正常应答判成"被抢占"（2026-12-09 实测：0x0201 回 00 02 00 00 3A 00，
            // a0=512 能力等级、a2=58 SKU，是标准应答，不是乱码）。
            Emit(seq, "DROP", "", ToHex(resp), rtt, "回显不符（这条命令本应回显）");
            return false;
        }
        if (!echoed)
            Emit(seq, "NOTE", "", ToHex(resp), rtt, "不回显（预期：这条命令的应答以 a0/a2 开头，不是回显）");
        _lastResp = resp;
        Console.WriteLine("[" + seq + "] " + grp.ToString("X4") + ":" + sub.ToString("X4")
                          + "  " + rtt.ToString("0.0") + " ms  " + ToHex(resp));
        return true;
    }

    static long _seq;

    /// <summary>一次真实往返：写 BufferBytes → Put → 重取实例读回。</summary>
    static byte[] ExchangeOnce(byte[] req)
    {
        var mo = _instPath != null ? new ManagementObject(new ManagementPath(_instPath)) : FindInstance();
        if (mo == null) throw new Exception("找不到 RW_GMWMI 实例（需要管理员？）");

        Assign(mo, req);
        mo.Put(new System.Management.PutOptions { Timeout = TimeSpan.FromSeconds(20) });
        mo.Dispose();

        var fresh = _instPath != null ? new ManagementObject(new ManagementPath(_instPath)) : FindInstance();
        if (fresh == null) throw new Exception("Put 之后重取不到实例");
        fresh.Get();
        var v = fresh["BufferBytes"];
        fresh.Dispose();
        return ToBytes(v);
    }

    /// <summary>按实际声明类型赋值：uint8[] 优先，不同固件可能是 ushort[]。</summary>
    static void Assign(ManagementObject mo, byte[] buf)
    {
        try { mo["BufferBytes"] = buf; return; }
        catch
        {
            mo["BufferBytes"] = buf.Select(b => (ushort)b).ToArray();
        }
    }

    // ============================================================ 看门狗

    static void StartWatchdog()
    {
        var t = new Thread(() =>
        {
            while (true)
            {
                Thread.Sleep(20);
                var seq = Interlocked.Read(ref _inflightSeq);
                if (seq == 0) continue;
                var start = Volatile.Read(ref _inflightStart);
                var ms = (long)((_clock.ElapsedTicks - start) * 1000.0 / Stopwatch.Frequency);
                if (ms < RttLimitMs) continue;

                // 独立文件、独立流 —— 不能去碰主日志（那把锁可能正被卡住的线程握着）
                try
                {
                    File.WriteAllText(WedgePath,
                        "WEDGED\r\nseq=" + seq + "\r\nwait_ms=" + ms +
                        "\r\nat=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") +
                        "\r\n\r\n判定：序号 " + seq + " 这条命令发出后 " + ms + " ms 没有回来。\r\n" +
                        "journal.tsv 里最后一条没有配对 RESP 的 SEND 就是它。\r\n" +
                        "现在立刻跑：EcForensic.exe --peek\r\n");
                }
                catch { }
                Console.WriteLine("\n*** 卡死：seq=" + seq + " 已等 " + ms + " ms，硬退 ***");
                Environment.Exit(3);   // 不走 finally、不 Dispose、不碰缓冲区
            }
        });
        t.IsBackground = true;
        t.Name = "ec-watchdog";
        t.Start();
    }

    // ============================================================ 卡死后的分层

    /// <summary>只读一次 BufferBytes，一个字节都不写。用来分辨卡在哪一层。</summary>
    static int PeekOnly()
    {
        try
        {
            var opts = new ConnectionOptions
            {
                Impersonation = ImpersonationLevel.Impersonate,
                EnablePrivileges = true,
                Timeout = TimeSpan.FromSeconds(10)
            };
            _scope = new ManagementScope(@"\\.\" + NS, opts);
            _scope.Connect();
            _cls = new ManagementClass(_scope, new ManagementPath(CLS), null);

            var mo = FindInstance();
            if (mo == null) { Console.WriteLine("PEEK: 找不到实例（WMI 或驱动层有问题）"); return 1; }
            var b = ToBytes(mo["BufferBytes"]);
            mo.Dispose();
            Console.WriteLine("PEEK: 成功读到 " + b.Length + " 字节 —— WMI 活着，卡点在 ACPI→EC");
            Console.WriteLine("      " + ToHex(b));
            File.WriteAllText(Path.Combine(Dir, "peek.txt"),
                DateTime.Now.ToString("s") + "\r\nOK " + ToHex(b) + "\r\n");
            return 0;
        }
        catch (Exception e)
        {
            Console.WriteLine("PEEK: 失败 —— " + e.GetType().Name + ": " + e.Message);
            Console.WriteLine("      ⇒ WmiPrvSE / 驱动层卡住，和 EC 无关");
            try
            {
                File.WriteAllText(Path.Combine(Dir, "peek.txt"),
                    DateTime.Now.ToString("s") + "\r\nFAIL " + e.GetType().Name + ": " + e.Message + "\r\n");
            }
            catch { }
            return 1;
        }
    }

    // ============================================================ 杂项

    static int Finish(int code)
    {
        try
        {
            Emit(0, "EXIT", "", "", 0, "code=" + code);
            FlushHard();
            _log.Dispose();
            _fs.Dispose();
        }
        catch { }
        Console.WriteLine("\njournal: " + JournalPath);
        return code;
    }

    static void Connect()
    {
        var opts = new ConnectionOptions
        {
            Impersonation = ImpersonationLevel.Impersonate,
            EnablePrivileges = true,
            Timeout = TimeSpan.FromSeconds(10)
        };
        _scope = new ManagementScope(@"\\.\" + NS, opts);
        _scope.Connect();
        _cls = new ManagementClass(_scope, new ManagementPath(CLS), null);

        var mo = FindInstance();
        if (mo == null) throw new Exception("找不到 RW_GMWMI 实例");
        _instPath = mo.Path.Path;
        mo.Dispose();
    }

    static ManagementObject FindInstance()
    {
        using (var all = _cls.GetInstances(new System.Management.EnumerationOptions
        {
            Timeout = TimeSpan.FromSeconds(15)
        }))
        {
            ManagementObject first = null;
            foreach (ManagementObject mo in all)
            {
                if ((mo["InstanceName"] as string) == INST)
                {
                    if (first != null) first.Dispose();
                    return mo;
                }
                if (first == null) first = mo; else mo.Dispose();
            }
            return first;
        }
    }

    /// <summary>读当前性能档（0x0202 的 byte4）。读不到就返回 null —— 宁可不写，也不留一个回不去的状态。</summary>
    static int? ReadPerfMode()
    {
        try
        {
            var r = ExchangeOnce(Frame(0xFA00, 0x0202, 0));
            if (r == null || r.Length != 32) return null;
            if (r[0] != 0x00 || r[1] != 0xFA) return null;
            return r[4] <= 2 ? r[4] : (int?)null;
        }
        catch { return null; }
    }

    static byte[] Frame(ushort grp, ushort sub, uint d0)
    {
        var b = new byte[32];
        b[0] = (byte)(grp & 0xFF);
        b[1] = (byte)(grp >> 8);
        b[2] = (byte)(sub & 0xFF);
        b[3] = (byte)(sub >> 8);
        BitConverter.GetBytes(d0).CopyTo(b, 4);
        return b;
    }

    static bool Echo(byte[] r, ushort grp, ushort sub)
    {
        return r[0] == (byte)(grp & 0xFF) && r[1] == (byte)(grp >> 8)
            && r[2] == (byte)(sub & 0xFF) && r[3] == (byte)(sub >> 8);
    }

    /// <summary>
    /// 这条命令的应答**是否应该回显** group/cmd。与机型档案的 <c>ec.echo_verified</c> 同源。
    ///
    /// <para>
    /// NL5 只有 0x0200 回显。0x0201 / 0x0202 / 0x0203 / 0x0207 的应答**以 a0 开头**
    /// （能力等级 / 状态位），拿它去比 group/cmd 必然不符 —— 这不是"被抢占"，
    /// 是这两条命令的设计（2026-12-09 G15 实测，见 EcForensic 的 journal）。
    /// </para>
    /// </summary>
    static bool EchoVerified(ushort sub) { return sub == 0x0200; }

    static byte[] ToBytes(object v)
    {
        if (v is byte[]) return (byte[])v;
        if (v is ushort[]) return ((ushort[])v).Select(x => (byte)x).ToArray();
        if (v is sbyte[]) return ((sbyte[])v).Select(x => (byte)x).ToArray();
        if (v is int[]) return ((int[])v).Select(x => (byte)x).ToArray();
        if (v is object[]) return ((object[])v).Select(Convert.ToByte).ToArray();
        throw new Exception("BufferBytes 类型未识别：" + (v == null ? "null" : v.GetType().Name));
    }

    static string ToHex(byte[] b)
    {
        return b == null ? "" : string.Join(" ", b.Select(x => x.ToString("X2")).ToArray());
    }

    static string Hex(int v) { return v.ToString("X4"); }

    static void Emit(long seq, string phase, string req, string resp, double rtt, string note)
    {
        _log.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff") + "\t" + _clock.ElapsedMilliseconds
            + "\t" + seq + "\t" + phase + "\t" + req + "\t" + resp + "\t"
            + rtt.ToString("0.0") + "\t" + note);
        _log.Flush();
    }

    /// <summary>真正刷到盘上。StreamWriter.Flush() 只到缓冲区，卡死时会全丢。</summary>
    static void FlushHard() { try { _fs.Flush(true); } catch { } }

    static bool VendorRunning(out string who)
    {
        var names = new[] { "controlcenter", "controlcenterdaemon", "cdsosrv" };
        string[] hit;
        try
        {
            hit = Process.GetProcesses()
                .Where(p => { try { return names.Contains((p.ProcessName ?? "").ToLowerInvariant()); } catch { return false; } })
                .Select(p => { try { return p.ProcessName; } catch { return "?"; } })
                .Distinct().ToArray();
        }
        catch { hit = new string[0]; }
        who = string.Join("、", hit);
        return hit.Length > 0;
    }

    static bool IsAdmin()
    {
        try
        {
            using (var id = System.Security.Principal.WindowsIdentity.GetCurrent())
                return new System.Security.Principal.WindowsPrincipal(id)
                    .IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    static string Plan()
    {
        try
        {
            using (var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes"))
                return k == null ? "" : (k.GetValue("ActivePowerScheme") ?? "").ToString();
        }
        catch { return ""; }
    }
}
