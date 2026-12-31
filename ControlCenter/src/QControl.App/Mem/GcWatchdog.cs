using System.Diagnostics;
using System.Runtime;
using System.Text.Json.Nodes;

namespace QControl.App.Mem;

/// <summary>
/// 「GC 提交看门狗」—— 把 GC 自己撑大的那部分**已提交**内存按需收回去（2026-12-07 加）。
///
/// <para>
/// 为什么需要它（实测，不是推理）：托盘态跑 50 分钟（pid 6152，tray 方式启动，从未开窗），
/// 私有提交 71.6 MB，其中 <b>GC 提交 17.7 MB、活堆只有 3.89 MB</b> —— 13.8 MB 是
/// "已提交但没有任何人在用"的空闲段。每 15 分钟一次的 <see cref="MemTrim"/> 能把它压到
/// 3.9 MB，然后 <b>12 分钟内又自己爬回 17.7</b>。也就是说稳态里每 15 分钟就要把
/// 十几 MB 的页搬进页面文件再读回来，而根因只是 GC 的 gen0 预算被分配速率顶大了。
/// </para>
///
/// <para>
/// runtimeconfig 的 Gen0MaxBudget 控制短命对象的分配预算。
/// 看门狗仍负责在堆积累过多空闲段时回收已提交内存。
/// </para>
///
/// <para>
/// 为什么是 `Aggressive` 而不是 `Forced`（同样是实测）：堆一旦长起来，
/// `GC.Collect(2, Forced, blocking: true)` <b>不会</b>把空闲段还给 OS
/// （harness 里 6000 拍跑完仍是 18.71 MB，一次都没降）；只有
/// `Aggressive + compacting` 才真的缩堆。而 `Optimized` 更糟：活堆只有几百 KB 时
/// GC 判定"不值得收"，调用 300 次一共花了 0.3 ms —— 等于什么都没做。
/// </para>
///
/// <para>
/// 实测成效（`_tmp/gcgen0`，6000 拍 ≈ 真机 50 分钟的分配量）：
/// 空闲段超过 4 MB 才收一发 Aggressive ⇒ 提交稳定在 <b>0.30 MB</b>（活堆 0.29），
/// 6000 拍里只收了 <b>4 次</b>、平均 1.45 ms —— 也就是"每 12 分钟花 1.5 毫秒"。
/// 换成真机的活堆（3.9 MB）后，稳态提交预计落在 8 MB 上下，而不是 18.7。
/// </para>
///
/// 前台提高空闲段阈值并延长冷却，避免长时间开窗后堆提交一直停在峰值。
///    关窗那一次由 `UiHost` 自己的 trim 负责，不在这里抢。
/// ⚠️ 与 <see cref="MemTrim"/> 的分工：那边管**工作集**（把页换出去，代价是缺页），
///    这边管**提交**（把空闲段还给 OS，一次性、不可逆）。两边都不是"改数字"。
/// </summary>
internal static class GcWatchdog
{
    /// <summary>
    /// 允许 GC 保留的"已提交但没人用"的余量。
    ///
    /// 4 MB 的由来：它要**明显大于**一次 gen0 预算（实测约 12 MB 的提交里，真正在用的
    /// 只有几 MB）之外的部分，又要小到让稳态提交落在一个像样的数上。定 2 MB 会让回收
    /// 次数翻倍（提交每涨 2 MB 就收一发），收益只有 2 MB；定 8 MB 等于把一半的病灶留下。
    /// </summary>
    public const long SlackBytes = 4L * 1024 * 1024;

    private static long _lastYoung, _afterCompact;

    private static readonly object Gate = new();

    private static bool _running;
    private static long _lastTick;          // Environment.TickCount64；0 = 从未跑过
    private static long _runs;
    private static double _savedTotal;
    private static bool _logged;            // 只打第一行：托盘常驻的日志该是安静的
    private static JsonObject _last = Skeleton();

    /// <summary>最近一次的结果（`/api/debug/mem` 里给出）。</summary>
    public static JsonObject Last { get { lock (Gate) return (JsonObject)_last.DeepClone(); } }

    public static void Check(bool checkFull, bool lean, bool idleWindow = false)
    {
        if (MemTrim.Busy || Busy) return;
        var open = MemTrim.UiOpen;
        long last;
        lock (Gate) last = _lastTick;
        var elapsed = last == 0 ? long.MaxValue : Environment.TickCount64 - last;
        if (checkFull)
        {
            var committed = GC.GetGCMemoryInfo().TotalCommittedBytes;
            var baseline = Interlocked.Read(ref _afterCompact);
            var slack = Slack();
            if ((!open && lean && HeapPolicy.CompactBackground(elapsed, committed, baseline, slack)) ||
                (idleWindow && open && HeapPolicy.CompactIdleWindow(elapsed, committed, baseline)) ||
                HeapPolicy.Compact(open, slack, elapsed, committed, baseline))
            {
                CollectAsync("空闲");
                return;
            }
        }
        if (!lean || open || elapsed < 20_000 || !YoungDue()) return;
        ThreadPool.QueueUserWorkItem(static _ =>
        {
            if (!MaintenanceGate.Shared.TryEnter()) return;
            try
            {
                if (!YoungDue()) return;
                GC.Collect(0, GCCollectionMode.Forced, blocking: true);
                Interlocked.Exchange(ref _lastYoung, Environment.TickCount64);
            }
            catch { /* 内存维护不影响后台服务 */ }
            finally { MaintenanceGate.Shared.Exit(); }
        });
    }

    // HeapSizeBytes 只在 GC 时更新。用当前估计值与上次回收后的差额，避免按时间空收。
    private static bool YoungDue() => HeapPolicy.CollectYoung(MemTrim.UiOpen,
        GC.GetTotalMemory(false) - GC.GetGCMemoryInfo().HeapSizeBytes,
        Environment.TickCount64 - Interlocked.Read(ref _lastYoung));

    /// <summary>有没有一发正在跑（给 <see cref="MemTrim"/> 互斥用）。</summary>
    public static bool Busy { get { lock (Gate) return _running; } }

    /// <summary>丢到线程池：一发 Aggressive 是阻塞全堆回收，不能在采样线程上直接跑。</summary>
    public static void CollectAsync(string why) => ThreadPool.QueueUserWorkItem(_ => Run(why));

    // HeapOptimizeResources 只归还原生堆的空闲页，不换出窗口仍在用的内存。
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool HeapSetInformation(nint heap, int informationClass,
        ref long information, nuint length);

    public static void AfterPageBuild() => ThreadPool.QueueUserWorkItem(_ =>
    {
        if (!MemTrim.UiOpen || MemTrim.Busy) return;
        if (Slack() > 2L * 1024 * 1024 || GC.GetTotalMemory(false) >= 12L * 1024 * 1024)
            Run("建页后");
        ReleaseNativePages();
    });

    private static void ReleaseNativePages()
    {
        // HEAP_OPTIMIZE_RESOURCES_INFORMATION { DWORD Version = 1, Flags = 0 }
        long info = 1;
        _ = HeapSetInformation(0, 3, ref info, sizeof(long));
    }

    /// <summary>已提交但没人用的字节数（取不到给 0 = 不动作）。</summary>
    private static long Slack()
    {
        try
        {
            var gi = GC.GetGCMemoryInfo();
            var slack = gi.TotalCommittedBytes - gi.HeapSizeBytes + gi.FragmentedBytes;
            return slack > 0 ? slack : 0;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 真干活：一发 Aggressive 全堆回收。返回 (before_mb, after_mb)；
    /// 本类或 MemTrim 已经有一发在跑时返回 (-1,-1)（并发回收没有意义）。
    /// </summary>
    public static (double Before, double After) Run(string why)
    {
        if (!MaintenanceGate.Shared.TryEnter()) return (-1, -1);
        try { return RunCore(why); }
        finally { MaintenanceGate.Shared.Exit(); }
    }

    // 原先的 Run 实现：只由抢到共享门的那一路进入。
    private static (double Before, double After) RunCore(string why)
    {
        lock (Gate)
        {
            if (_running) return (-1, -1);
            _running = true;
        }

        var before = -1.0;
        var after = -1.0;
        var heap = -1.0;
        var sw = Stopwatch.StartNew();
        var first = false;
        try
        {
            var giBefore = GC.GetGCMemoryInfo();
            before = giBefore.TotalCommittedBytes / 1048576.0;
            heap = giBefore.HeapSizeBytes / 1048576.0;

            // ⚠️ `Aggressive` 要求 `compacting: true`，否则直接抛 ArgumentException。
            //    这里**不**顺手压 LOH：本程序的 LOH 常年 0 MB（见 /api/debug/mem），
            //    压它是白花时间；MemTrim 那条路会压，因为关窗时确实可能留下大数组。
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive,
                       blocking: true, compacting: true);

            long committed = GC.GetGCMemoryInfo().TotalCommittedBytes;
            Interlocked.Exchange(ref _afterCompact, committed);
            if (!MemTrim.UiOpen) ReleaseNativePages();
            after = committed / 1048576.0;
            return (before, after);
        }
        catch
        {
            // 回收失败不致命：大不了这轮不还。如实回 (-1,-1)，不假装成功。
            return (-1, -1);
        }
        finally
        {
            sw.Stop();
            var saved = before > 0 && after > 0 ? before - after : 0;
            lock (Gate)
            {
                _running = false;
                _lastTick = Environment.TickCount64;
                _runs++;
                if (saved > 0) _savedTotal += saved;
                first = !_logged;
                _last = new JsonObject
                {
                    ["why"] = why,
                    ["before_mb"] = before < 0 ? null : Math.Round(before, 1),
                    ["after_mb"] = after < 0 ? null : Math.Round(after, 1),
                    ["saved_mb"] = before < 0 || after < 0 ? null : Math.Round(saved, 1),
                    ["heap_mb"] = heap < 0 ? null : Math.Round(heap, 2),
                    ["ms"] = (int)sw.ElapsedMilliseconds,
                    ["runs"] = _runs,
                    ["saved_total_mb"] = Math.Round(_savedTotal, 1),
                    ["at"] = DateTimeOffset.Now.ToUnixTimeSeconds(),
                    ["at_text"] = DateTime.Now.ToString("HH:mm:ss"),
                };
                if (first) _logged = true;
            }

            // 只打第一行。之后每 10 来分钟一条会把日志刷成一片 —— 稳态是不是真的低，
            // 看 `/api/debug/mem` 的 `gc_watchdog.runs / saved_total_mb` 更准。
            if (first && saved > 0.5)
                Console.WriteLine(Loc.T($"[mem] GC 提交看门狗首次生效（{why}）：")
                                  + Loc.T($"提交 {before:0.0} → {after:0.0} MB（活堆 {heap:0.00} MB），")
                                  + Loc.T($"耗时 {sw.ElapsedMilliseconds} ms；")
                                  + Loc.T("后续按堆增长和空闲空间回收，不再逐条记日志"));
        }
    }

    private static JsonObject Skeleton() => new()
    {
        ["why"] = null,
        ["before_mb"] = null,
        ["after_mb"] = null,
        ["saved_mb"] = null,
        ["heap_mb"] = null,
        ["ms"] = null,
        ["runs"] = 0,
        ["saved_total_mb"] = 0,
        ["at"] = null,
        ["at_text"] = null,
    };
}
