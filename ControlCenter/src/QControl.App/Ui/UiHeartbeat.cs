using System.Diagnostics;
using System.Threading;
using System.Windows.Threading;

namespace QControl.App.Ui;

/// <summary>
/// 界面线程的**心跳看门狗**：回答一个以前从日志里查不出来的问题 ——
/// 「界面卡住了，还是后端/EC 卡住了？」
///
/// <para>
/// 为什么要它（2026-12-09 晚现场）：连续调键盘背光颜色之后，用户看到的是
/// 「窗口不能点、托盘也不能点」，必须重启程序；而同一时刻原厂控制中心照常可用，
/// 日志里既没有 EC 慢往返、也没有原厂争用 —— 也就是说 EC 那一侧一切正常，
/// 卡住的是**我们自己的界面线程**。这类冻结在旧日志里唯一的痕迹是"几分钟没有新行"，
/// 既分不清是界面、后端还是 EC，也没法回答"卡在哪一步"。
/// </para>
///
/// <para>
/// 做法：界面线程上挂一个 1 秒的 <see cref="DispatcherTimer"/>（它排不上队就是卡住了），
/// 后台线程每 2 秒看一眼时间戳。滞后超过 <see cref="StallSeconds"/> 秒记一行开始、
/// 恢复时再记一行时长，并带上界面线程最后进入的那一步（<see cref="Phase"/>）。
/// </para>
///
/// <para>
/// ⚠️ 只观测，**不做任何干预**：不杀线程、不弹窗、不重试。界面线程被同步阻塞之后，
///    从外面唯一安全的动作就是留证据；干预（关窗重启界面）会把"为什么卡"一起抹掉。
/// </para>
/// </summary>
internal static class UiHeartbeat
{
    /// <summary>滞后多少秒算"卡住"。1 秒一拍的心跳，5 秒已经极不正常。</summary>
    private const double StallSeconds = 5;

    /// <summary>
    /// 卡到多少秒就交给**进程级自救**（自动重启程序）。30 秒是一次真卡死：正常的重排版 /
    /// 一次大 GC / 磁盘抖动都在秒级，连着 30 秒心跳排不上队只有一种解释 —— 界面线程被同步
    /// 阻塞了，而进程内没有任何办法让它重新开始跑。
    /// </summary>
    public const double FatalSeconds = 30;

    /// <summary>
    /// 卡到 <see cref="FatalSeconds"/> 时的回调（只回调一次；由 Program 接上"自动重启"）。
    /// 参数是给日志用的原因原文。**不在这里自己动手**：界面层不该决定进程要不要重启。
    /// </summary>
    internal static Action<string>? OnFatalStall;

    private static bool _fatalFired;


    /// <summary>轮询间隔（秒）。</summary>
    private const double PollSeconds = 2;

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static long _lastBeatMs = -1;            // -1 = 还没开始跳（界面没起来）
    private static string _phase = "启动";
    private static int _started;

    /// <summary>最近若干步的环形记录（卡住时整段打出来，才知道停在哪一步之后）。</summary>
    private const int Ring = 12;
    private static readonly string[] Steps = new string[Ring];
    private static int _stepCount;

    private static double Now => Clock.Elapsed.TotalSeconds;

    /// <summary>界面线程每拍调一次（由窗口里的定时器调）。</summary>
    public static void Beat() => Interlocked.Exchange(ref _lastBeatMs, (long)(Now * 1000));

    /// <summary>
    /// 标记界面线程**当前进到哪一步**（"刷新" / "调色写入" / "切页"…）。
    /// 卡住时这行就是"卡在哪"的答案，所以调用点要选在会阻塞的地方。
    /// </summary>
    public static void Phase(string phase) => Volatile.Write(ref _phase, phase);

    /// <summary>
    /// 一轮工作的收尾步骤：跨过它们的间隔是等待定时器或用户操作，不是代码执行时间。
    /// 定时器的 500 ms 与两次调色之间的间隔都会超过 300 ms 阈值，必须在这里截断。
    /// </summary>
    private static readonly string[] BoundarySteps = ["刷新:空闲", "背光:下发收尾"];

    /// <summary>
    /// 推进一步（同时更新 <see cref="Phase"/>，并进环形记录）。
    ///
    /// 只用一个 Phase 不够：卡住的现场只能看到"最后一步"，分不清是**卡在这一步里**
    /// 还是**下一步根本没开始**（后者说明卡在 WPF 自己的消息/渲染那一层）。
    /// 环形记录带上时间戳，卡住时整段打出来就分得清。
    /// </summary>
    public static void Step(string step)
    {
        var now = Now;
        var prev = Volatile.Read(ref _phase);
        var last = Interlocked.Read(ref _lastStepMs);
        Volatile.Write(ref _phase, step);
        Interlocked.Exchange(ref _lastStepMs, (long)(now * 1000));

        // 收尾步骤之后清掉计时基准：下一次 Step 与它之间隔的是定时器等待或用户操作，
        // 不是任何一段代码的执行时间。拿 300 ms 阈值去判，稳态下会每 5 秒误报一条
        // "刷新:空闲 用了 500 ms"，调色时也会把两次操作之间的间隔记成慢步骤。
        // 清掉后 last == 0，下一次不进入下面的判定；同一轮内部各步骤之间照常检测。
        if (Array.IndexOf(BoundarySteps, step) >= 0) Interlocked.Exchange(ref _lastStepMs, 0);

        // 慢步骤：单段超过 300 ms 就记一行（限频 5 秒）。
        // 冻结通常不是突然发生的 —— 先是 46 ms 变成 300 ms、再变成几秒，那一行是退化曲线。
        // 写 stdout 而不是 stderr：ERR 留给看门狗、往返失败这类真故障，
        // 也避免观测行触发自动记录的 ERR 触发器。
        if (last > 0 && now - last / 1000.0 > 0.3 && now - _lastSlowLogged > 5)
        {
            _lastSlowLogged = now;
            Console.WriteLine(Loc.T($"[ui] 慢步骤：{prev} 用了 {(now - last / 1000.0) * 1000:0} ms"));
        }

        var n = Interlocked.Increment(ref _stepCount);
        Steps[(n - 1) % Ring] = $"{now:0.0}s {step}";
    }

    private static long _lastStepMs;
    private static double _lastSlowLogged;

    /// <summary>环形记录里的最近几步（最旧在前）。</summary>
    private static string DumpSteps(int take)
    {
        var n = Volatile.Read(ref _stepCount);
        var from = Math.Max(0, n - take);
        var list = new List<string>();
        for (var i = from; i < n; i++)
        {
            var s = Steps[i % Ring];
            if (s is not null) list.Add(s);
        }
        return string.Join(" → ", list);
    }

    /// <summary>起看门狗（只起一次；界面反复开关不影响它）。</summary>
    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        var t = new Thread(Watch)
        {
            IsBackground = true,
            Name = "cc-ui-beat",
            // 原来放 BelowNormal：满载时会被普通线程饿住，卡顿计时与自救回调都会迟到。
            // 这里只睡 2 秒看一眼时间戳，Normal 足够轻，也能按时留下现场。
            Priority = ThreadPriority.Normal,
        };
        t.Start();
    }

    /// <summary>界面关掉时把心跳置回"还没开始"，免得下次进来先报一次假卡顿。</summary>
    public static void Reset()
    {
        Interlocked.Exchange(ref _lastBeatMs, -1);
        Volatile.Write(ref _phase, Loc.T("启动"));
    }

    private static void Watch()
    {
        var stalledSince = -1.0;
        while (true)
        {
            Thread.Sleep(TimeSpan.FromSeconds(PollSeconds));

            var last = Interlocked.Read(ref _lastBeatMs);
            if (last < 0) continue;                          // 界面没起来：不归这里管

            var lag = Now - last / 1000.0;
            if (lag >= StallSeconds)
            {
                if (stalledSince < 0)
                {
                    stalledSince = last / 1000.0;
                    Console.Error.WriteLine(
                        Loc.T($"[ui] 界面线程已 {lag:0} 秒没有心跳（最后一步：{Volatile.Read(ref _phase)}）")
                        + Loc.T(" —— 窗口与托盘会一起无响应；后端与 EC 是否正常看同期的 [ec] 行"));
                    Console.Error.WriteLine(Loc.T("[ui] 卡住前最后几步：") + DumpSteps(Ring));
                }

                // 卡到 20 秒还没有恢复 ⇒ 落一份转储（见 StallDumper 的注释：进程是提权跑的，
                // 外面拿不到托管栈，只有它自己能留下现场）。一个进程只写一次。
                // ⚠️ 写 300 MB 级文件要几秒，放在这条后台线程上，绝不碰界面线程。
                if (Now - stalledSince >= StallDumper.AfterSeconds && !StallDumper.AlreadyDumped)
                {
                    var dir = Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                        "Q-Control", "logs");
                    var dmp = StallDumper.Dump(dir, out var why);
                    Console.Error.WriteLine(dmp is not null
                        ? Loc.T($"[ui] 已写下卡死现场：{dmp}（dotnet-dump analyze 可看 clrstack -all）")
                        : Loc.T($"[ui] 写卡死现场失败：{why}"));
                }

                // 卡到 FatalSeconds 还没恢复 ⇒ 交给进程级自救（自动重启程序，见 Program 接线）。
                // 为什么必须重启而不是"再等等"：界面线程被同步阻塞之后，进程内连
                // Dispatcher.BeginInvoke 都排不上队 —— 没有任何方法能让它重新开始跑。
                // ⚠️ 只回调一次：重启是有代价的（风扇会交回固件一次），不许反复触发。
                if (!_fatalFired && Now - stalledSince >= FatalSeconds)
                {
                    _fatalFired = true;
                    try
                    {
                        OnFatalStall?.Invoke(
                            Loc.T($"界面线程 {Now - stalledSince:0} 秒没有心跳（最后一步：{Volatile.Read(ref _phase)}）"));
                    }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine(Loc.T("[ui] 自救回调失败：") + e.Message);
                    }
                }
            }
            else if (stalledSince >= 0)
            {
                Console.Error.WriteLine(
                    Loc.T($"[ui] 界面线程恢复：卡了 {(Now - stalledSince):0} 秒（恢复前最后一步：{Volatile.Read(ref _phase)}）"));
                stalledSince = -1;
                _fatalFired = false;      // 自己活过来了：下次再卡还能自救
            }
        }
    }
}
