using QControl.Hal.Sys;
// ⚠️ 必须起别名：System.Threading.Tasks.TaskScheduler 与 Hal 的同名类冲突
//    （implicit usings 已经把 System.Threading.Tasks 引进来了）
using Scheduler = QControl.Hal.Sys.TaskScheduler;

namespace QControl.App;

/// <summary>
/// 开机自启的真机自检（`--autostart-selftest`）。
///
/// **不碰真实的自启入口**：用临时任务名 `QControl.Selftest` 和临时
/// Run 值 `QControlSelftest` 走一遍"注册 → 回读 → 删除 → 回读为空"，
/// 跑完就清掉。真实任务名是 `QControl`，验证时误删它
/// 会直接改变用户的开机行为 —— 这种事不能拿"我觉得没影响"来赌。
///
/// 这个自检能证明的事：
///   ① 计划任务 XML 是 Windows 认的（`RegisterTask` 不报错）；
///   ② 注册后**回读得到**（COM 回 S_OK 但任务不存在的情况出现过）；
///   ③ 删除干净（不留垃圾任务）；
///   ④ 注册表 Run 项读写正常；
///   ⑤ 自启命令到底指向哪个 exe（静默启动器在不在）。
/// </summary>
internal static class AutostartCheck
{
    private const string TempTask = "QControl.Selftest";
    private const string TempWdTask = "QControl.WatchdogSelftest";
    private const string TempRun = "QControlSelftest";

    public static int Run(int port)
    {
        var cmd = Autostart.TrayCommand(port);

        Console.WriteLine(new string('=', 66));
        Console.WriteLine(Loc.T(" 开机自启自检（临时名字，不碰真实自启入口）"));
        Console.WriteLine(new string('=', 66));

        var admin = Autostart.IsAdmin();
        var runLevel = admin ? "HighestAvailable" : "LeastPrivilege";
        var who = $"{Environment.UserDomainName}\\{Environment.UserName}";
        var failed = CheckCurrentState(cmd)
                     + CheckTaskRoundTrip(cmd, admin, runLevel, who)
                     + CheckWatchdogTask(port, runLevel, who)
                     + CheckRunValue(cmd);

        // ---- 结论 ----
        Console.WriteLine();
        Console.WriteLine(new string('=', 66));
        Console.WriteLine(failed == 0
            ? Loc.T(" => 通过：自启链路可用（真实自启入口未改动）")
            : Loc.T($" => 不通过：{failed} 项失败"));
        Console.WriteLine(new string('=', 66));
        return failed == 0 ? 0 : 1;
    }

    private static int CheckCurrentState(AutostartCommand cmd)
    {
        var failed = 0;
        // ---- [1] 现状 ----
        Console.WriteLine();
        Console.WriteLine(Loc.T("[1] 当前状态"));
        var task = Scheduler.Query(@"\", Autostart.TaskName);
        Console.WriteLine(Loc.T($"  管理员           : {(Autostart.IsAdmin() ? "是" : "否（注册最高权限任务会失败，这是预期）")}"));
        Console.WriteLine(Loc.T($"  真实任务存在     : {(task.Exists ? "是" : "否")}")
                          + (task.Exists ? Loc.T($"（启用：{task.Enabled}）") : ""));
        Console.WriteLine(Loc.T($"  Run 项           : {Autostart.RunValue() ?? "（空）"}"));
        var wd = Scheduler.Query(@"\", Autostart.WatchdogTaskName);
        Console.WriteLine(Loc.T($"  看护任务         : {(wd.Exists ? "存在" : "**没有**（卡死时没有进程外兜底）")}")
                          + (wd.Exists ? Loc.T($"（启用：{wd.Enabled}）") : ""));
        Console.WriteLine($"  IsOn()           : {(Autostart.IsOn() ? "开" : "关")}");
        // 任务"存在"和"起得来"是两件事：升级后指向的目标 exe 可能已经不在了
        var (taskExe, taskArgs) = Scheduler.ActionCommand(@"\", Autostart.TaskName);
        Console.WriteLine(Loc.T($"  任务实际指向     : {(taskExe ?? "（读不到）")}")
                          + (taskArgs is null ? "" : " " + taskArgs));
        if (taskExe is not null && !File.Exists(taskExe))
            Console.WriteLine(Loc.T("  [WARN] 上面这个路径不存在 —— 开机不会起任何东西")
                              + Loc.T("（下次以管理员启动时会自动改指回主程序）"));
        Console.WriteLine();
        Console.WriteLine(Loc.T("  自启将拉起："));
        Console.WriteLine($"    exe            : {cmd.Exe}");
        Console.WriteLine($"    args           : {cmd.Args}");
        Console.WriteLine($"    cwd            : {cmd.WorkingDir}");
        Console.WriteLine(Loc.T($"    入口可用        : {(Autostart.SelfEntryPresent(cmd) ? "是（主程序自己，无控制台）" : "**否** — 主程序不在：" + cmd.Exe)}"));
        if (!Autostart.SelfEntryPresent(cmd)) failed++;
        return failed;
    }

    private static int CheckTaskRoundTrip(AutostartCommand cmd, bool admin, string runLevel, string who)
    {
        var failed = 0;
        Console.WriteLine();
        Console.WriteLine(Loc.T("[2] 计划任务注册 / 回读 / 删除（临时任务名）"));

        // 非管理员注册不了 HighestAvailable，但「XML 能不能被 Windows 解析」
        // 这件事必须验证 —— 退回成 LeastPrivilege 的临时任务只验通路，
        // 生产路径永远是 HighestAvailable（登录时免 UAC + 能写 EC）。
        if (!admin)
            Console.WriteLine(Loc.T("  非管理员：临时任务改用 LeastPrivilege 注册，只验 XML/COM 通路；")
                              + Loc.T("\n           真实注册需要管理员（开 UAC 后重跑本自检即可全绿）"));

        var xml = Autostart.BuildTaskXml(cmd, runLevel);
        if (Scheduler.Register(@"\", TempTask, xml, who, out var err))
        {
            Console.WriteLine(Loc.T($"  [ OK ] RegisterTask 成功（{runLevel}）"));
            if (Scheduler.Query(@"\", TempTask).Exists)
            {
                Console.WriteLine(Loc.T("  [ OK ] 回读：任务存在"));

                // XML 里加了 <RestartOnFailure>（2026-11-02）——「能被注册」不等于「真生效」：
                // 元素名拼错、放到 schema 不认的位置，Windows 都是**静默忽略**，任务照样建得出来。
                // 所以必须回读设置本身，这是本项目对 COM 的一贯口径（别只看 S_OK）。
                var (rc, ri) = Scheduler.RestartPolicy(@"\", TempTask);
                if (rc == Autostart.TaskRestartCount)
                    Console.WriteLine(Loc.T($"  [ OK ] 失败重启：{rc} 次 / 间隔 {ri ?? "（读不到）"}"));
                else
                {
                    Console.WriteLine(Loc.T($"  [FAIL] 失败重启没写进任务设置（读到 {(rc is null ? "读不到" : rc.ToString())}，")
                                      + Loc.T($"应为 {Autostart.TaskRestartCount}）"));
                    failed++;
                }

                // `StopOnIdleEnd` 默认值是 **true**：系统一"不再空闲"（打游戏 / 看视频 / 重负载）
                // 任务调度器就 TerminateProcess 掉常驻进程，进程跑不到 on_quit、托盘直接消失
                // （2026-12-04）。XML 里必须显式关掉，而且要回读确认 —— 元素名写错时 Windows 静默忽略。
                var idle = Scheduler.StopOnIdleEnd(@"\", TempTask);
                if (idle is false)
                    Console.WriteLine(Loc.T("  [ OK ] 空闲停止：关（系统不再空闲时不会杀掉常驻进程）"));
                else if (idle is null)
                    Console.WriteLine(Loc.T("  [ -- ] 空闲停止：读不到（非管理员下 Definition 可能被拒，不算失败）"));
                else
                {
                    Console.WriteLine(Loc.T("  [FAIL] 空闲停止仍是开：打游戏 / 重负载时任务会把常驻进程杀掉")
                                      + Loc.T("（<IdleSettings><StopOnIdleEnd>false</StopOnIdleEnd> 没生效）"));
                    failed++;
                }
            }
            else
            {
                Console.WriteLine(Loc.T("  [FAIL] 回读：任务不存在（COM 说成功但系统里没有）"));
                failed++;
            }
        }
        else
        {
            Console.WriteLine(Loc.T("  [FAIL] RegisterTask 失败：") + err);
            if (!admin) Console.WriteLine(Loc.T("         权限导致的失败在管理员下会消失，")
                                          + Loc.T("但这里算失败，别把「没验到」当成「验过了」"));
            failed++;
        }

        if (Scheduler.Query(@"\", TempTask).Exists)
        {
            if (Scheduler.Delete(@"\", TempTask, out var delErr)
                && !Scheduler.Query(@"\", TempTask).Exists)
                Console.WriteLine(Loc.T("  [ OK ] 已删除，回读确认不存在"));
            else
            {
                Console.WriteLine(Loc.T("  [FAIL] 删除失败：") + delErr);
                failed++;
            }
        }
        return failed;
    }

    private static int CheckWatchdogTask(int port, string runLevel, string who)
    {
        var failed = 0;
        // ---- [2b] 看护任务的 XML（每 2 分钟探测 + 短执行时限）----
        //
        // 为什么单独验：看护任务的 XML 里有 `<Repetition>` 与 `<ExecutionTimeLimit>` 两段
        // 自启任务没有的东西 —— 元素名或位置写错时 Windows 是**静默忽略**的：任务建得出来、
        // 一次都不会按周期跑，而这件事在"卡死那天"之前没有任何表象。
        // 同样用临时名字，注册 → 回读 → 删除，不碰真实入口。
        Console.WriteLine();
        Console.WriteLine(Loc.T("[2b] 看护任务 XML（临时任务名）"));
        var wdCmd = Autostart.WatchdogCommand(port);
        Console.WriteLine($"    exe / args     : {wdCmd.Exe} {wdCmd.Args}");
        var wdXml = Autostart.BuildWatchdogTaskXml(wdCmd, runLevel);
        if (Scheduler.Register(@"\", TempWdTask, wdXml, who, out var wdErr))
        {
            Console.WriteLine(Loc.T($"  [ OK ] RegisterTask 成功（{runLevel}）"));
            if (Scheduler.Query(@"\", TempWdTask).Exists)
            {
                Console.WriteLine(Loc.T("  [ OK ] 回读：任务存在"));

                // 关键：**周期**必须活到任务属性里。写错位置（比如 <Repetition> 放到 Trigger 外面）
                // Windows 静默忽略 —— 任务建得出来，但只在 StartBoundary 那一次跑过，之后再也不跑。
                // 那时"看护任务存在"是真的，而"卡死有人救"是假的。
                var xmlBack = Scheduler.DefinitionXml(@"\", TempWdTask);
                var intervalOk = xmlBack is not null
                                 && xmlBack.Contains($"<Interval>PT{Autostart.WatchdogIntervalMin}M</Interval>",
                                                     StringComparison.OrdinalIgnoreCase);
                if (intervalOk)
                    Console.WriteLine(Loc.T($"  [ OK ] 周期回读：每 {Autostart.WatchdogIntervalMin} 分钟（Repetition 生效）"));
                else
                {
                    Console.WriteLine(Loc.T("  [FAIL] 周期没写进任务定义：看护只会在建任务那一刻跑一次")
                                      + Loc.T("（卡死时没人救）"));
                    failed++;
                }

                if (Scheduler.Delete(@"\", TempWdTask, out var wdDelErr) && !Scheduler.Query(@"\", TempWdTask).Exists)
                    Console.WriteLine(Loc.T("  [ OK ] 已删除，回读确认不存在"));
                else
                {
                    Console.WriteLine(Loc.T("  [FAIL] 删除临时看护任务失败：") + wdDelErr);
                    failed++;
                }
            }
            else
            {
                Console.WriteLine(Loc.T("  [FAIL] 回读：任务不存在（COM 说成功但系统里没有）"));
                failed++;
            }
        }
        else
        {
            Console.WriteLine(Loc.T("  [FAIL] 看护任务 RegisterTask 失败：") + wdErr);
            failed++;
        }
        return failed;
    }

    private static int CheckRunValue(AutostartCommand cmd)
    {
        var failed = 0;
        Console.WriteLine();
        Console.WriteLine(Loc.T("[3] 注册表 Run 项往返（临时值名）"));
        if (Autostart.SetRun(cmd, TempRun))
        {
            var back = Autostart.ReadRun(TempRun);
            Console.WriteLine(Loc.T($"  [ OK ] 写入并回读：{back}"));
            if (back != cmd.CommandLine)
            {
                Console.WriteLine(Loc.T($"  [FAIL] 回读值与预期不同：{cmd.CommandLine}"));
                failed++;
            }
        }
        else
        {
            Console.WriteLine(Loc.T("  [FAIL] 写入 HKCU Run 项失败"));
            failed++;
        }
        if (Autostart.DeleteRun(TempRun) && Autostart.ReadRun(TempRun) is null)
            Console.WriteLine(Loc.T("  [ OK ] 已删除，回读为空"));
        else
        {
            Console.WriteLine(Loc.T("  [FAIL] 删除临时 Run 项失败"));
            failed++;
        }
        return failed;
    }
}
