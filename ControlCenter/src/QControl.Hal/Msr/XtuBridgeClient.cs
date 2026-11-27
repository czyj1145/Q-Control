using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace QControl.Hal.Msr;

/// <summary>
/// Intel XTU 桥接的客户端（拉起 + 收发）。
///
/// **为什么是独立进程**：Intel 的 `IntelOverclockingSDK.dll` 是 .NET Framework 程序集，
/// 内部走 WCF 与 `XTU3SERVICE` 通信，.NET 10 直接加载会 `FileNotFoundException`
/// （`System.ServiceModel 4.0.0.0` 找不到）。所以桥接固定跑在 net48 里，本类只负责
/// 用 stdin/stdout 跟它说人话。
///
/// **为什么值得换掉 ThrottleStop 那条路**（2026-11-27 实测，BIOS 解锁 OC 之后）：
///   · XTU 的 `Tune()` 写的是 **BIOS 的 OC 表**，重启不丢；TS 写的 MSR 是易失的；
///   · XTU 是 Intel 官方组件，不会被安全软件标记；不用求用户额外装第三方工具；
///   · PL1 = 旋钮 48、PL2 = 旋钮 47，实测可独立设置且**立即生效**（写 80/100 后 MSR 同步变化）。
///
/// 桥接进程随 Q-Control 退出而自动结束（父进程死后 stdin 关闭，ReadLine 返回 null）。
/// </summary>
public static class XtuBridgeClient
{
    private const int ReadyTimeoutMs = 40000;   // 首次 Initialize 要跟 XTU 服务建 WCF 连接，实测 3~20 秒
    private const int CommandTimeoutMs = 15000;

    private static readonly object Gate = new();
    private static Process? _proc;
    private static DateTime _brokenUntil = DateTime.MinValue;   // 失败后冷却期内不再重试，避免每次刷新都卡 40 秒

    /// <summary>桥接可执行文件路径（与主程序同目录）。</summary>
    public static string ExePath => Path.Combine(AppContext.BaseDirectory, "QControl.XtuBridge.exe");

    /// <summary>XTU 是否可用（桥接能起来且握手成功）。会缓存结果，失败后不再重试。</summary>
    public static bool Available()
    {
        lock (Gate)
        {
            if (_proc is { HasExited: false }) return true;
            if (DateTime.UtcNow < _brokenUntil) return false;
            return TryStart();
        }
    }

    private static bool TryStart()
    {
        try
        {
            if (!File.Exists(ExePath)) { _brokenUntil = DateTime.UtcNow.AddMinutes(10); return false; }

            var psi = new ProcessStartInfo(ExePath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
                WorkingDirectory = AppContext.BaseDirectory,
            };
            psi.StandardOutputEncoding = System.Text.Encoding.UTF8;
            psi.StandardInputEncoding = System.Text.Encoding.UTF8;

            var p = Process.Start(psi);
            if (p is null) { _brokenUntil = DateTime.UtcNow.AddSeconds(30); return false; }

            var ready = ReadLineWithTimeout(p, ReadyTimeoutMs);
            if (ready is null || !ready.StartsWith("READY", StringComparison.Ordinal))
            {
                TryKill(p);
                _brokenUntil = DateTime.UtcNow.AddSeconds(30);
                return false;
            }

            // READY NOXTU / READY INITFAIL ⇒ XTU 没装或服务起不来，按不可用处理
            if (!ready.EndsWith("OK", StringComparison.Ordinal))
            {
                TryKill(p);
                _brokenUntil = DateTime.UtcNow.AddMinutes(10);   // XTU 没装/服务起不来：短期内别反复试
                return false;
            }

            _proc = p;
            return true;
        }
        catch
        {
            _brokenUntil = DateTime.UtcNow.AddSeconds(30);
            return false;
        }
    }

    private static void TryKill(Process p)
    {
        try { if (!p.HasExited) p.Kill(); } catch { }
        try { p.Dispose(); } catch { }
    }

    private static string? ReadLineWithTimeout(Process p, int ms)
    {
        try
        {
            // ⚠️ 必须用 ReadLineAsync 而不是 Task.Run(ReadLine)：后者超时后那个任务还在
            //    占着 StreamReader 继续读，下一行会被它偷偷吃掉，后续每条回复都错位一格。
            var task = p.StandardOutput.ReadLineAsync();
            if (!task.Wait(ms))
            {
                // 超时说明这条管道已经不可信：杀掉重建，别在错位的流上继续说话
                TryKill(p);
                return null;
            }
            return task.Result;
        }
        catch
        {
            TryKill(p);
            return null;
        }
    }

    /// <summary>发一条命令并读回一行。失败返回 null（调用方按"不可用"处理，不猜）。</summary>
    private static string? Send(string cmd)
    {
        lock (Gate)
        {
            if (_proc is not { HasExited: false })
            {
                if (DateTime.UtcNow < _brokenUntil || !TryStart()) return null;
            }

            try
            {
                _proc!.StandardInput.WriteLine(cmd);
                _proc.StandardInput.Flush();
                return ReadLineWithTimeout(_proc, CommandTimeoutMs);
            }
            catch
            {
                // 管道断了：标记损坏，下次重新拉起
                if (_proc is { } dead) TryKill(dead);
                _proc = null;
                _brokenUntil = DateTime.UtcNow.AddSeconds(20);
                return null;
            }
        }
    }

    /// <summary>读当前 PL1 / PL2 / 锁定状态。不可用返回 null。</summary>
    public static (int Pl1, int Pl2, bool Locked)? Read()
    {
        var line = Send("GET");
        if (line is null || !line.StartsWith("OK ", StringComparison.Ordinal)) return null;

        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4) return null;
        if (!int.TryParse(parts[1], out var p1) || !int.TryParse(parts[2], out var p2)) return null;

        return (p1, p2, parts[3] == "1");
    }

    /// <summary>
    /// 写 PL1 / PL2。回包是**桥接读回来的真值**（它 SET 之后会再 GET 一次），不是我们发出去的数字。
    /// </summary>
    public static (bool Ok, int Pl1, int Pl2, bool Locked, string? Error) Write(int pl1Watts, int pl2Watts)
    {
        var line = Send($"SET {pl1Watts} {pl2Watts}");
        if (line is null) return (false, 0, 0, false, "XTU 桥接无响应");

        if (line.StartsWith("ERR", StringComparison.Ordinal))
            return (false, 0, 0, false, line.Length > 4 ? line.Substring(4) : "设置失败");

        if (!line.StartsWith("OK ", StringComparison.Ordinal)) return (false, 0, 0, false, "桥接返回无法解析");

        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 4) return (false, 0, 0, false, "桥接返回字段不全");
        if (!int.TryParse(parts[1], out var a) || !int.TryParse(parts[2], out var b))
            return (false, 0, 0, false, "桥接返回值不是数字");

        var ok = a == pl1Watts && b == pl2Watts;
        return (ok, a, b, parts[3] == "1", ok ? null : $"写后读回是 {a}W / {b}W");
    }

    /// <summary>
    /// 读三路电压偏移（mV）：Cache / E-Core Cache / System Agent。
    /// ⚠️ 这里面**没有核心电压** —— 13 代 HX 的 XTU 不暴露核心 offset，只有缓存与 SA。
    /// </summary>
    public static (int Cache, int Ecore, int Sa)? ReadVoltage()
    {
        var line = Send("GETV");
        if (line is null || !line.StartsWith("OK ", StringComparison.Ordinal)) return null;

        var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 4) return null;
        if (!int.TryParse(p[1], out var c) || !int.TryParse(p[2], out var e) || !int.TryParse(p[3], out var s))
            return null;
        return (c, e, s);
    }

    /// <summary>写 Cache 与 E-Core Cache 两路电压偏移（mV，只允许 ≤0，防止误加电压）。</summary>
    public static (bool Ok, int Cache, int Ecore, string? Error) WriteVoltage(int cacheMv)
    {
        var line = Send($"SETV {cacheMv}");
        if (line is null) return (false, 0, 0, "XTU 桥接无响应");
        if (line.StartsWith("ERR", StringComparison.Ordinal))
            return (false, 0, 0, line.Length > 4 ? line.Substring(4) : "设置失败");
        if (!line.StartsWith("OK ", StringComparison.Ordinal)) return (false, 0, 0, "桥接返回无法解析");

        var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 4) return (false, 0, 0, "桥接返回字段不全");
        if (!int.TryParse(p[1], out var c) || !int.TryParse(p[2], out var e))
            return (false, 0, 0, "桥接返回值不是数字");

        var ok = c == cacheMv && e == cacheMv;
        return (ok, c, e, ok ? null : $"写后读回是 {c}mV / {e}mV");
    }

    /// <summary>
    /// 读大核倍频上限（8 档里的最大值）与是否可编辑。
    /// `Enabled=false` 表示 BIOS 没放开倍频（Overclocking Lock 还开着），此时写不进去。
    /// </summary>
    public static (int MaxRatio, bool Enabled)? ReadRatio()
    {
        var line = Send("GETR");
        if (line is null || !line.StartsWith("OK ", StringComparison.Ordinal)) return null;

        var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 3) return null;
        if (!int.TryParse(p[1], out var r)) return null;
        return (r, p[2] == "1");
    }

    /// <summary>
    /// 把 8 档统一写成同一个倍频（= 锁全核）。倍频是**重启生效**的，所以校验看 ProposedValue。
    /// </summary>
    public static (bool Ok, int MaxRatio, bool Enabled, string? Error) WriteRatio(int ratio)
    {
        var line = Send($"SETR {ratio}");
        if (line is null) return (false, 0, false, "XTU 桥接无响应");
        if (line.StartsWith("ERR", StringComparison.Ordinal))
            return (false, 0, false, line.Length > 4 ? line.Substring(4) : "设置失败");
        if (!line.StartsWith("OK ", StringComparison.Ordinal)) return (false, 0, false, "桥接返回无法解析");

        var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (p.Length < 4) return (false, 0, false, "桥接返回字段不全");
        if (!int.TryParse(p[1], out var max)) return (false, 0, false, "桥接返回值不是数字");

        var enabled = p[2] == "1";
        var applied = p[3] == "1";
        if (!enabled) return (false, max, false, "BIOS 的 Overclocking Lock 还开着，倍频写不进去");
        if (!applied) return (false, max, enabled, "写入未被接受（8 档没有全部落到目标值）");
        return (true, max, enabled, null);
    }

    /// <summary>让桥接退出（Q-Control 关闭时调用；不调用也会因为 stdin 关闭自己退）。</summary>
    public static void Shutdown()
    {
        lock (Gate)
        {
            try { _proc?.StandardInput.WriteLine("QUIT"); } catch { }
            if (_proc is { } p)
            {
                try { p.WaitForExit(1000); } catch { }
                TryKill(p);
            }
            _proc = null;
        }
    }
}
