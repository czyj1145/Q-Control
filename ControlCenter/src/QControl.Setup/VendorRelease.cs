using Microsoft.Win32;
using QControl.Shared;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;

namespace QControl.Setup;

/// <summary>
/// 卸载时把原厂控制中心的自启入口恢复成能用的状态。
///
/// 卸载必须做这件事：Q-Control 的「抑制原厂开机自启」会禁用计划任务
/// `\ControlCenter\ControlCenter`、把 `hkosdservice` 改成手动（demand）并停掉；
/// 卸载只删自己的任务、不管这两处 —— 用户卸完 Q-Control 后原厂控制中心
/// 既不登录自启、托盘也不出现，只能卸载重装原厂才能恢复。
///
/// 恢复范围按**实际状态**定（不只看配置里那个开关，旧版本恢复失败时开关可能已是 false）：
///   · 计划任务存在且被禁用 → 重新启用；
///   · 服务存在且被改成手动（demand=3）→ 恢复成配置里记下的原启动类型（默认 auto）；
///     已禁用（4）的不动：Q-Control 从不把服务改成禁用；
///   · 服务没在跑 → 拉起；原厂控制中心进程不在 → 执行一次原厂登录任务，恢复托盘与守护进程。
/// 全部失败只记日志，不阻断卸载；配置文件里的 `block_autostart` 一并清掉，
/// 避免以后重装 Q-Control 时又按旧开关把原厂自启关掉。
/// </summary>
internal static class VendorRelease
{
    private const string TaskDir = @"\ControlCenter";
    private const string TaskName = "ControlCenter";
    private const string ServiceName = "hkosdservice";

    private static readonly string[] VendorApps =
    [
        "ControlCenter", "ControlCenterDaemon", "CdsOSrv",
    ];

    public static void Restore(SetupOptions o)
    {
        var modelPath = Path.Combine(o.DataDir, "model.json");
        var cfg = VendorReleaseConfig.ReadFile(modelPath);
        Log.Info(UiLoc.T($"恢复原厂自启：配置={(cfg.Present ? "已读到" : "不存在/读不出")}")
                 + UiLoc.T($"，抑制开关={cfg.BlockAutostart}，原服务启动类型={cfg.ServiceStart}"));

        try
        {
            var taskReady = RestoreTask();
            RestoreService(cfg.EffectiveServiceStart());
            RunVendorIfIdle(taskReady);

            Log.Info(UiLoc.T("恢复配置文件里的抑制开关：")
                     + (VendorReleaseConfig.ClearBlockAutostartFile(modelPath) ? UiLoc.T("已清除") : UiLoc.T("未能清除（卸载继续）")));
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("恢复原厂自启时出错（卸载继续）：") + ex.Message);
        }
    }

    // ---------------------------------------------------------------- 计划任务

    private static bool RestoreTask()
    {
        var (exists, enabled, exe, workDir) = QueryTask();
        if (!exists)
        {
            Log.Info(UiLoc.T("恢复原厂自启：没有原厂计划任务，跳过"));
            return false;
        }

        if (enabled != true)
        {
            if (SetTaskEnabled(true))
            {
                var after = QueryTask();
                enabled = after.Enabled;
                Log.Info(UiLoc.T("恢复原厂自启：计划任务已重新启用"));
            }
            else
            {
                Log.Warn(UiLoc.T("恢复原厂自启：原厂计划任务没能重新启用"));
            }
        }

        if (enabled != true) return false;
        if (TaskTargetExists(exe, workDir)) return true;

        Log.Info(UiLoc.T("恢复原厂自启：计划任务目标文件不存在（原厂已被卸载），不执行该任务"));
        return false;
    }

    private static (bool Exists, bool? Enabled, string? Exe, string? WorkDir) QueryTask()
    {
        object? com = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return (false, null, null, null);

            dynamic svc = Activator.CreateInstance(type)!;
            com = (object)svc;
            svc.Connect();
            dynamic folder = svc.GetFolder(TaskDir);
            dynamic task = folder.GetTask(TaskName);
            var enabled = (bool)task.Enabled;

            string? exe = null, workDir = null;
            try
            {
                dynamic actions = task.Definition.Actions;
                if ((int)actions.Count >= 1)
                {
                    dynamic first = actions.Item(1);
                    if ((short)first.Type == 0)
                    {
                        var p = (string)first.Path;
                        exe = string.IsNullOrWhiteSpace(p) ? null : p;
                        var wd = (string)first.WorkingDirectory;
                        workDir = string.IsNullOrWhiteSpace(wd) ? null : wd;
                    }
                }
            }
            catch
            {
                // 读不到动作按"不知道"处理：仍算存在，后面按"目标还活着"对待
            }
            return (true, enabled, exe, workDir);
        }
        catch
        {
            return (false, null, null, null);
        }
        finally
        {
            if (com is not null)
            {
                try { Marshal.FinalReleaseComObject(com); } catch { /* 释放失败不影响结果 */ }
            }
        }
    }

    private static bool SetTaskEnabled(bool on)
    {
        object? com = null;
        var err = "";
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                err = UiLoc.T("Schedule.Service 不可用");
            }
            else
            {
                dynamic svc = Activator.CreateInstance(type)!;
                com = (object)svc;
                svc.Connect();
                dynamic task = svc.GetFolder(TaskDir).GetTask(TaskName);
                task.Enabled = on;
                if ((bool)task.Enabled == on) return true;
                err = UiLoc.T($"设置后回读仍为 {(bool)task.Enabled}");
            }
        }
        catch (Exception ex)
        {
            err = ex.Message;
        }
        finally
        {
            if (com is not null)
            {
                try { Marshal.FinalReleaseComObject(com); } catch { /* 忽略 */ }
            }
        }

        var full = TaskDir + @"\" + TaskName;
        var rc = Installer.RunHidden(System32("schtasks.exe"),
            $"/Change /TN \"{full}\" {(on ? "/ENABLE" : "/DISABLE")}", 8000);
        var check = QueryTask();
        if (check.Exists && check.Enabled == on) return true;

        Log.Warn(UiLoc.T($"恢复原厂计划任务失败：COM={err}；schtasks rc={rc}"));
        return false;
    }

    private static bool TaskTargetExists(string? exe, string? workDir)
    {
        if (string.IsNullOrWhiteSpace(exe)) return true;
        try
        {
            var full = Path.IsPathRooted(exe)
                ? exe
                : !string.IsNullOrWhiteSpace(workDir)
                    ? Path.Combine(workDir!, exe!)
                    : exe;
            return !Path.IsPathRooted(full) || File.Exists(full);
        }
        catch
        {
            return true;
        }
    }

    // ---------------------------------------------------------------- 服务

    private static void RestoreService(string savedStart)
    {
        var start = ReadServiceStart();
        if (start is null)
        {
            Log.Info(UiLoc.T("恢复原厂自启：没有 hkosdservice，跳过"));
            return;
        }

        // 3 = demand：Q-Control 抑制时写的就是它。恢复成抑制前记下的启动类型。
        if (start == 3)
        {
            var want = savedStart == "demand" ? "auto" : savedStart;
            if (SetServiceStart(want))
                Log.Info(UiLoc.T($"恢复原厂自启：hkosdservice 启动类型已从 demand 恢复为 {want}"));
            start = ReadServiceStart();
        }

        if (start is 0 or 1 or 2 or 3)
            StartServiceIfStopped();
    }

    private static int? ReadServiceStart()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\" + ServiceName);
            if (key?.GetValue("Start") is { } raw)
            {
                try { return Convert.ToInt32(raw); }
                catch { return null; }
            }
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool SetServiceStart(string kind)
    {
        var want = kind switch
        {
            "boot" => 0,
            "system" => 1,
            "auto" => 2,
            "demand" => 3,
            "disabled" => 4,
            _ => 2,
        };
        var label = want switch
        {
            0 => "boot", 1 => "system", 2 => "auto", 3 => "demand", _ => "disabled",
        };

        Installer.RunHidden(System32("sc.exe"), $"config {ServiceName} start= {label}", 8000);
        return ReadServiceStart() == want;
    }

    private static void StartServiceIfStopped()
    {
        try
        {
            using var svc = new ServiceController(ServiceName);
            if (svc.Status is ServiceControllerStatus.Running or ServiceControllerStatus.StartPending)
            {
                Log.Info(UiLoc.T("恢复原厂自启：hkosdservice 已在运行"));
                return;
            }
        }
        catch
        {
            // 服务被禁用 / 查询失败：交给 sc start 试一次，失败记日志
        }

        var rc = Installer.RunHidden(System32("sc.exe"), $"start {ServiceName}", 12000);
        Log.Info(rc == 0 ? UiLoc.T("恢复原厂自启：hkosdservice 已启动") : UiLoc.T($"恢复原厂自启：hkosdservice 启动返回 {rc}"));
    }

    // ---------------------------------------------------------------- 拉起原厂

    private static void RunVendorIfIdle(bool taskReady)
    {
        var running = VendorApps.Any(name =>
        {
            var procs = Process.GetProcessesByName(name);
            try { return procs.Length > 0; }
            finally { foreach (var p in procs) p.Dispose(); }
        });
        if (running)
        {
            Log.Info(UiLoc.T("恢复原厂自启：原厂进程已在运行，不再拉起"));
            return;
        }
        if (!taskReady)
        {
            Log.Info(UiLoc.T("恢复原厂自启：原厂登录任务不可用，未拉起原厂进程"));
            return;
        }

        var full = TaskDir + @"\" + TaskName;
        var rc = Installer.RunHidden(System32("schtasks.exe"), $"/run /tn \"{full}\"", 10000);
        Log.Info(rc == 0
            ? UiLoc.T("恢复原厂自启：已执行原厂登录任务（守护进程与托盘恢复）")
            : UiLoc.T($"恢复原厂自启：执行原厂登录任务返回 {rc}"));
    }

    private static string System32(string exe)
        => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), exe);
}
