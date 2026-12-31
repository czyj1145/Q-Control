using System.Diagnostics;
using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Hal.Sys;

namespace QControl.App;

public sealed partial class AppState
{
    /// <summary>手动打开原厂界面后补拉守护进程的巡查线程（见 <see cref="VendorManualLaunch"/>）。</summary>
    private Thread? _vendorDaemonWatch;

    /// <summary>上一次尝试拉起原厂守护进程的时刻（单调毫秒）；失败不每秒重试。</summary>
    private long _vendorDaemonRetryAt;

    /// <summary>原厂计划任务禁用态缓存（旧配置可能 block_autostart=false 但系统入口仍锁着）。</summary>
    private long _vendorTaskCheckedAt;
    private bool _vendorTaskSuppressed;

    /// <summary>只起一次；线程跟随进程生命周期，睡眠恢复不用重建。</summary>
    private void StartVendorDaemonWatch()
    {
        if (_vendorDaemonWatch is { IsAlive: true }) return;
        _vendorDaemonWatch = new Thread(VendorDaemonWatchLoop)
        {
            IsBackground = true,
            Name = "vendor-daemon-watch",
        };
        _vendorDaemonWatch.Start();
    }

    private void VendorDaemonWatchLoop()
    {
        // 巡查线程复用同一个委托，避免每轮创建。
        Func<bool> suppressed = IsVendorAutostartSuppressed;
        while (!_disposed)
        {
            var ui = false;
            try
            {
                ui = WatchManualVendorLaunch(suppressed);
            }
            catch (Exception e)
            {
                // 巡查本身不许把进程带崩；节流后只留一行现场
                Console.Error.WriteLine(Loc.T("[vendor] 原厂守护进程巡查异常：") + e.Message);
                Thread.Sleep(5000);
                continue;
            }
            // 原厂界面不在时这拍无事可做（补拉只在 UI 在跑时才有意义），
            // 退到 2.5 秒慢拍 —— 全进程表扫描 0.7 秒一次一天就是 ~12 万次白扫；
            // 扫到界面的那一拍起回到 700ms 快拍，补拉手感不变。
            Thread.Sleep(ui ? 700 : 2500);
        }
    }

    /// <summary>跑一轮巡查。返回原厂界面进程当前是否在跑（供调用方决定下一拍睡多久）。</summary>
    private bool WatchManualVendorLaunch(Func<bool> suppressed)
    {
        if (_shuttingDown) return false;

        // 先做便宜的进程名检查：原厂界面没开就什么都不做（正常态也不查 COM）
        var ui = ProcessNamedRunning("ControlCenter");
        if (!ui) _vendorDaemonRetryAt = 0;     // 界面关掉后下次打开可立即补
        if (Environment.TickCount64 < _vendorDaemonRetryAt) return ui;
        var daemon = ui && ProcessNamedRunning("ControlCenterDaemon");
        if (!VendorManualLaunch.NeedsDaemon(ui, daemon, suppressed, _shuttingDown)) return ui;
        if (_shuttingDown || _disposed) return ui;   // COM 查询期间可能已开始退出
        _vendorDaemonRetryAt = Environment.TickCount64 + 10_000;

        var (ok, detail) = VendorStartup.StartDaemon();
        Console.WriteLine(ok
            ? Loc.T("[vendor] 原厂界面手动打开但守护进程不在，已按原任务动作拉起守护进程（恢复托盘与后台驻留）：") + detail
            : Loc.T("[vendor] 原厂界面手动打开但守护进程拉起失败：") + detail);
        return ui;
    }

    /// <summary>
    /// 原厂自启是否处于抑制态：先信配置里的抑制开关，再看任务实际是否被禁用
    /// （旧版本出现过配置为 false、任务却仍 Disabled 的现场；每 5 秒最多查一次 COM）。
    /// </summary>
    private bool IsVendorAutostartSuppressed()
    {
        if (Truthy(_model.Get(JsonValue.Create(false), "vendor", "block_autostart")))
            return true;

        var now = Environment.TickCount64;
        if (now - _vendorTaskCheckedAt >= 5000)
        {
            _vendorTaskCheckedAt = now;
            try { _vendorTaskSuppressed = VendorStartup.TaskSuppressed(VendorStartup.TaskState()); }
            catch { _vendorTaskSuppressed = false; }
        }
        return _vendorTaskSuppressed;
    }

    private static bool ProcessNamedRunning(string name)
    {
        var procs = Process.GetProcessesByName(name);
        try { return procs.Length > 0; }
        finally { foreach (var p in procs) p.Dispose(); }
    }
}
