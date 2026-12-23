using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace QControl.App.Mem;

/// <summary>
/// 「把工作集还给系统」—— 唯一还能真正压低常驻内存的动作（2026-10-27 加）。
///
/// 为什么需要它：GC（工作站 + 非并发 + Conserve 9 + LOH 门槛 128K）只能把**托管堆**
/// 里没人要的对象还给 OS。它管不了两类页：
///   ① 已经 JIT 过的代码页、加载过的 dll 的私有脏页；
///   ② 托管堆里"还活着但暂时用不到"的那部分（例如刚关窗时整棵可视树的残留代）。
/// 这两类只有 `SetProcessWorkingSetSize(-1,-1)` 能把它们换到页面文件里 ——
/// 实测托盘态 71 MB → 20 MB 量级。代价是下次访问要缺页（NVMe 上几十毫秒）。
///
/// ⚠️ **这不是"改数字"**：被换出的是真实物理页，系统确实拿回了内存；
///    数据没有丢，仍在提交（Private Bytes）里，只是不在 RAM 里。所以
///    "任务管理器内存列变小了但提交没变"是预期现象，不是骗人。
///
/// ⚠️ 2026-12-05 补一条**实测**（托盘态 `--tray`，日志证明从未开窗）：
///    14:14 `68.7 → 1.7`、14:29 `39.6 → 5.5`、14:45 `43.0 → 6.9`、15:00 `41.1 → 10.2`，
///    每轮之后 15 分钟内工作集**必然回到 40 MB 上下**；同期私有提交始终 89–95 MB，
///    连一次 trim 的抖动都没有。也就是说：这一套在稳态下换来的不是"更省内存"，
///    而是"每 15 分钟把 35–40 MB 页写进页面文件、再读回来"，外加每轮一次
///    200 ms 左右的全进程停顿（三轮阻塞 GC + 修剪）。
///    所以：**判据应该看提交，不该看工作集**。`Run` 现在两个都量、都记日志，
///    就是为了让这件事在日志里能自己说话，而不是靠人回忆。
/// ⚠️ 只在界面关闭时做**仍然成立**：窗口开着时 trim 会让下一次重建 UI 卡一下，
///    而用户正盯着界面 —— 那是"慢"换"数字"，不值。判据由
///    <see cref="NoteUiOpen"/> / <see cref="NoteUiClosed"/> 维护，
///    **故意不接受外部传参**：否则每次调用点都要自己判断窗口状态，
///    早晚有一处判断写反。
/// ⚠️ 调用方**不要同步等**：一次 trim 含三轮阻塞 GC（几十~几百毫秒 STW），
///    采样线程上直接调会让那一拍明显拖长。一律走 <see cref="TrimAsync"/>。
/// </summary>
internal static class MemTrim
{
    private static readonly object Gate = new();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr min, IntPtr max);

    /// <summary>
    /// 兜底周期：距上次满这么久**无条件**收一次（哪怕工作集看着不高 ——
    /// 提交里那部分换出去了但页框还被钉着，用户看的是任务管理器那一列）。
    /// </summary>
    public static readonly TimeSpan IdlePeriod = TimeSpan.FromMinutes(15);

    /// <summary>
    /// 两次自动 trim 的最小间隔（防止"刚收完就爬回去"导致反复缺页）。
    /// </summary>
    public static readonly TimeSpan MinGap = TimeSpan.FromMinutes(10);

    /// <summary>
    /// 工作集到这条线以上才值得动手（2026-11-02 实测后定：**55 MB**）。
    ///
    /// 为什么不是更低：托盘态修完那几条泄漏（WMI/COM 枚举、WPF 不再进进程）
    /// 之后，**稳态就在 50~57 MB**，而且 trim 完 45 秒内必然回填到同一水平 ——
    /// 那是每秒采样真正在用的代码页/数据页，换出去马上又缺页拉回来。
    /// 阈值设在 42 会让进程每 5 分钟白换一次 50 MB 页（磁盘读 + 几十毫秒 STW），
    /// 平均下来只把数字从 53 拉到 49，不值。
    /// 真涨的情况（关了一次界面、长时间漂移）才该收 —— 关窗那一次由 UiHost 自己触发，
    /// 这里管的是"漏出来的那部分"。到 55 MB 就收，15 分钟兜底一定收一次。
    ///
    /// ⚠️ 2026-12-07：`GcWatchdog` 上线之后，托盘态提交从 ~77 MB 掉到 ~62 MB 量级，
    ///    工作集稳态预计同步落到 35~40 MB —— 也就是说这条 55 MB 的线大概率**再也碰不到**，
    ///    实际只剩"15 分钟兜底"在起作用。**故意先不改这个数**：新数字要等换装后
    ///    `tools/mem-probe.ps1` 的 A 态采样出来再定，现在就调等于凭猜（这个阈值当初
    ///    也是拿实测定的，见上面那段 11-02 的记录）。
    /// </summary>
    public const double HighMb = 55;

    private static bool _uiOpen;
    private static bool _running;
    private static long _lastTick;                 // Environment.TickCount64；0 = 从未跑过
    private static JsonObject _last = LastSkeleton();

    /// <summary>界面是否开着（由 <c>UiHost</c> 维护，本类不碰任何 WPF 类型）。</summary>
    public static bool UiOpen { get { lock (Gate) return _uiOpen; } }

    /// <summary>有没有一轮 trim 正在跑（给 <see cref="GcWatchdog"/> 互斥用）。</summary>
    public static bool Busy { get { lock (Gate) return _running; } }

    public static void NoteUiOpen() { lock (Gate) _uiOpen = true; }

    public static void NoteUiClosed() { lock (Gate) _uiOpen = false; }

    /// <summary>
    /// 现在轮到"空闲归还"了吗（采样循环每分钟问一次）。
    ///
    /// 三个条件缺一不可：界面关着、没有别的 trim 在跑、距上次够久。
    /// 为什么不在关窗时一次性做完就算：托盘常驻时每秒采样还在分配对象，
    /// 工作集会慢慢爬回来，隔一段收一次才能长期停在低位。
    ///
    /// 判据（2026-11-02）：
    ///   · 距上次满 <see cref="IdlePeriod"/>(15 分钟) ⇒ **无条件**收（兜底）；
    ///   · 否则距上次不足 <see cref="MinGap"/>(10 分钟) ⇒ 不收（防抖）；
    ///   · 否则只在工作集 ≥ <see cref="HighMb"/>(55 MB) 时收 —— 没到线就一动不动。
    /// </summary>
    public static bool IdleDue
    {
        get
        {
            // ⚠️ 先读别人的状态、再进自己的锁：两个类互相查，锁套锁会留死锁的口子。
            //    看门狗正在收的时候别插一脚 —— 两发全堆回收并发没有意义，只是白付 STW。
            if (GcWatchdog.Busy) return false;

            lock (Gate)
            {
                if (_uiOpen || _running) return false;
                if (_lastTick == 0) return true;        // 从没跑过（首轮启动预热后）

                var since = Environment.TickCount64 - _lastTick;
                if (since >= IdlePeriod.TotalMilliseconds) return true;
                if (since < MinGap.TotalMilliseconds) return false;

                // ⚠️ 用 Environment.WorkingSet（不建 Process 对象）：这个判据每分钟问一次，
                //    为读一个数去 new 一个 Process 属于自己给自己添垃圾。
                var ws = Environment.WorkingSet / 1048576.0;
                return ws >= HighMb;
            }
        }
    }

    /// <summary>最近一次 trim 的结果（`GET /api/debug/mem` 里给出）。</summary>
    public static JsonObject Last { get { lock (Gate) return (JsonObject)_last.DeepClone(); } }

    /// <summary>丢到线程池去做，调用方立刻返回。</summary>
    public static void TrimAsync(string why)
        => ThreadPool.QueueUserWorkItem(_ => Run(why));

    // UI 线程退出前栈上仍可能保留窗口。先等线程退出，再给 WPF 终结器留出清理时间。
    // 不在 STA 或采样线程上等，也不无限等待进程里其他组件的终结器。
    public static Task AfterWindowAsync(Thread owner, string why) => Task.Run(async () =>
    {
        try
        {
            if (!owner.Join(2000) || UiOpen || !MaintenanceGate.Shared.TryEnter()) return;
            try
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                await Task.Delay(500).ConfigureAwait(false);
                if (!UiOpen) RunCore(why, afterWindow: true);
            }
            finally { MaintenanceGate.Shared.Exit(); }
        }
        catch { /* 内存维护失败不影响后台服务 */ }
    });

    /// <summary>
    /// 真正干活：GC + LOH 压缩 + 归还工作集。返回 (before_mb, after_mb)；
    /// 本类或 GcWatchdog 已经有一次在跑时返回 (-1,-1) —— 并发回收没有意义，只会互相把页换进换出。
    ///
    /// ⚠️ 2026-12-05：这里**同时量提交**（`PrivateMemorySize64`）和 **GC 堆提交**
    ///    （`GC.GetGCMemoryInfo().TotalCommittedBytes`），不再只量工作集。
    ///    为什么必须这样：`SetProcessWorkingSetSize` 只把页换出去，**一个字都不改提交**。
    ///    本机实测（托盘态，--tray 从未开窗）：工作集 41.1 → 10.2 MB 的那一次，
    ///    私有提交 90.3 → 89.9 MB、GC 提交纹丝不动；15 分钟后工作集又回到 41 MB。
    ///    只记工作集等于只记"这一轮把多少页挪进了页面文件"，很容易被读成"省了 31 MB"。
    ///
    /// ⚠️ 最后一发改成 `GCCollectionMode.Aggressive`：`Forced` 只保证"现在就收"，
    ///    不保证"把空段还给 OS"；`Aggressive` 是唯一明确要求**缩小堆**的档，
    ///    也是这里唯一有可能真的把 GC 提交从 32 MB 压下去的手段（本机 32.3 MB 提交
    ///    对应 10.2 MB 活堆 ⇒ 约 22 MB 是已提交的空闲空间）。
    ///    代价是这一发更慢；所以它仍然只在"关窗 / 空闲"这两个时机跑，绝不在开窗时跑。
    ///    如果实测证明它没让 GC 提交下降，把这一行换回 `Forced` 即可，别的不用动。
    ///
    /// ⚠️ 2026-12-07 补：`GcWatchdog` 上线之后，托盘态的 GC 提交稳态从 ~17.7 MB 掉到
    ///    ~8 MB，于是**这里能省的 GC 提交也只剩 3~4 MB**（以前每轮省 15.8 MB）。
    ///    这不是退步 —— 省不出来的那 10 MB 已经不在提交里了，这正是"少搬页"的目标。
    ///    `Aggressive` 仍然保留：开过一次界面之后（WPF 可视树 + 序列化缓冲）堆是真的会长，
    ///    而关窗正是它要收的那一次，看门狗在界面开着时是**故意不动手**的。
    /// </summary>
    public static (double Before, double After) Run(string why)
    {
        if (!MaintenanceGate.Shared.TryEnter()) return (-1, -1);
        try { return RunCore(why); }
        finally { MaintenanceGate.Shared.Exit(); }
    }

    // 原先的 Run 实现：只由抢到共享门的那一路进入。
    private static (double Before, double After) RunCore(string why, bool afterWindow = false)
    {
        lock (Gate)
        {
            if (_running) return (-1, -1);
            _running = true;
        }

        var before = -1.0;
        var after = -1.0;
        var commitBefore = -1.0;
        var commitAfter = -1.0;
        var gcBefore = -1.0;
        var gcAfter = -1.0;
        var ok = false;
        var sw = Stopwatch.StartNew();
        try
        {
            before = WorkingSetMb();
            commitBefore = CommitMb();
            gcBefore = GcCommittedMb();

            // 关窗路径已在等待终结器前做过第一轮回收，这里直接压缩 LOH。
            try
            {
                if (!afterWindow)
                {
                    GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
                    GC.Collect(2, GCCollectionMode.Forced, blocking: true);
                }
                GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive,
                           blocking: true, compacting: true);
            }
            catch
            {
                // 回收失败不致命：大不了这轮堆不还给 OS。
            }

            try
            {
                // (-1,-1) = "把工作集交给系统自己去修剪"，这是 Win32 约定的写法。
                if (!afterWindow || !UiOpen)
                    ok = SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
            }
            catch
            {
                // 极端环境（受保护的进程/ACL 异常）拿不到句柄：如实记 ok=false，不假装成功。
            }

            after = WorkingSetMb();
            commitAfter = CommitMb();
            gcAfter = GcCommittedMb();
            return (before, after);
        }
        finally
        {
            sw.Stop();
            lock (Gate)
            {
                _running = false;
                _lastTick = Environment.TickCount64;
                _last = new JsonObject
                {
                    ["why"] = why,
                    ["ok"] = ok,
                    ["before_mb"] = before < 0 ? null : Math.Round(before, 1),
                    ["after_mb"] = after < 0 ? null : Math.Round(after, 1),
                    ["saved_mb"] = before < 0 || after < 0 ? null : Math.Round(before - after, 1),
                    // 提交那一组：**这才是"长期占用"**，工作集那组只是"在不在 RAM 里"。
                    ["commit_before_mb"] = commitBefore < 0 ? null : Math.Round(commitBefore, 1),
                    ["commit_after_mb"] = commitAfter < 0 ? null : Math.Round(commitAfter, 1),
                    ["commit_saved_mb"] = commitBefore < 0 || commitAfter < 0
                        ? null
                        : Math.Round(commitBefore - commitAfter, 1),
                    ["gc_before_mb"] = gcBefore < 0 ? null : Math.Round(gcBefore, 1),
                    ["gc_after_mb"] = gcAfter < 0 ? null : Math.Round(gcAfter, 1),
                    ["gc_saved_mb"] = gcBefore < 0 || gcAfter < 0
                        ? null
                        : Math.Round(gcBefore - gcAfter, 1),
                    ["ms"] = (int)sw.ElapsedMilliseconds,
                    ["at"] = DateTimeOffset.Now.ToUnixTimeSeconds(),
                    ["at_text"] = DateTime.Now.ToString("HH:mm:ss"),
                };
            }

            // 只在"真降了东西"时才写一行：托盘常驻期间日志本来就该是安静的。
            // 判据同时看工作集和提交 —— 只降工作集（提交没动）也值得记，
            // 但那一行里的 `提交 x → x` 会明明白白告诉读日志的人：这不是省内存。
            var wsSaved = after > 0 && before > after;
            var commitSaved = commitBefore > 0 && commitAfter > 0 && commitBefore > commitAfter + 0.5;
            if (wsSaved || commitSaved)
                Console.WriteLine(Loc.T($"[mem] 归还工作集（{why}）：{before:0.0} → {after:0.0} MB，")
                                  + Loc.T($"提交 {commitBefore:0.0} → {commitAfter:0.0} MB，")
                                  + Loc.T($"GC 提交 {gcBefore:0.0} → {gcAfter:0.0} MB，")
                                  + Loc.T($"耗时 {sw.ElapsedMilliseconds} ms"));
        }
    }

    /// <summary>
    /// 私有提交（Private Bytes）—— 含**已换出到页面文件**的部分。
    /// 这是"系统为这个进程承诺了多少内存"，`SetProcessWorkingSetSize` 动不了它。
    /// </summary>
    private static double CommitMb()
    {
        try
        {
            using var me = Process.GetCurrentProcess();
            me.Refresh();
            return me.PrivateMemorySize64 / 1048576.0;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// GC 堆的已提交字节（不是活堆）。和 <see cref="CommitMb"/> 的差就是运行时/原生/映射。
    /// ⚠️ `GetGCMemoryInfo()` 不会触发回收，可以在 GC 前后各读一次。
    /// </summary>
    private static double GcCommittedMb()
    {
        try
        {
            return GC.GetGCMemoryInfo().TotalCommittedBytes / 1048576.0;
        }
        catch
        {
            return -1;
        }
    }

    private static double WorkingSetMb()
    {
        try
        {
            using var me = Process.GetCurrentProcess();
            me.Refresh();
            return me.WorkingSet64 / 1048576.0;
        }
        catch
        {
            return -1;
        }
    }

    private static JsonObject LastSkeleton() => new()
    {
        ["why"] = null,
        ["ok"] = null,
        ["before_mb"] = null,
        ["after_mb"] = null,
        ["saved_mb"] = null,
        // 提交那一组：工作集那三个键说"挪走了多少页"，这三个才说"真的少了多少"。
        ["commit_before_mb"] = null,
        ["commit_after_mb"] = null,
        ["commit_saved_mb"] = null,
        ["gc_before_mb"] = null,
        ["gc_after_mb"] = null,
        ["gc_saved_mb"] = null,
        ["ms"] = null,
        ["at"] = null,
        ["at_text"] = null,
    };
}
