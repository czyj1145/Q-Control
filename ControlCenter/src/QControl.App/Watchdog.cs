using System.Diagnostics;
using QControl.Core.Safety;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace QControl.App;

/// <summary>
/// 进程外的最后一道看护（`--watchdog`）：由计划任务 `QControl Watchdog` 每 2 分钟拉起一次，
/// **只做一件事** —— 问一句"8765 还在应答吗"，不应答就把常驻进程重启。
///
/// <para>
/// 为什么必须放在进程外（2026-12-13）：界面线程与后端线程**同时**被阻塞时，进程里没有任何
/// 可信的执行环境 —— 后台看门狗线程的 Dispatcher 回调排不上队、HTTP 不接连接、日志也不写。
/// 进程内的自救（<see cref="AppState.SelfHealRestart"/>）在这种情形下连自己都触发不了。
/// </para>
///
/// <para>
/// 三种不健康形态分开处置，判据从轻到重，绝不"一上来就杀"：
/// <list type="number">
/// <item><b>端口不通</b>（进程不在了 / 崩了）：直接拉起，没有任何东西要收；</item>
/// <item><b>端口通但 HTTP 不应答</b>（活着但卡死）：先发 `POST /api/app/quit` 请它**自己**退
///   —— 那条路会交回风扇、摘托盘；等 12 秒还不应就强制结束它（此时它本来就交不回）；</item>
/// <item><b>健康</b>：一个字节都不动、一行日志都不写，退出 0。</item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ 强杀只杀**真正占着这个端口的那个进程**（`GetExtendedTcpTable` 查监听者 PID），
///    并且要求它的可执行文件就是本程序 —— 绝不按名字一把梭：安装版与绿色版并存时，
///    按名字杀会把另一份健康的实例一起打死。
/// </para>
///
/// <para>
/// ⚠️ 本模式**不建 AppState、不占端口、不碰 EC、不提权**（见 `ElevationPlan.ReadOnlyModes`）：
///    它只是个哨兵，任何一次误判的代价都是"把好好的程序杀掉重启"，所以它的动作必须尽可能少。
/// </para>
/// </summary>
internal static class Watchdog
{
    /// <summary>探测一次 `/api/status` 的超时。EC 卡住时这一帧仍是缓存，正常应答在毫秒级。</summary>
    private const int ProbeTimeoutMs = 4000;

    /// <summary>连续探测几次都失败才判"不应答"（给一次 GC / 一次磁盘抖动留余地）。</summary>
    private const int ProbeAttempts = 3;

    /// <summary>请旧实例自己退出之后等它多久（它要交回风扇、摘托盘、停 HTTP）。</summary>
    private const int QuitWaitMs = 12_000;

    /// <summary>强制结束后等端口真正释放的时间。</summary>
    private const int KillWaitMs = 4_000;

    /// <summary>重新拉起后等它开始应答的时间（冷启动要初始化 EC 与传感器）。</summary>
    private const int BootWaitMs = 30_000;

    /// <summary>看护入口。返回 0 = 一切正常（或已恢复）；非 0 = 需要人看一眼（日志里有原因）。</summary>
    /// <param name="port">常驻实例的主端口（8765）。</param>
    /// <param name="configDir">配置目录（账本在它下面的 `state\selfheal.json`）。null = 不判"用户要不要它跑"。</param>
    public static int Run(int port, string? configDir)
    {
        var book = SelfHealBook.Open(configDir);

        // ① 健康：失败才重试，任意一次答得上就什么都不做（正常情况每 2 分钟都走这一条）
        //    ⚠️ 旧写法是"答得上才继续探"，第 2 / 3 次哪怕只是撞上一次 GC 或磁盘抖动也会
        //    break 到下面的不健康分支，把正在好好运行的实例请退、强杀、再拉起 ——
        //    而第一次探测失败时它连重试都不做，直接判死。这与 ProbeAttempts 的约定
        //    "连续几次都失败才判不应答、给一次抖动留余地"正相反（2026-12-16 审查）。
        var healthy = false;
        for (var i = 0; i < ProbeAttempts; i++)
        {
            if (i > 0) Thread.Sleep(1000);
            if (Probe(port)) { healthy = true; break; }
        }
        if (healthy) return 0;

        var listening = PortListening(port);

        // ② 账本说"用户不打算让它跑"（托盘退出 / 系统关机）⇒ 无论端口是否已空都不动它。
        //    少了这一位，用户每次点「退出」都会在 2 分钟内被看护拉起来。
        //    ⚠️ 端口还占着的情形尤其要挡：用户点完退出到 server.Stop() 之间有一段窗口，
        //    在这段时间里 /api/status 已经不应答但端口还在听；看护若撞上这个窗口，
        //    会按"卡死"处理，等旧实例正常退出后照样再拉起一个（2026-12-15 审查）。
        if (!book.ReadWanted(fallback: false)) return 0;

        // ③ 节奏由同一本账本裁决（与进程内自救共用）：退避中就不动，到上限就停手。
        var now = DateTimeOffset.Now;
        switch (book.Ask(now))
        {
            case { Verdict: HealVerdict.Stop } stop:
                if (book.AllowLog("stop", now))
                    Console.Error.WriteLine(Loc.T($"[watchdog] 常驻实例无应答，但最近一小时已自救 {stop.Attempts} 次：")
                                            + Loc.T("停止自动重启，需要人工介入（手动启动一次即可恢复运行）"));
                return 0;

            case { Verdict: HealVerdict.Wait } wait:
                if (book.AllowLog("wait", now))
                    Console.Error.WriteLine(Loc.T($"[watchdog] 常驻实例无应答，但距上次自救太近：")
                                            + Loc.T($"{Math.Ceiling(wait.WaitFor.TotalMinutes):0} 分钟后才会重启"));
                return 0;
        }

        Console.Error.WriteLine(Loc.T($"[watchdog] 127.0.0.1:{port} 不应答")
                                + (listening ? Loc.T("（端口在监听：进程活着但卡住了）") : Loc.T("（端口没人监听：常驻进程不在了）")));
        book.Note(now);

        // ② 端口还通：先请它自己退（正常退出路径会交回风扇），别一上来就强杀
        if (listening)
        {
            if (AskQuit(port))
            {
                var ok = WaitPortFree(port, QuitWaitMs);
                Console.Error.WriteLine(ok
                    ? Loc.T("[watchdog] 旧实例已接受退出请求并让出端口")
                    : Loc.T($"[watchdog] 旧实例 {QuitWaitMs / 1000} 秒内没让出端口（它已经交不回风扇了）"));
            }

            if (PortListening(port)) ForceKill(port);
            WaitPortFree(port, KillWaitMs);
        }

        // ③ 拉起
        if (!StartResident(port, out var error))
        {
            Console.Error.WriteLine(Loc.T("[watchdog] 重新拉起失败：") + error
                                    + Loc.T(" —— 这次没有自动恢复，需要手动启动控制中心"));
            return 2;
        }

        if (WaitHealthy(port, BootWaitMs))
        {
            Console.Error.WriteLine(Loc.T("[watchdog] 已重新拉起并恢复应答"));
            return 0;
        }

        Console.Error.WriteLine(Loc.T($"[watchdog] 已重新拉起，但 {BootWaitMs / 1000} 秒内仍不应答")
                                + Loc.T(" —— 请手动检查（这次会话的日志里有它自己的启动记录）"));
        return 3;
    }

    // ---------------------------------------------------------------- 探测

    /// <summary>`/api/status` 有应答且带 `env` 块 = 本程序的常驻实例在工作。</summary>
    private static bool Probe(int port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(ProbeTimeoutMs) };
            var text = http.GetStringAsync($"http://127.0.0.1:{port}/api/status").GetAwaiter().GetResult();
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("env", out _);
        }
        catch
        {
            return false;
        }
    }

    private static bool WaitHealthy(int port, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Thread.Sleep(1000);
            if (Probe(port)) return true;
        }
        return false;
    }

    /// <summary>端口上有没有人在监听（TCP 连一下，不问是谁）。</summary>
    private static bool PortListening(int port)
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync("127.0.0.1", port).Wait(400) && client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private static bool WaitPortFree(int port, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (!PortListening(port)) return true;
            Thread.Sleep(300);
        }
        return !PortListening(port);
    }

    /// <summary>请常驻实例走正常退出（它自己会交回风扇、摘托盘、停 HTTP）。</summary>
    private static bool AskQuit(int port)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(ProbeTimeoutMs) };
            using var res = http.PostAsync($"http://127.0.0.1:{port}/api/app/quit", null).GetAwaiter().GetResult();
            return (int)res.StatusCode is >= 200 and < 400;
        }
        catch
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- 强制结束

    /// <summary>
    /// 强杀**占着这个端口的那个进程**（不是"所有叫 QControl 的进程"）。
    ///
    /// 为什么要查 PID 而不是按名字：安装版与绿色版可以并存，按名字会把另一份健康的实例
    /// 一起打死；而"占着 8765"这件事本身就是"就是它卡住了"的直接证据。
    /// 另外还要求它的可执行文件就是本程序 —— 端口被别的程序占着时绝不越权。
    /// </summary>
    private static void ForceKill(int port)
    {
        var pid = ListenerPid(port);
        if (pid is null or <= 0)
        {
            Console.Error.WriteLine(Loc.T("[watchdog] 查不到端口归属的进程，放弃强制结束（不敢按名字乱杀）"));
            return;
        }
        if (pid == Environment.ProcessId) return;

        try
        {
            using var proc = Process.GetProcessById(pid.Value);
            var self = Environment.ProcessPath;
            var path = proc.MainModule?.FileName;

            // 只认"同一个可执行文件"。读不到路径（权限）时按**不杀**处理：宁可这一轮不救，
            // 也不能把别人的进程打死 —— 下一轮看护还会再来。
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(self)
                || !string.Equals(Path.GetFullPath(path), Path.GetFullPath(self), StringComparison.OrdinalIgnoreCase))
            {
                Console.Error.WriteLine(Loc.T($"[watchdog] 端口被 pid {pid} 占着，但它不是本程序（{path ?? "路径读不到"}），不动它"));
                return;
            }

            proc.Kill();
            Console.Error.WriteLine(Loc.T($"[watchdog] 已强制结束无响应的常驻进程 pid {pid}")
                                    + Loc.T("（它已经交不回风扇；重新拉起后按曲线接管）"));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T($"[watchdog] 结束 pid {pid} 失败：{e.Message}"));
        }
    }

    /// <summary>拉起常驻实例（带 `--takeover`：端口若还被占着，它会请旧实例让位）。</summary>
    private static bool StartResident(int port, out string error)
    {
        error = "";
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) { error = "拿不到本进程的可执行文件路径"; return false; }

            Process.Start(new ProcessStartInfo(exe, $"--tray --port {port} --takeover")
            {
                UseShellExecute = false,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
            });
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }

    // ---------------------------------------------------------------- 端口归属

    private const int AfInet = 2;
    private const int TcpTableOwnerPidListener = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct MibTcpRowOwnerPid
    {
        public uint State;
        public uint LocalAddr;
        public uint LocalPort;
        public uint RemoteAddr;
        public uint RemotePort;
        public uint OwningPid;
    }

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder,
                                                   int ulAf, int tableClass, uint reserved);

    /// <summary>监听 127.0.0.1:<paramref name="port"/> 的那个进程（null = 查不到）。</summary>
    private static int? ListenerPid(int port)
    {
        var size = 0;
        // 第一次只问大小：ERROR_INSUFFICIENT_BUFFER(122) 是预期结果
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
        if (size <= 0) return null;

        var buf = Marshal.AllocHGlobal(size);
        try
        {
            var rc = GetExtendedTcpTable(buf, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
            if (rc != 0) return null;

            var count = Marshal.ReadInt32(buf);
            var rowSize = Marshal.SizeOf<MibTcpRowOwnerPid>();
            var rowPtr = IntPtr.Add(buf, 4);

            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<MibTcpRowOwnerPid>(IntPtr.Add(rowPtr, i * rowSize));
                // 端口在结构里是"网络字节序的低 16 位"
                var portNo = (row.LocalPort & 0xFF) << 8 | (row.LocalPort >> 8 & 0xFF);
                if (portNo == port) return (int)row.OwningPid;
            }
            return null;
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }
}
