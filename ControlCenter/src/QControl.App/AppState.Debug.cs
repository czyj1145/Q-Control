using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.FanCurve;
using QControl.Core.History;
using QControl.App.HotKey;
using QControl.App.Mem;
using QControl.App.Osd;
using QControl.Core.Model;
using QControl.Hal.Ec;
using QControl.Hal.Nvml;
using QControl.Hal.Sys;
using QControl.Hal.Sensors;
using QControl.Hal.Wmi;

namespace QControl.App;

/// <summary>
/// AppState 分片：**诊断与调试端点**。
/// 内存与工作集报表 / `/api/debug/*`。
/// </summary>
public sealed partial class AppState
{
    /// <summary>
    /// `GET /api/debug/mem`：这个进程到底把内存花在哪（2026-10-27 加）。
    ///
    /// 为什么单独开一个口：只报 ws / priv 两个总数回答不了"还能不能再压"，
    /// 需要的恰恰是**拆账**：
    /// 托管堆多少、还有多少碎片、工作集里有多少是能换出去的闲置页。没有这几个数，
    /// 任何"还能省 X MB"的说法都是猜。
    ///
    /// 口径说明（别和任务管理器混着看）：
    ///   · `process.ws_mb`        = 总工作集（包含可共享页）
    ///   · `process.private_ws_mb`= **独占的常驻页**（真正的"这个进程占了多少 RAM"）
    ///   · `process.shared_mb`    = ws − private_ws，即与其他进程共享的文件映射页
    ///   · `process.priv_mb`      = 提交（Private Bytes），含**已换出到页面文件**的部分
    ///   · `gc.heap_mb`           = 托管堆实际存活对象；和 priv 的差就是运行时/原生/映射
    ///   · `trim`                 = 最近一次归还工作集的成效（before → after）
    ///
    /// ⚠️ 2026-12-05 补 `private_ws_mb`：只报 ws 会把"共享 dll 页"算进自己头上
    ///    （本机托盘态实测 42 MB 里约 23 MB 是共享页），而只报 priv 又分不清
    ///    "在 RAM 里"和"在页面文件里"。两列一起看才回答得了"到底占了多少"。
    /// </summary>
    public JsonObject DebugMem()
    {
        double ws = -1, priv = -1, paged = -1, virt = -1;
        int threads = 0, handles = 0;
        try
        {
            using var me = Process.GetCurrentProcess();
            me.Refresh();
            ws = Math.Round(me.WorkingSet64 / 1048576.0, 1);
            priv = Math.Round(me.PrivateMemorySize64 / 1048576.0, 1);
            paged = Math.Round(me.PagedMemorySize64 / 1048576.0, 1);
            virt = Math.Round(me.VirtualMemorySize64 / 1048576.0, 1);
            threads = me.Threads.Count;
            handles = me.HandleCount;
        }
        catch { /* 取不到就如实回 -1 */ }

        var gi = GC.GetGCMemoryInfo();
        var config = GC.GetConfigurationVariables();
        long? Setting(string key) => config.TryGetValue(key, out var value) ? Convert.ToInt64(value) : null;
        // 私有工作集单独取（Process 没有这个属性，见 PrivateWorkingSetMb 的注释）。
        var privWs = PrivateWorkingSetMb();
        // GenerationInfo 的顺序是固定的：Gen0 / Gen1 / Gen2 / LOH / POH。
        double Gen(int i) => i < gi.GenerationInfo.Length
            ? Math.Round(gi.GenerationInfo[i].SizeAfterBytes / 1048576.0, 2)
            : 0;

        int points;
        lock (_histLock) points = _history.Count;

        return new JsonObject
        {
            ["process"] = new JsonObject
            {
                ["ws_mb"] = ws,
                ["private_ws_mb"] = privWs < 0 ? null : privWs,
                ["shared_mb"] = privWs < 0 || ws < 0
                    ? null
                    : Math.Round(Math.Max(0, ws - privWs), 1),
                ["priv_mb"] = priv,
                ["paged_mb"] = paged,
                ["virtual_mb"] = virt,
                ["threads"] = threads,
                ["handles"] = handles,
                ["uptime_s"] = _startedAt == default
                    ? null
                    : (int)Math.Max(0, (DateTime.Now - _startedAt).TotalSeconds),
            },
            ["gc"] = new JsonObject
            {
                // 存活对象总字节（含各代 + LOH + POH）
                ["heap_mb"] = Math.Round(gi.HeapSizeBytes / 1048576.0, 2),
                ["committed_mb"] = Math.Round(gi.TotalCommittedBytes / 1048576.0, 2),
                ["fragmented_mb"] = Math.Round(gi.FragmentedBytes / 1048576.0, 2),
                ["pinned"] = gi.PinnedObjectsCount,
                ["gen0_mb"] = Gen(0),
                ["gen1_mb"] = Gen(1),
                ["gen2_mb"] = Gen(2),
                ["loh_mb"] = Gen(3),
                ["poh_mb"] = Gen(4),
                ["collections"] = new JsonObject
                {
                    ["gen0"] = GC.CollectionCount(0),
                    ["gen1"] = GC.CollectionCount(1),
                    ["gen2"] = GC.CollectionCount(2),
                },
                // 这三个是"档位是否真的生效"的证据（真源 runtimeconfig.template.json）
                ["server"] = System.Runtime.GCSettings.IsServerGC,
                ["gen0_max_budget_bytes"] = Setting("GCGen0MaxBudget"),
                ["conserve_memory"] = Setting("GCConserveMem"),
                ["latency"] = System.Runtime.GCSettings.LatencyMode.ToString(),
                ["total_available_mb"] = Math.Round(gi.TotalAvailableMemoryBytes / 1048576.0, 1),
                // 累计分配量（进程启动至今）。两次调用相减 ÷ 间隔秒 = 分配速率 ——
                // 这个是托管堆"提交 25 MB 但只活 3 MB"的根因量：分配越快，gen0 预算越大、
                // 段就越多。看内存别再只看存活堆，速率才是能改的那个数。
                ["allocated_mb"] = Math.Round(GC.GetTotalAllocatedBytes() / 1048576.0, 1),
                // 采样线程**一拍**的分配量（2026-12-07 加）。上面的 allocated_mb 是全进程
                // 累计，扣掉 HTTP / 日志之后才轮得到采样；这个数直接就是"这一拍新建了多少
                // 会被立刻丢掉的对象"。托盘态基线 ≈ 52 KB/拍（307 MB / 5958 拍）。
                ["alloc_bytes_last"] = SnapshotAllocBytes.Last,
                ["alloc_bytes_avg"] = SnapshotAllocBytes.Avg,
            },
            ["ui_open"] = MemTrim.UiOpen,
            ["ui_first_render_ms"] = Ui.UiProcess.LastTiming,
            ["history_points"] = points,
            // 当前采样间隔（插电 1 s / 电池 2 s）。验证降采样有没有真生效就看这一行：
            // 拔掉电源后下一拍应当变成 2000，`history` 的点数增速随之减半。
            ["sample_interval_ms"] = _onBattery ? SampleIntervalBattMs : SampleIntervalAcMs,
            ["trim"] = MemTrim.Last,
            // GC 提交看门狗（2026-12-07）：`runs` 在涨、`saved_total_mb` 在涨、
            // 而上面的 `gc.committed_mb` 停在 8 MB 上下 ⇒ 它确实在干活。
            // 反过来，`gc.committed_mb` 又爬回 18 MB 而 `runs` 不涨 ⇒ 看门狗没被叫到
            // （`ui_open` 为真，或 `_tick % 30` 那条路径没走到）。
            ["gc_watchdog"] = GcWatchdog.Last,
            // 「托盘态那 30 MB 是谁的」只看两件事就够判方向：WPF 程序集进没进进程、
            // 显卡用户态驱动进没进进程。这两个是仅有的两块"一旦加载就下不来"的大头
            // （80 MB / 178 MB 量级），其余（coreclr、WMI）是必需底噪。
            ["modules"] = ModuleFlags(),
            // 全量 / 精简分账（2026-11-02）：托盘态走精简档，这一节回答"省了多少、还剩什么"。
            // `us` 是**最近一帧**各子块的自耗时（微秒）；精简档里没跑的子块是 0。
            // `demand_in_s` = 还要多久掉回精简档（>0 说明有人在看）。
            ["snapshot"] = new JsonObject
            {
                ["mode"] = HasFullStatus ? "full" : "lean",
                ["full_ticks"] = SnapshotTickCounts.Full,
                ["lean_ticks"] = SnapshotTickCounts.Lean,
                ["demand_in_s"] = Math.Round(
                    (Interlocked.Read(ref _fullUntil) - Environment.TickCount64) / 1000.0, 1),
                ["recent_full"] = RecentTimings(_fullTimings.Read()),
                ["recent_lean"] = RecentTimings(_leanTimings.Read()),
                ["us"] = new JsonObject
                {
                    ["total"] = UsTotal,
                    ["sensors"] = UsSensors,
                    ["cpu"] = _sensors.UsCpu,
                    ["gpu"] = _sensors.UsGpu,
                    ["memory"] = _sensors.UsMem,
                    ["battery"] = _sensors.UsBatt,
                    ["network"] = _sensors.UsNet,
                    ["system"] = _sensors.UsSys,
                    ["display"] = _sensors.UsDisp,
                    ["disk"] = _sensors.UsDisk,
                    ["extras"] = _sensors.UsExtras,
                    ["ec"] = UsEc,
                    ["perf"] = UsPerf,
                },
            },
            ["ts"] = DateTimeOffset.Now.ToUnixTimeSeconds(),
            // 卡死诊断（2026-12-09 晚）：谁拿着配置锁 / EC 锁，拿了多久。
            // **不取任何锁**读出来的 —— 界面卡死时 /api/model 这类口全都挂住，
            // 这个口必须还能应答，否则等于没有现场。
            ["locks"] = LockSnapshot(),
        };
    }

    /// <summary>
    /// 当前几把关键锁的持有者（尽力读取，不取锁）。字段缺失或为 0 = 没人在持。
    /// </summary>
    private JsonObject LockSnapshot()
    {
        var (op, thread, secs) = _model.LockOwner();
        var model = new JsonObject
        {
            ["op"] = op,
            ["thread"] = thread,
            ["held_s"] = secs <= 0 ? 0 : Math.Round(secs, 1),
        };
        var ec = new JsonObject
        {
            ["thread"] = GmWmi.LockOwnerThread(),
            ["held_s"] = Math.Round(GmWmi.LockHeldSeconds(), 1),
            ["latch"] = _ec.Transport.ChannelReason,
        };
        return new JsonObject { ["model"] = model, ["ec"] = ec };
    }

    private static JsonObject RecentTimings(SamplingSummary sample) => new()
    {
        ["loop"] = Timing(sample.Loop),
        ["history_write"] = Timing(sample.History),
        ["over_budget"] = sample.OverBudget,
        ["over_budget_with_history"] = sample.OverBudgetWithHistory,
    };

    private static JsonObject Timing(TimingSummary timing) => new()
    {
        ["count"] = timing.Count,
        ["p95_ms"] = timing.Count > 0 ? Math.Round(timing.P95Ms, 2) : (double?)null,
        ["max_ms"] = timing.Count > 0 ? Math.Round(timing.MaxMs, 2) : (double?)null,
    };

    // ================================================================ 私有工作集

    /// <summary>
    /// `PROCESS_MEMORY_COUNTERS_EX2`（Win10 1809+）。比 `EX` 多两个 SIZE_T：
    /// `PrivateWorkingSetSize` / `SharedCommitUsage`，正好是"独占常驻"和"共享"那两栏。
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessMemoryCountersEx2
    {
        public uint cb;
        public uint PageFaultCount;
        public UIntPtr PeakWorkingSetSize;
        public UIntPtr WorkingSetSize;
        public UIntPtr QuotaPeakPagedPoolUsage;
        public UIntPtr QuotaPagedPoolUsage;
        public UIntPtr QuotaPeakNonPagedPoolUsage;
        public UIntPtr QuotaNonPagedPoolUsage;
        public UIntPtr PagefileUsage;
        public UIntPtr PeakPagefileUsage;
        public UIntPtr PrivateUsage;
        public UIntPtr PrivateWorkingSetSize;
        public UIntPtr SharedCommitUsage;
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessMemoryInfo(IntPtr hProcess,
                                                    ref ProcessMemoryCountersEx2 counters,
                                                    uint cb);

    [DllImport("psapi.dll", EntryPoint = "GetProcessMemoryInfo")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAgentMemoryInfo(Microsoft.Win32.SafeHandles.SafeProcessHandle process,
        ref ProcessMemoryCountersEx2 counters, uint cb);

    // 只计入本实例启动的恢复进程。持有安全句柄，避免进程退出后 PID 被复用。
    internal double BackendWorkingSetMb()
    {
        var main = PrivateWorkingSetMb();
        var agent = _fanRecoveryAgent;
        if (main <= 0 || agent is null) return main;
        try
        {
            if (agent.HasExited) return main;
            var c = new ProcessMemoryCountersEx2 { cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>() };
            if (!GetAgentMemoryInfo(agent.SafeHandle, ref c, c.cb) || c.PrivateWorkingSetSize == 0) return -1;
            return Math.Round(main + c.PrivateWorkingSetSize.ToUInt64() / 1048576.0, 1);
        }
        catch { return -1; }
    }

    /// <summary>
    /// 私有工作集（MB）—— **独占的常驻页**。取不到返回 -1，**不拿 ws 顶替**
    /// （那会把共享 dll 页算成自己的，本机实测差 23 MB）。
    ///
    /// 为什么不用性能计数器 `\Process(x)\Working Set - Private`：那要按**实例名**取，
    /// 多开（不同 `--port` 调试）时会张冠李戴；`GetProcessMemoryInfo` 拿的是本进程句柄，
    /// 不会错。
    /// ⚠️ 一次 syscall，不枚举模块、不碰页表 —— 开销可忽略。对比 <see cref="ModuleFlags"/>
    ///    那次 147 个模块的枚举：实测能把工作集顶上去十几 MB（诊断本身会污染被测量）。
    /// </summary>
    internal static double PrivateWorkingSetMb()
    {
        try
        {
            var c = new ProcessMemoryCountersEx2
            {
                cb = (uint)Marshal.SizeOf<ProcessMemoryCountersEx2>(),
            };
            if (!GetProcessMemoryInfo(GetCurrentProcess(), ref c, c.cb)) return -1;
            var bytes = c.PrivateWorkingSetSize.ToUInt64();
            // 0 = 老系统不认识 EX2（结构被截断）⇒ 如实说取不到
            return bytes == 0 ? -1 : Math.Round(bytes / 1048576.0, 1);
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// 进程里有没有加载那两块"大头"（WPF / 显卡用户态驱动），外加模块总数。
    ///
    /// 为什么不用 `ProcessModule.WorkingSetSize`：.NET 的 `ProcessModule` **没有**这个属性
    /// （只有 `ModuleMemorySize` = 映像大小，不是常驻内存，拿它排"谁占内存"是错的）。
    /// 真正的逐模块工作集要走 psapi + QueryWorkingSetEx，代价与收益不成比例；
    /// 而"该不该加载"这个决策只需要知道**加载了没有**。
    /// </summary>
    private static JsonObject? ModuleFlags()
    {
        try
        {
            using var me = Process.GetCurrentProcess();
            var count = 0;
            var wpf = false;
            var gpu = false;
            var wpfNames = new JsonArray();
            // 2026-11-30：`gpu_driver_loaded` 只给 true/false 回答不了"该不该为它改渲染路径"
            // —— 三张 UMD（D3D9 / D3D11 / OpenGL）的私有提交差一个量级，名字比布尔值有用。
            var gpuNames = new JsonArray();
            foreach (ProcessModule m in me.Modules)
            {
                count++;
                var n = m.ModuleName;
                if (n.StartsWith("Presentation", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("wpfgfx_cor3.dll", StringComparison.OrdinalIgnoreCase)
                    || n.Equals("WindowsBase.dll", StringComparison.OrdinalIgnoreCase))
                {
                    wpf = true;
                    wpfNames.Add(n);
                }
                else if (n.StartsWith("nvwgf2um", StringComparison.OrdinalIgnoreCase)
                         || n.StartsWith("nvoglv", StringComparison.OrdinalIgnoreCase)
                         || n.Equals("nvd3dumx.dll", StringComparison.OrdinalIgnoreCase))
                {
                    gpu = true;
                    gpuNames.Add(n);
                }
            }
            return new JsonObject
            {
                ["count"] = count,
                ["wpf_loaded"] = wpf,
                ["wpf_modules"] = wpfNames,     // 具体是哪几个（判"谁把它拉进来的"用）
                ["gpu_driver_loaded"] = gpu,
                ["gpu_modules"] = gpuNames,     // 同上，但针对显卡 UMD —— 三张卡的体积差一个量级
            };
        }
        catch
        {
            return null;   // 枚举不了就如实不给（极少数环境读映像头会抛）
        }
    }

    /// <summary>
    /// `POST /api/debug/mem/trim`：当场回收 + 归还工作集，回前后数字。
    ///
    /// 手动口的意义：验证"这台机器上 trim 到底值几 MB、花多少毫秒"不用改配置重启；
    /// 平时由关窗 / 空闲两个时机自动触发（<see cref="MemTrim"/>），这个端点只做诊断。
    /// ⚠️ 会阻塞这次 HTTP 几十到几百毫秒（三轮阻塞 GC，最后一发是 Aggressive），属预期 ——
    ///    它在独立连接线程上，不拖采样也不拖界面。
    /// ⚠️ 2026-12-05：返回值里**工作集和提交分开给**。只看 `saved_mb` 会得出
    ///    "省了 30 MB"的错误结论 —— 那是页被换进页面文件，提交一分没少。
    /// </summary>
    public JsonObject TrimWorkingSetNow()
    {
        var (before, after) = MemTrim.Run("手动");
        var last = MemTrim.Last;
        return new JsonObject
        {
            ["ok"] = before > 0 && after > 0,
            ["before_mb"] = before < 0 ? null : Math.Round(before, 1),
            ["after_mb"] = after < 0 ? null : Math.Round(after, 1),
            ["saved_mb"] = before < 0 || after < 0 ? null : Math.Round(before - after, 1),
            // 提交那一组：和 `saved_mb`（工作集）不是一回事。工作集降了、提交没降，
            // 就是"页被换出去"而不是"内存变少了"——2026-12-05 起这两组一起回。
            ["commit_before_mb"] = last["commit_before_mb"]?.DeepClone(),
            ["commit_after_mb"] = last["commit_after_mb"]?.DeepClone(),
            ["commit_saved_mb"] = last["commit_saved_mb"]?.DeepClone(),
            ["gc_before_mb"] = last["gc_before_mb"]?.DeepClone(),
            ["gc_after_mb"] = last["gc_after_mb"]?.DeepClone(),
            ["gc_saved_mb"] = last["gc_saved_mb"]?.DeepClone(),
            ["last"] = last,
        };
    }

    /// <summary>
    /// `GET /api/debug/acpi`：把本机 ACPI 表（DSDT / SSDT）导出到 logs 下的一个时间戳目录。
    ///
    /// 为什么要有这个口：判断一台机器**有几档显卡模式**，唯一不靠猜的证据是固件里
    /// 处理 WMI 0x0203 的那段按哪几个值分支；给别的模具补档案时，一份 DSDT 也比十轮采集
    /// 更能说清 EC 命令结构。之前只能靠第三方 dump 工具，而这类工具全是"装驱动"的路子 ——
    /// 其实 Windows 自己就把整张表放在注册表里（<c>HKLM\HARDWARE\ACPI\DSDT\...\00000000</c>），
    /// 一个驱动都不用装，普通权限就能读。
    ///
    /// ⚠️ 只读；导出的文件带机器信息（OEM 串等），**只落本机 logs，不进适配报告、不上传**。
    /// </summary>
    public JsonObject DebugAcpi()
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var dir = Path.Combine(LogDirectory, "acpi-" + stamp);
        var result = AcpiTables.Dump(dir);
        if (result["ok"]?.GetValue<bool>() == true)
            Console.WriteLine(Loc.T($"[acpi] 已导出 ACPI 表到 {dir}"));
        else
            Console.WriteLine(Loc.T("[acpi] 导出失败：") + (result["error"]?.GetValue<string>() ?? Loc.T("原因未知")));
        return result;
    }

    /// <summary>
    /// `GET /api/debug/ecram`：把 EC 的 256 字节 RAM 原样读回来（只读，走 PawnIO 的 LpcACPIEC）。
    ///
    /// 用来看 WMI 命令口拿不到的东西：DSDT 的 `ERAM` 字段表里有一批 ACPI 从不引用的字节
    /// （电池容量区、面板参数、固件私有标志）。排查「某功能固件到底支不支持」时，
    /// 这是唯一不写硬件的证据来源。
    ///
    /// ⚠️ 只读；读不到时 `ok:false` + 原因，**不回全 0 冒充数据**。
    /// 失败时另带 `verdict`（一句人话根因）、`ok_bytes` / `first_fail`（读到第几个断的）、
    /// `status` / `data`（两个端口的采样分布）—— 这几项能把"EC 忙"、"burst 没退"、
    /// "0x62/0x66 没被解码" 三件事分开，以前只有一句"读不到 EC RAM"。
    /// </summary>
    public JsonObject DebugEcRam()
    {
        // ⚠️ 这个口子**不走** GmWmi，而是 PawnIO 直连 0x62/0x66 —— 闸门管不到它，
        //    所以必须在这里单独挡：原厂在跑时直读 EC RAM 同样是"抢同一条通道"，
        //    而且失败分支里的 Probe() 还会往 0x66 写 0x83/0x84（比只读更危险）。
        //    _ecBlock 每 10 拍才刷新，补上现扫的 VendorEcAlive 堵住原厂刚启动的窗口。
        if (_ecBlock is not null || VendorEcAlive)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "原厂控制中心正在运行：EC 通信已暂停（直读 RAM 的调试口也在内）。"
                            + "退出原厂软件后再试。",
            };
        }

        // ⚠️ 另外两道闸 GmWmi 那边也管不到这里，缺一不可（2026-12-10 审查）：
        //   · 关机途中 —— `PrepareShutdown` 只落 GmWmi 的 Gate，这个口子照发不误；
        //   · 机器不可信 —— `Device.MachineTrusted` 不成立时整个程序的规矩是
        //     "一个字节都不发（读也不发）"，而这里失败分支的 Probe() 是**写端口**。
        if (_shuttingDown)
        {
            return new JsonObject { ["ok"] = false, ["error"] = ShutdownReason };
        }
        if (!_device.MachineTrusted)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "未适配机型：EC 通信已停用，直读 EC RAM 的调试口也在内。",
            };
        }

        var read = QControl.Hal.PawnIo.EcRamPort.ReadDetailed(0, 0x100);
        if (!read.Ok)
        {
            // 失败时给出"哪一环不通"的证据，而不是一句"读不到 EC RAM"：
            // 本机实测过的那种（状态口恒 0x08、OBF 永不来）以前完全看不出来。
            var diag = QControl.Hal.PawnIo.EcRamPort.Diagnose();
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = read.Error ?? "读不到 EC RAM",
                ["verdict"] = diag.Verdict,
                ["ok_bytes"] = read.OkCount,
                ["total"] = read.Total,
                ["first_fail"] = $"0x{read.FirstFailAddr:X2}",
                ["status"] = diag.StatusPattern,
                ["data"] = diag.DataPattern,
                ["access_ec"] = diag.AccessEcHeld,
                ["module_ok"] = diag.ModuleOk,
                ["probe"] = QControl.Hal.PawnIo.EcRamPort.Probe(),
            };
        }

        var bytes = read.Data!;

        var arr = new JsonArray();
        foreach (var b in bytes) arr.Add(b);

        return new JsonObject
        {
            ["ok"] = true,
            ["hex"] = Convert.ToHexString(bytes),
            ["bytes"] = arr,
        };
    }

    private static bool Truthy(JsonNode? n) => Device.Truthy(n);
}
