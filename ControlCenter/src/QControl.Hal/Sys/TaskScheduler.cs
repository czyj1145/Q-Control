namespace QControl.Hal.Sys;

/// <summary>
/// 计划任务查询（**只读**）。走 COM `Schedule.Service`。
///
/// 为什么不用 `schtasks /query`：
///   ① 它的输出是人读表格，列名随系统语言变（简中「任务名 / 状态 / 下次运行时间」），
///      解析必然在别的语言上静默失效；
///   ② 判断"任务被禁用了"要读 `Enabled` 字段，`schtasks` 的列表里只有状态文字
///      「已禁用」，又是一个本地化字符串；
///   ③ `schtasks /xml` 的输出编码还不一定是 ANSI（可能是 UTF-16），
///      解码错就会得到一串带 \0 的乱码，且只在中文任务名上暴露。
///   COM 的属性是强类型的 `bool`，跟语言无关。
///
/// ⚠️ "不存在"和"读不到"都返回 `exists=false`：这里只用于显示和"跳过"，
///    误判的代价只是少一条提示。**绝不能**用它来决定写操作（写操作必须自己确认）。
/// </summary>
public static class TaskScheduler
{
    /// <summary>
    /// 读回任务定义的 **XML 原文**（`ITaskDefinition.XmlText`）。读不到回 null。
    ///
    /// <para>
    /// 用途只有一个：验证"XML 里写了的东西真的成了任务的属性"。`<Repetition>`、`<ExecutionTimeLimit>`
    /// 这类元素**不**在 `Query` / `QueryTarget` 的返回里，而写错位置时 Windows 是静默忽略的 ——
    /// 任务照样建得出来、一次都不会按周期跑，现实里要到"卡死那天没人救"才会发现。
    /// </para>
    /// </summary>
    public static string? DefinitionXml(string folder, string name)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return null;

            dynamic svc = Activator.CreateInstance(type)!;
            try
            {
                svc.Connect();
                dynamic dir = svc.GetFolder(folder);
                dynamic task = dir.GetTask(name);
                return (string?)task.Definition.XmlText;
            }
            finally
            {
                try { System.Runtime.InteropServices.Marshal.ReleaseComObject(svc); } catch { /* 不抛 */ }
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 查任务。`folder` 传 `"\\"` 表示根目录。
    /// 返回 `(是否存在, 是否启用)`；任务不存在时 `Enabled` 为 null ——
    /// 界面靠这个区分「没有这个任务」和「任务被禁用了」。
    /// </summary>
    public static (bool Exists, bool? Enabled) Query(string folder, string name)
    {
        var (exists, enabled, _, _) = QueryTarget(folder, name);
        return (exists, enabled);
    }

    /// <summary>
    /// 查任务，顺带取它的第一条动作：`(存在, 启用, exe, 工作目录)`。
    ///
    /// <para>
    /// 多这两项是为了判**入口是不是残留**（2026-12-08）：卸载原厂常常只删文件、不删任务，
    /// 任务在系统里"存在"，但它指向的 exe 已经不在了 —— 拿它当"装了"，采集就会对着一个
    /// 打不开的界面等满 90 秒。判据不能只看 `Exists`。
    /// </para>
    /// <para>
    /// ⚠️ 动作的 `Path` 经常**只写文件名**（本机实测 `ControlCenterDaemon.exe` + `/1`），
    ///    目录在 `WorkingDirectory` 里 —— 所以两项都要回，由调用方拼（`VendorGuidePlan.CombinePath`）。
    /// </para>
    /// <para>
    /// ⚠️ 读动作要 `Definition`（任务安全描述符），普通权限**可能**被拒。那种情况 `Exe` 回 null
    ///    = "不知道"，调用方必须按"还活着"处理（宁可多等，不可误跳过）。
    /// </para>
    /// </summary>
    public static (bool Exists, bool? Enabled, string? Exe, string? WorkDir) QueryTarget(
        string folder, string name)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return (false, null, null, null);

            dynamic svc = Activator.CreateInstance(type)!;
            try
            {
                svc.Connect();
                dynamic dir = svc.GetFolder(folder);
                dynamic task = dir.GetTask(name);
                var enabled = (bool)task.Enabled;

                string? exe = null, workDir = null;
                try
                {
                    dynamic actions = task.Definition.Actions;
                    if ((int)actions.Count >= 1)
                    {
                        dynamic first = actions.Item(1);
                        // 只认 Exec（TASK_ACTION_EXEC = 0）：其余类型本项目不产生，按读不到处理
                        if ((short)first.Type == 0)
                        {
                            var path = (string)first.Path;
                            exe = string.IsNullOrWhiteSpace(path) ? null : path;
                            var wd = (string)first.WorkingDirectory;
                            workDir = string.IsNullOrWhiteSpace(wd) ? null : wd;
                        }
                    }
                }
                catch
                {
                    // 安全描述符读不到：exe / workDir 保持 null（= 不知道），不影响存在性结论
                }

                return (true, enabled, exe, workDir);
            }
            finally
            {
                // COM 对象没有 IDisposable；显式放掉引用让 RCW 尽快释放。
                // ⚠️ 释放失败必须吞掉：finally 里一抛，外层 catch 会把已经查到的
                //    "任务存在 + 目标 exe 在不在"整个改写成"任务不存在"，
                //    于是装着原厂的机器被判成 Absent、白丢一次引导（2026-12-08）。
                try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(svc); }
                catch { /* 结论已经拿到，释放失败不改变它 */ }
            }
        }
        catch
        {
            // 目录不存在 / 任务不存在 / COM 不可用（非交互会话）—— 一律按"不存在"处理
            return (false, null, null, null);
        }
    }

    // ------------------------------------------------------------ 读动作（迁移用）

    /// <summary>
    /// 读任务的第一条动作：`(exe 路径, 参数)`。读不到就 `(null, null)`。
    ///
    /// 唯一用途是**判断自启入口还能不能用**（升级后目标 exe 被删 / 被换名，
    /// 见 `Autostart.RepairDeadEntry`）。只取第一条：本项目的任务永远只有一条 Exec。
    ///
    /// ⚠️ `Definition` 要读任务的安全描述符，普通权限**可能**拿到访问被拒 ——
    ///    那种情况按"读不到"处理，调用方会跳过修复而不是乱改。
    /// </summary>
    public static (string? Exe, string? Args) ActionCommand(string folder, string name)
    {
        object? com = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return (null, null);

            dynamic svc = Activator.CreateInstance(type)!;
            com = (object)svc;
            svc.Connect();
            dynamic task = svc.GetFolder(folder).GetTask(name);
            dynamic actions = task.Definition.Actions;
            if ((int)actions.Count < 1) return (null, null);

            dynamic first = actions.Item(1);
            // 只认 Exec（TASK_ACTION_EXEC = 0）；其余类型本项目不产生，当作读不到
            if ((short)first.Type != 0) return (null, null);

            var exe = (string)first.Path;
            var args = (string)first.Arguments;
            return (string.IsNullOrWhiteSpace(exe) ? null : exe,
                    string.IsNullOrWhiteSpace(args) ? null : args);
        }
        catch
        {
            return (null, null);
        }
        finally
        {
            if (com is not null)
            {
                try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(com); }
                catch { /* 释放失败不影响结果 */ }
            }
        }
    }

    // ------------------------------------------------------------ 读设置（补策略用）

    /// <summary>
    /// 读任务的「失败后重启」设置：`(次数, 间隔)`。读不到返回 `(null, null)`。
    ///
    /// 唯一用途是**判断老任务要不要补上这条设置**（`Autostart.RepairRestartPolicy`）——
    /// 这次加的是 XML 里的 `<RestartOnFailure>`，而已有任务不会被重写。
    ///
    /// ⚠️ 和 <see cref="ActionCommand"/> 一样，`Definition` 可能要任务的安全描述符，
    ///    普通权限**可能**被拒 —— 那种情况必须回 `null`（= "不知道"），不能回 0，
    ///    否则调用方会把它当成"没设置"而去做需要管理员的整段重写。
    /// </summary>
    public static (int? Count, string? Interval) RestartPolicy(string folder, string name)
    {
        object? com = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return (null, null);

            dynamic svc = Activator.CreateInstance(type)!;
            com = (object)svc;
            svc.Connect();
            dynamic settings = svc.GetFolder(folder).GetTask(name).Definition.Settings;
            return ((int)settings.RestartCount, (string?)settings.RestartInterval);
        }
        catch
        {
            return (null, null);
        }
        finally
        {
            if (com is not null)
            {
                try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(com); }
                catch { /* 释放失败不影响结果 */ }
            }
        }
    }

    /// <summary>
    /// 读任务的「系统不再空闲时停止」（`StopOnIdleEnd`）。读不到返回 `null`（= 不知道）。
    ///
    /// 为什么单独读它：任务的 `IdleSettings` 段**缺省时 Windows 的默认值是 true** ——
    /// 注册出来的任务照样"存在、启用"，但用户在打游戏（有输入、有负载，系统不再空闲）
    /// 或者任何让系统退出空闲判定的时候，任务调度器会直接 `TerminateProcess` 掉常驻进程：
    /// 进程不跑 `on_quit`（日志里没有 `[quit]` 那一行）、托盘图标直接消失，
    /// 而 `RestartOnFailure` 只对"失败"生效，被"停止"不算失败 ⇒ 不会自动回来。
    /// 2026-12-04 用户报的"打着游戏 10 分钟左右软件后台消失、关掉游戏又出来、灯变回默认"
    /// 就是这条（见 `Autostart.BuildTaskXml` 里显式的 `<IdleSettings>`）。
    ///
    /// 和 <see cref="RestartPolicy"/> 一样：`Definition` 可能要任务的安全描述符，
    /// 普通权限可能被拒 —— 那种情况必须回 `null`，不能回 false。
    /// </summary>
    public static bool? StopOnIdleEnd(string folder, string name)
    {
        object? com = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return null;

            dynamic svc = Activator.CreateInstance(type)!;
            com = (object)svc;
            svc.Connect();
            dynamic settings = svc.GetFolder(folder).GetTask(name).Definition.Settings;
            // ⚠️ `StopOnIdleEnd` 在 **`IdleSettings` 子对象**上，不是 Settings 的直接属性
            //    （直接取会抛 RuntimeBinderException，被 catch 吞成 null —— 2026-12-04 踩过）
            return (bool)settings.IdleSettings.StopOnIdleEnd;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (com is not null)
            {
                try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(com); }
                catch { /* 释放失败不影响结果 */ }
            }
        }
    }

    // ------------------------------------------------------------ 启动（零 UAC 的入口）

    /// <summary>`TASK_STATE_RUNNING`（`IRegisteredTask.State` 的枚举值）。</summary>
    private const int TaskStateRunning = 4;

    /// <summary>`SCHED_E_TASK_ATTEMPTED` 之类都不重要，只用这一个：任务正在运行。</summary>
    private const uint ErrTaskAlreadyRunning = 0x8004131E;

    /// <summary>
    /// **按需启动一个已注册的任务** —— 这是「装一次，之后所有启动都不弹 UAC」的关键。
    ///
    /// 任务计划服务用任务里存的 `<RunLevel>HighestAvailable</RunLevel>` 令牌启动它，
    /// 调用方是普通权限也照样给完整管理员令牌，而且**不经过 AppInfo ⇒ 不弹 UAC**。
    /// 前提有两条，缺一不可（本项目的 `Autostart.BuildTaskXml` 两个都满足）：
    ///   · Principal 是**当前用户**（不是 SYSTEM / 别的账号）；
    ///   · `<AllowStartOnDemand>true</AllowStartOnDemand>`，且执行时用户已登录
    ///     （`InteractiveToken` 要求会话在）。
    ///
    /// 返回三态分得开：`(Ok=false, AlreadyRunning=true)` 不是错误 —— 说明实例本来就
    /// 在跑（`MultipleInstancesPolicy=IgnoreNew` 下再 Run 会抛 0x8004131E），
    /// 调用方应当去"叫窗口"而不是报失败。
    /// </summary>
    public static (bool Ok, bool AlreadyRunning, string Error) Run(string folder, string name)
    {
        object? com = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null) return (false, false, "Schedule.Service 不可用");

            dynamic svc = Activator.CreateInstance(type)!;
            com = (object)svc;
            svc.Connect();
            dynamic dir = svc.GetFolder(folder);
            dynamic task = dir.GetTask(name);

            // 先看状态：正在运行就不用 Run（省一次异常，也避免把 AlreadyRunning 判丢）
            if ((int)task.State == TaskStateRunning) return (false, true, "任务已在运行");

            task.Run(null);
            return (true, false, "");
        }
        catch (Exception e)
        {
            var already = e is System.Runtime.InteropServices.COMException ce
                          && (uint)ce.HResult == ErrTaskAlreadyRunning;
            return (false, already, e.Message);
        }
        finally
        {
            if (com is not null)
            {
                try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(com); }
                catch { /* 释放失败不影响结果 */ }
            }
        }
    }

    // ------------------------------------------------------------ 写（注册 / 删除）

    /// <summary>`ITaskFolder::RegisterTask` 的 Flags：存在则覆盖（TASK_CREATE_OR_UPDATE）。</summary>
    private const int TaskCreateOrUpdate = 6;

    /// <summary>`TASK_LOGON_INTERACTIVE_TOKEN` —— 用当前登录令牌跑，不存密码。</summary>
    private const int TaskLogonInteractiveToken = 3;

    /// <summary>
    /// 注册（或覆盖）一个任务。**XML 由调用方给**（见 `Autostart.BuildTaskXml`）：
    /// 逐字段 COM 赋值踩过早绑定的坑（字段一多就漏），传 XML 只有一次调用。
    ///
    /// ⚠️ 只有管理员能注册 `RunLevel=HighestAvailable` 的任务；非管理员会在这里
    ///    拿到 COM 异常（通常是 0x80070005）。**这是预期结果**，调用方负责解释，
    ///    不要当成"未知错误"吞掉。
    ///
    /// ⚠️ 注册成功后必须**回读**（`Query`）确认。COM 返回 S_OK 但任务查不到的情况
    ///    真出现过 —— 那时如果直接报"已开启"，用户开机会发现根本没起来。
    /// </summary>
    public static bool Register(string folder, string name, string xml, string userId,
                                out string error)
    {
        error = "";
        object? com = null;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                error = "Schedule.Service 不可用（计划任务服务未启动？）";
                return false;
            }

            dynamic svc = Activator.CreateInstance(type)!;
            com = (object)svc;
            svc.Connect();
            dynamic dir = svc.GetFolder(folder);

            // 七个参数一个都不能省。Password / Sddl 必须发 **VT_EMPTY（null）**，
            // 不能发空字符串：空串会被当成"给了个空密码"去校验，注册直接回
            // 0x8007052E「用户名或密码不正确」（非管理员实测踩到，极难从错误码
            // 联想到是引号里多了两个字节）。InteractiveToken 本来就不用密码。
            dir.RegisterTask(name, xml, TaskCreateOrUpdate, userId, null,
                             TaskLogonInteractiveToken, null);
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
        finally
        {
            if (com is not null)
            {
                try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(com); }
                catch { /* 释放失败不影响结果 */ }
            }
        }
    }

    /// <summary>删除任务。任务本来就不存在时返回 true（达成目的），与 `tray.delete_task` 同口径。</summary>
    public static bool Delete(string folder, string name, out string error)
    {
        error = "";
        object? com = null;
        bool connected = false;
        try
        {
            var type = Type.GetTypeFromProgID("Schedule.Service");
            if (type is null)
            {
                error = "Schedule.Service 不可用";
                return false;
            }

            dynamic svc = Activator.CreateInstance(type)!;
            com = (object)svc;
            svc.Connect();
            connected = true;
            dynamic dir = svc.GetFolder(folder);
            dir.DeleteTask(name, 0);
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;

            // ⚠️ "任务不存在 = 已经是想要的状态"这条**只在问得到之前提**（2026-12-10 审查）：
            //    `Query` 在 COM 整个用不了时同样回 `Exists=false`（它分不出"没这个任务"和
            //    "没法查"）。以前无条件 `return !Query(...).Exists`，于是计划任务服务被禁用、
            //    连接被拒的机器上 Delete 报成功 —— 界面显示"开机自启已关闭"，任务其实还在，
            //    而且这条谎还会盖掉真正的错误信息。连不上服务就照实失败。
            if (!connected) return false;

            return !Query(folder, name).Exists;
        }
        finally
        {
            if (com is not null)
            {
                try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(com); }
                catch { /* 忽略 */ }
            }
        }
    }
}
