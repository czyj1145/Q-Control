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

    /// <summary>轮询间隔（秒）。</summary>
    private const double PollSeconds = 2;

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private static long _lastBeatMs = -1;            // -1 = 还没开始跳（界面没起来）
    private static string _phase = "启动";
    private static int _started;

    private static double Now => Clock.Elapsed.TotalSeconds;

    /// <summary>界面线程每拍调一次（由窗口里的定时器调）。</summary>
    public static void Beat() => Interlocked.Exchange(ref _lastBeatMs, (long)(Now * 1000));

    /// <summary>
    /// 标记界面线程**当前进到哪一步**（"刷新" / "调色写入" / "切页"…）。
    /// 卡住时这行就是"卡在哪"的答案，所以调用点要选在会阻塞的地方。
    /// </summary>
    public static void Phase(string phase) => Volatile.Write(ref _phase, phase);

    /// <summary>起看门狗（只起一次；界面反复开关不影响它）。</summary>
    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        var t = new Thread(Watch)
        {
            IsBackground = true,
            Name = "cc-ui-beat",
            Priority = ThreadPriority.BelowNormal,
        };
        t.Start();
    }

    /// <summary>界面关掉时把心跳置回"还没开始"，免得下次进来先报一次假卡顿。</summary>
    public static void Reset()
    {
        Interlocked.Exchange(ref _lastBeatMs, -1);
        Volatile.Write(ref _phase, "启动");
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
                        $"[ui] 界面线程已 {lag:0} 秒没有心跳（最后一步：{Volatile.Read(ref _phase)}）"
                        + " —— 窗口与托盘会一起无响应；后端与 EC 是否正常看同期的 [ec] 行");
                }
            }
            else if (stalledSince >= 0)
            {
                Console.Error.WriteLine(
                    $"[ui] 界面线程恢复：卡了 {(Now - stalledSince):0} 秒（恢复前最后一步：{Volatile.Read(ref _phase)}）");
                stalledSince = -1;
            }
        }
    }
}
