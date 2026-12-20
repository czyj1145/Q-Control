namespace QControl.App.Logging;

/// <summary>
/// 进程级未处理异常兜底：把**没有经过调用方 catch 的异常**也写进日志（含完整堆栈）。
///
/// 为什么需要（2026-12-18）：此前只挂了 WPF Dispatcher 的 UnhandledException（见 UiHost），
/// 后台线程 / 线程池任务里漏掉的异常不经过它 —— 一旦把进程打崩，日志里只剩崩溃前最后
/// 一行，没有任何堆栈，翻日志只能靠猜。这里补两道：
///   · AppDomain.UnhandledException：终结性的未处理异常（写 [FATAL]，进程随后退出）；
///   · TaskScheduler.UnobservedTaskException：没人 await / Wait 的任务异常（写 [WARN] 并
///     SetObserved，避免终结器线程再把它抛出来把进程带崩）。
///
/// 设计取舍：
///   · 只写 Console.Error：FileLog 的 tee 已经包在上面，与其它日志同文件、同样带毫秒
///     时间戳；这里不直接碰 FileLog，免得日志总开关关着时仍然落盘。
///   · 处理器自身绝不抛异常（兜底日志失败不该改变进程结局）。
///   · Install 幂等：重复调用不会重复挂钩子。
/// </summary>
internal static class GlobalExceptionLog
{
    private static int _installed;

    public static void Install()
    {
        if (Interlocked.Exchange(ref _installed, 1) != 0) return;

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                // 先落独立的崩溃现场文件（堆栈 + 进程信息 + 日志尾部），再写日志行。
                var dump = CrashDump.Write(e.ExceptionObject, e.IsTerminating);
                // Exception.ToString() 带类型、消息与完整堆栈；非 Exception 对象退回 ToString。
                Console.Error.WriteLine(Loc.T($"[FATAL] 未处理异常（IsTerminating={e.IsTerminating}）：{e.ExceptionObject}"));
                if (dump is not null)
                    Console.Error.WriteLine(Loc.T($"[FATAL] 崩溃现场已写入：{dump}"));
            }
            catch { /* 兜底：处理器自身不抛 */ }
        };

        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            try
            {
                // AggregateException 的 ToString 会列出每个内层异常的堆栈。
                // 走标准输出：没人观察的任务异常由终结器线程扫到，程序没崩、也不一定影响
                // 功能 —— 作为 WARN 留下线索即可，不带 ERR 标记、不触发自动记录。
                Console.WriteLine(Loc.T($"[WARN] 未观察的任务异常：{e.Exception}"));
            }
            catch { /* 同上 */ }
            try { e.SetObserved(); } catch { }
        };
    }
}
