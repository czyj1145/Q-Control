using System.Diagnostics;
using System.Management;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Core.FanCurve;
using QControl.Core.History;
using QControl.Core.Logs;
using QControl.App.HotKey;
using QControl.App.Mem;
using QControl.App.Osd;
using QControl.Core.Model;
using QControl.Hal.Ec;
using QControl.Hal.Nvml;
using QControl.Hal.Sensors;
using QControl.Hal.Sys;
using QControl.Hal.Wmi;

namespace QControl.App;

/// <summary>
/// AppState 分片：**状态快照与历史曲线**。
/// `/api/status` 每帧拼装（BuildSnapshot）、150 点历史环形缓冲、日志占用统计都在这里。
/// </summary>
public sealed partial class AppState
{
    /// <summary>`GET /api/app/settings` 里那段"日志占用"的实数（设置页清理按钮旁边显示）。</summary>
    public JsonObject LogUsage()
    {
        var st = Logging.FileLog.DirStats();

        // 机型档案与日志是两码事（一个在 logs\、一个在 model.json 同级的 devices\），
        // 但都会被"清理"这件事牵到 —— 分开报，界面上才说得清"清的是哪一个"。
        var dir = ProfileDir;
        var prof = UserProfileStore.Scan(dir);

        // 采集包也在 logs\ 里，但**不是日志**（见 AdoptPackStore）：不单列的话
        // "占用空间"会报 0 B、清理也一个不动，用户只会看到"清不掉的东西越积越多"。
        var packs = AdoptPackStore.Scan(Logging.FileLog.DirectoryPath);

        return new JsonObject
        {
            ["ok"] = true,
            ["dir"] = Logging.FileLog.DirectoryPath,
            ["files"] = st.Files,
            ["bytes"] = st.Bytes,
            ["cc_files"] = st.CcFiles,
            ["cc_bytes"] = st.CcBytes,
            ["old_files"] = st.OldFiles,
            ["old_bytes"] = st.OldBytes,
            ["cap_files"] = st.CapFiles,
            ["cap_bytes"] = st.CapBytes,
            ["crash_files"] = st.CrashFiles,
            ["crash_bytes"] = st.CrashBytes,
            ["dump_files"] = st.DumpFiles,
            ["dump_bytes"] = st.DumpBytes,
            // 本机采集出来的机型档案（一键采集的产物），**默认不在"清理日志"范围内** ——
            // 要清必须显式带上 profiles:true（见 ClearLogs）。
            ["profile_dir"] = dir,
            ["profile_files"] = prof.Files,
            ["profile_bytes"] = prof.Bytes,
            ["profile_names"] = new JsonArray(
                prof.Names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
            // 源码仓库里的 devices\（调试实例常见）不给清：那是手改真源，删了没处找回
            ["profile_cleanable"] = !UserProfileStore.LooksLikeSourceTree(dir),
            // 采集包（logs\adopt-*.json/.txt）：同样不在"清理日志"范围内，要清带 packs:true
            ["pack_files"] = packs.Files,
            ["pack_bytes"] = packs.Bytes,
            ["pack_names"] = new JsonArray(
                packs.Names.Select(n => (JsonNode?)JsonValue.Create(n)).ToArray()),
        };
    }

    /// <summary>用户机型档案目录（= `model.json` 同级的 `devices\`，安装版即 ProgramData 那份）。</summary>
    private string ProfileDir => MachineAdopt.UserProfileDir(this);

    /// <summary>
    /// `POST /api/app/log/clear`：清理日志文件（当天日志 + 轮转旧档 + 区间导出 + 崩溃现场 + 界面转储），
    /// 可选顺带清**采集包**（logs\adopt-*）与**机型档案**（devices\*.json）。
    ///
    /// ⚠️ 删除不可逆，所以：① 只删 logs 目录里我们自己那几类文件（见 FileLog.ClearLogs /
    ///    AdoptPackStore）；② 界面必须先弹确认框，把"删几个文件、多大"摆出来再让用户点；
    ///    ③ 删不掉就如实报 failed，不假装删了。
    /// ⚠️ 当天那份**自己是删得掉的**（2026-10-29 实测修正）：writer 用
    ///    `FileShare.ReadWrite | FileShare.Delete` 打开，`File.Delete` 会成功
    ///    （文件从目录里消失、句柄继续写进没有目录项的那份）—— 所以紧接着必须
    ///    `Reopen()`，否则"清理成功、之后再没有日志文件"。真正会 failed 的是
    ///    **别的进程**把它独占打开了（杀毒/编辑器），说法别再指到自己头上。
    ///
    /// <paramref name="profiles"/> = 顺带清掉**本机采集出来的机型档案**
    /// （`devices\*.json`，见 <see cref="UserProfileStore"/>）。默认 false：
    /// 档案比日志"重"得多（删掉就没有本机的温度/转速偏移了），必须由用户在
    /// 确认框里单独勾选，不能因为"清个日志"顺手带走。
    /// ⚠️ 删档案**不会热生效** —— 当前 Device 是构造时解析好的，重启才回落内置档案。
    ///
    /// <paramref name="packs"/> = 顺带清掉**采集包**（`logs\adopt-*.json/.txt`，
    /// 见 <see cref="AdoptPackStore"/>）。默认 false，理由同上：那是要发给作者的交付物。
    /// </summary>
    public JsonObject ClearLogs(bool profiles = false, bool packs = false)
    {
        var (deleted, freed, failed) = Logging.FileLog.ClearLogs();

        // 删完必须重开：Windows 上删掉正开着的文件后，writer 还握着旧句柄，
        // 之后的日志会写进一个"没有目录项"的文件里 —— 用户看到的就是"清理后没日志了"。
        Logging.FileLog.Reopen();

        // 「最近导出」那份 capture-*.log 刚被删掉了 —— 文件没了就别再在界面上指着它
        // （那行是内存里的状态，不跟着磁盘走；不清就会显示一个不存在的文件）。
        Logging.LogCapture.ForgetMissingLast();

        var outObj = new JsonObject
        {
            ["ok"] = failed == 0,
            ["deleted"] = deleted,
            ["freed"] = freed,
            ["failed"] = failed,
        };
        if (failed > 0)
            outObj["error"] = $"{failed} 个文件没删掉（被别的程序独占着，或权限不足）；"
                              + "关掉占用它的程序后再清一次";

        // ---- 采集包（可选）----
        // 注意顺序：必须在 FileLog.ClearLogs 之后、用同一个目录再扫一遍 ——
        // 采集包和日志混在 logs\ 里，两套规则各删各的，谁也不替谁兜底。
        if (packs)
        {
            var logDir = Logging.FileLog.DirectoryPath;
            var (pkd, pkfreed, pkfailed) = AdoptPackStore.Delete(logDir);
            outObj["packs_deleted"] = pkd;
            outObj["packs_freed"] = pkfreed;
            outObj["packs_failed"] = pkfailed;
            if (pkfailed > 0)
            {
                outObj["packs_error"] = $"{pkfailed} 个采集包没删掉（被别的程序占着，或权限不足）";
                // ok 说的是「这次清理整体成没成」，不能只看日志那一类
                outObj["ok"] = false;
                outObj["error"] ??= "采集包没清干净（见 packs_error）";
            }
        }

        if (!profiles) return outObj;

        // ---- 机型档案（可选）----
        var dir = ProfileDir;
        if (UserProfileStore.LooksLikeSourceTree(dir))
        {
            // 调试实例的 model.json 常在工作区 ⇒ 档案目录指到源码里的 devices\
            // 那是手改真源，删了没处找回：拒绝，并说清为什么。
            outObj["profiles_deleted"] = 0;
            outObj["profiles_freed"] = 0;
            outObj["profiles_failed"] = 0;
            outObj["profile_dir"] = dir;
            outObj["profile_error"] =
                "机型档案目录看着是源码仓库（旁边有 QControl.slnx / .git），这里不删档案；"
                + "要清请手动删该目录下的 .json。";
            // 请求里明确要清档案却一个没动 ⇒ 整次不能报「已清理」
            outObj["ok"] = false;
            outObj["error"] ??= "机型档案没清（见 profile_error）";
            return outObj;
        }

        var (pd, pfreed, pfailed) = UserProfileStore.Delete(dir);
        outObj["profiles_deleted"] = pd;
        outObj["profiles_freed"] = pfreed;
        outObj["profiles_failed"] = pfailed;
        outObj["profile_dir"] = dir;
        if (pfailed > 0)
        {
            outObj["profile_error"] = $"{pfailed} 个机型档案没删掉（被别的程序占着，或权限不足）";
            outObj["ok"] = false;
            outObj["error"] ??= "机型档案没清干净（见 profile_error）";
        }
        if (pd > 0)
            // 内存里那份还在用，重启才回落 —— 界面要按这个提示用户
            outObj["profiles_needs_restart"] = true;
        return outObj;
    }

    /// <summary>取整数（四舍五入）；取不到给 null。</summary>
    private static int? I0(JsonNode? n) => Num(n) is { } v ? (int)Math.Round(v) : null;

    /// <summary>取一位小数。</summary>
    private static double? F1(JsonNode? n) => Num(n) is { } v ? Math.Round(v, 1) : null;

    /// <summary>
    /// `GET /api/status` 的响应体。**优先给采样线程刷出来的那一帧**；
    /// 还没开始采样（或直接从测试里调）时现算一帧，保证不会回空。
    /// </summary>
    public JsonObject CachedStatus() => _cache ?? Status();

    // ================================================================ 全量 / 精简（2026-11-02）
    //
    // 托盘常驻时"有人在看"吗？多数时候没有 —— 而全量快照里有一半的段
    // （memory / network / system / display / disk_info / hwmon / pch / vendor）
    // 只有界面才用得上。于是采样线程按需求窗口决定拼哪一档：
    //   · 界面每次刷新、`/api/status` 每次被请求、诊断端点 ⇒ `DemandFullSnapshot()`；
    //   · 窗口关着、也没人轮询 ⇒ 只拼"没有就出事"的那几段（EC / 档位 / CPU·GPU / 电池）。
    // ⚠️ 判据是**需求窗口**（5 秒），不是"窗口开着吗"：界面每 500~1000 ms 刷一次，
    //    它自己会把窗口续上；这样既不用去问 UiHost，也不会因为一次刷新抖动就掉回精简档。

    /// <summary>全量快照的需求窗口（`TickCount64` 毫秒）。0 = 从没人要过。</summary>
    private long _fullUntil;

    /// <summary>需求窗口长度。比界面刷新间隔长一个数量级，够容忍一次卡顿。</summary>
    private const int FullDemandSec = 5;

    /// <summary>
    /// 「首帧快路径」允许复用的 EC 读数年龄上限（见 <see cref="BuildSnapshot"/> 开头）。
    ///
    /// 2 秒的道理：精简档最长 2 秒一拍（电池上 <c>SampleIntervalBattMs</c>），
    /// 取 2 秒正好覆盖"上一拍刚读完 EC"这个前提；超过这个年龄就老老实实重读。
    /// ⚠️ 别放宽到 5 秒以上：那样界面首帧可能拿 5 秒前的温度当现在，属于"显示错的"。
    /// </summary>
    private static readonly TimeSpan EcFastReuseAge = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 精简档复用上一帧 APMD 的年龄上限（2026-12-08）。
    /// 档位是最典型的慢变量（分钟级），而每拍为它发一条 WMI 往返的成本却与温度一样高。
    /// 1.2 秒覆盖两拍（插电 500 ms），把 EC 往返从每拍 2 条压到平均 ~1.3 条；
    /// 超过年龄立刻重读，所以外部改档最迟 ~1.2 秒进界面/历史。
    /// ⚠️ 只用于**显示帧**：热键 / 自动切档 / 写后读回都走 EcHal 的实时路径，不受影响。
    /// </summary>
    private const int PerfReuseAgeMs = 1200;

    /// <summary>
    /// 上一次**真的从 EC 读回 APMD** 的时刻（`TickCount64` 毫秒；0 = 本进程还没读过）。
    ///
    /// ⚠️ 复用的年龄基线必须是它，不能是"上一帧的 `StartedAt`"（2026-12-14 用户报
    ///    「把界面切到后台，切性能模式灯光就停在某一档不动」的根因）：
    ///    上一帧的 `StartedAt` 每拍都在刷新，两拍间隔只要小于 <see cref="PerfReuseAgeMs"/>
    ///    就永远满足"上一拍刚读过" ⇒ 复用**无限接力**，档位再也不从 EC 刷新。
    ///    实测：界面切到后台（没人要全量帧）之后，`status.perf.mode` 钉死在最后那次
    ///    全量帧读到的档位十几秒不动（区间记录心跳一路打旧档），背光按档重放因此
    ///    一直看不到"档位变了"；一开窗立刻恢复（全量帧真读一次）。
    ///    吃这一帧的不止背光：风扇曲线的档位绑定、拔电切档的目标档位都读它。
    /// </summary>
    private long _perfReadAt;

    /// <summary>
    /// EC 读失败那一拍沿用上次读数的年龄上限（2026-11-19）。
    ///
    /// 只给界面/历史用，风扇曲线等控制路径走各自的实时读数，不受影响。
    /// 5 秒 = 插电 10 拍：足以跨过插拔电写 0x0300、睡眠唤醒这类短暂读失败窗口；
    /// EC 真挂了超过 5 秒就如实让转速/温度变 "--"，不拿旧值冒充实时值。
    /// </summary>
    private static readonly TimeSpan EcStaleMaxAge = TimeSpan.FromSeconds(5);

    private int _fullTicks, _leanTicks;

    /// <summary>
    /// 上一次读系统模式（APMD）失败的原因。同一个原因只打一行日志 ——
    /// 每秒一帧，不这样节流会把日志刷满。
    ///
    /// 为什么要留这个痕迹：读档位失败时这一帧 `perf` 是 null，界面就一直停在
    /// 「读取中…」（`UpdateModes` 只在 mode 非 null 时动文案）。2026-11-15 之前
    /// 这里是个空 `catch`，于是"系统模式半天读不到"在日志里一个字都没有 ——
    /// 真相是 `Bounds.TryToDouble` 在 int 节点上抛异常（见那边的注释）。
    /// </summary>
    private string? _perfErrLogged;

    /// <summary>「我要看全量」的信号。界面每刷一次、每个 `/api/status` 请求都调一下。</summary>
    public void DemandFullSnapshot(int seconds = FullDemandSec)
    {
        Interlocked.Exchange(ref _fullUntil, Environment.TickCount64 + seconds * 1000L);

        // 缓存还是精简档 ⇒ 说明"刚才没人看"，采样线程很可能正睡在拍与拍之间。
        // 这一下把它叫醒，首帧不用再等满一个采样间隔（见 AppState._wake）。
        // ⚠️ 只在**不是全量帧**时叫：全量帧已经在手的话，每秒一次的需求续期
        //    不能让采样线程脱拍（那等于把 1 秒一拍偷偷变成连续跑，白烧 EC 往返）。
        if (!HasFullStatus) _wake.Set();
    }

    /// <summary>这一拍该按全量还是精简拼。窗口一过就自动回到精简。</summary>
    private bool FullSnapshotDue() => Environment.TickCount64 < Interlocked.Read(ref _fullUntil);

    /// <summary>缓存帧是不是全量拼的。界面靠它决定"要不要先显示读取中"。</summary>
    public bool HasFullStatus => _frame is { Full: true };

    /// <summary>
    /// 最近一帧快照的**只读引用**（可能是精简档）+ 它是哪一档 + 有多旧。null = 采样线程还没出过帧。
    ///
    /// 2026-12-11 加，给界面首帧用：用户报「后台挂久了，点开界面数据要等很久才出现」。
    /// 根因不是窗口画得慢（构造 300~500 ms），而是**界面在等一帧全量**：
    /// `LocalApi.Status()` 见不到全量帧就回 null，整页停在「读取中…」，而全量帧要走
    /// 展示段（hwmon / 磁盘 IOCTL / WMI 内存·网络·显示 / device / env）—— 那些段在
    /// 托盘常驻时**一拍都没跑过**，页早被 `MemTrim` 换出去了（实测关窗后工作集 185 → 1.9 MB），
    /// 首帧得把它们逐页缺页拉回来，再叠上两发 EC 的 0.45 s 节流，秒级很常见。
    /// 而缓存里那份精简帧（`ec` / `cpu` / `gpu` / `battery` / `perf`）本来就是热的 ——
    /// 总览页与顶栏要的全在里面。所以让它先上屏，展示段随全量帧补。
    ///
    /// ⚠️ 只暴露**引用**，调用方不许改它（采样线程下一次发布前它就是那一帧的正文）。
    /// ⚠️ `AgeMs` 必须给：帧旧到没意义时（采样线程卡住）宁可继续显示「读取中…」，
    ///    也不能把十分钟前的温度当现在画上去 —— 那正是本项目最忌讳的"界面在骗人"。
    /// </summary>
    internal (JsonObject Node, bool Full, bool Failed, long AgeMs)? CachedFrame
    {
        get
        {
            if (_frame is not { } f) return null;
            return (f.Node, f.Full, f.Failed, Environment.TickCount64 - f.StartedAt);
        }
    }

    /// <summary>采样线程统计：全量 / 精简各走了多少拍（诊断用）。</summary>
    public (int Full, int Lean) SnapshotTickCounts => (_fullTicks, _leanTicks);

    /// <summary>现算出来的那一帧全量，给同一秒内并发的调用方共用（见 <see cref="CachedFullStatus"/>）。</summary>
    private readonly object _demandLock = new();
    private JsonObject? _demandFrame;
    private long _demandAt;

    /// <summary>
    /// 给"必须拿到全量"的调用方（HTTP `/api/status`、诊断、报表）：
    /// 缓存是精简档就**现算一帧全量**，并顺手把需求窗口续上。
    ///
    /// 为什么不直接把精简帧发出去：那会让外部脚本看到"少了一半键"的响应 ——
    /// 与"取不到就整键不出现"的约定撞车，看起来像字段丢了。
    /// </summary>
    public JsonObject CachedFullStatus()
    {
        if (_frame is { Full: true } f) return f.Node;
        DemandFullSnapshot();

        lock (_demandLock)
        {
            // 缓存里没有全量帧 ⇒ 就在这次调用里现算一帧（展示段冷页时是秒级）。
            // 并发的 `/api/status` 各自排着队现算一遍，32 个名额能把后端拖住几十秒；
            // 同一秒内的后来者直接复用刚算出的这一帧 —— 它比平时那份缓存帧还新。
            // ⚠️ 共用即"只读"：调用方不许改这棵树（与 <see cref="CachedFrame"/> 同一条规矩）。
            if (_demandFrame is { } d && Environment.TickCount64 - _demandAt < 1000) return d;
            var snap = Status();
            _demandFrame = snap;
            _demandAt = Environment.TickCount64;
            return snap;
        }
    }

    /// <summary>
    /// /api/status 的响应字节：同一帧被多个轮询方拉取时只序列化一次（见 <see cref="Http.SerialCache"/>）。
    /// </summary>
    internal byte[] StatusBytes(JsonSerializerOptions options)
        => _statusBytesCache.ForFrame(CachedFullStatus(), options);

    private readonly Http.SerialCache _statusBytesCache = new();


    /// <summary>
    /// 采样线程是否已经产出了第一帧快照。
    ///
    /// 给界面用：<see cref="CachedStatus"/> 在缓存还空着时会**当场现算**（读 EC，含 0.45s 节流），
    /// 那是后台采样线程该干的活；在 UI 线程上被调一次，窗口就卡一下。
    /// WPF 那边先看这个标志，没有就显示"读取中…"，等下一拍。
    /// </summary>
    public bool HasCachedStatus => _cache is not null;

    private double? AppendHistory(JsonObject snap)
    {
        var ec = snap["ec"] as JsonObject;
        var gpu = snap["gpu"] as JsonObject;
        var cpu = snap["cpu"] as JsonObject;

        // gpu 段不可用（available 为假）⇒ 温度/功耗记 null，
        // 曲线自动断开。**不能**把残值当有效值画出去。
        var gpuOk = gpu?["available"]?.GetValue<bool>() ?? false;

        static double? Usage(JsonNode? node) => Num(node) is >= 0 and <= 100 and double n ? n : null;
        var pt = new HistPoint(
            T: (snap["ts"]?.GetValue<double>()) ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            CpuT: Num(ec?["cpu_temp"]),
            GpuT: gpuOk ? Num(gpu!["temp"]) : null,
            CpuP: Num(cpu?["power"]),
            GpuP: gpuOk ? Num(gpu!["power"]) : null,
            Fan: Num(ec?["fan1_rpm"]),
            Fan2: Num(ec?["fan2_rpm"]),
            CpuUsage: Usage(cpu?["usage"]),
            GpuUsage: gpuOk ? Usage(gpu!["usage"]) : null);

        lock (_histLock)
        {
            _history.Add(pt);

            // 按**时间**裁，不是按点数 —— 卡片写「最近 N 秒」，缓冲区就必须真的是 N 秒。
            // 用最新点的时间戳当基准（而不是 DateTime.Now）：墙钟被回拨时阈值跟着走，
            // 不会把整段历史误判成"过期"。
            // 时间窗每次现读配置（总览可选 60 或 150 秒）：
            // 调大后从此刻起逐步填满新范围，调小则下一拍立刻裁掉超出部分。
            var windowSec = HistoryWindowSec;
            var cut = _history[^1].T - windowSec;
            var drop = 0;
            while (drop < _history.Count - 1 && _history[drop].T < cut) drop++;
            if (drop > 0) _history.RemoveRange(0, drop);

            // 安全阀：时间裁剪失效（墙钟被往回调、T 不再单调）时兜底，别让缓冲无限长。
            if (_history.Count > HistoryWindow.MaxPoints)
                _history.RemoveRange(0, _history.Count - HistoryWindow.MaxPoints);
            Interlocked.Increment(ref _histVersion);
        }

        // 落盘（内部按 5 秒节流，见 HistoryStore）。内存里只留当前时间窗的点给曲线，
        // 长期数据在 history\hist-*.csv 里 —— 两者互不影响。
        // ⚠️ 任何异常都不许影响采样：历史是附加物，不是采样的前提。
        try
        {
            var start = Stopwatch.GetTimestamp();
            if (HistoryStore.Append(new HistorySample(pt.T, pt.CpuT, pt.GpuT, pt.CpuP, pt.GpuP, pt.Fan, pt.Fan2,
                pt.CpuUsage, pt.GpuUsage)))
                return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        catch
        {
            // 写历史失败已经由 HistoryStore 记过一次原因，这里不再刷屏
        }
        return null;
    }

    /// <summary>
    /// 取数值节点，取不到给 null。⚠️ 不能用 TryGetValue&lt;double&gt;（不跨数值类型）。
    /// 实现走 <see cref="JsonNumbers.Of"/>：按装箱类型逐个试取值，**不分配字符串**。
    /// 这条路每拍要读十来个数、`/api/history` 一次要读 300 点 × 6 个数，
    /// 旧的 `ToJsonString()` 写法等于每次都白分配一个小字符串。
    /// </summary>
    private static double? Num(JsonNode? n) => JsonNumbers.Of(n);

    // ================================================================ 快照

    /// <summary>`/api/status` 的响应体。默认**全量**（自检、诊断、脚本都按全量对账）。</summary>
    public JsonObject Status() => Status(true);

    /// <summary>
    /// 拼一帧。<paramref name="full"/> = false 时只拼"没人看也必须准"的部分（见 <see cref="FullSnapshotDue"/>）。
    ///
    /// ⚠️ 精简档**不做**的事，以及为什么：
    ///   · `hwmon`（电池功率 / 虚拟内存）—— 只有界面会看；
    ///   · `device` / `env` / `reboot` / `vendor` / `pch`
    ///     —— 全是界面与诊断用的展示字段（`vendor` 还要枚举进程）；
    ///   · 磁盘档案（每帧 IOCTL 探盘 + SMART）—— 插拔检测失败最多"晚一秒到界面"。
    /// ⚠️ 精简档**必须**保留：`ec`（历史/熄灯/档位）、`perf`（拔电切档）、
    ///    `cpu` / `gpu` / `battery`（历史曲线与拔电判定）、`fan_hw_max` + `ApplyHwMax`（安全件）。
    /// </summary>
    public JsonObject Status(bool full) => Status(full, null);

    /// <summary>
    /// <paramref name="coreReady"/> 在 EC 与 cpu/gpu 到位、但还没拼界面展示段之前调用：
    /// 采样线程借此先记历史点，哪怕后面的磁盘 / WMI 段很慢也不会让曲线缺一段。
    /// </summary>
    public JsonObject Status(bool full, Action<JsonObject>? coreReady)
    {
        // EC 是跨进程共享的单槽缓冲区，本进程内也不能两个线程同时读 —— 采样线程
        // 与"手工调一次 Status"会互相顶掉命令。GmWmi 内部虽也串行化，但 _tick
        // 的轮转与慢变量的取值必须和整帧一致，所以在整帧这一层再加一道锁。
        lock (_sampleLock) return BuildSnapshot(full, coreReady);
    }

    private JsonObject BuildSnapshot(bool full, Action<JsonObject>? coreReady)
    {
        _tick++;
        var dev = Current;
        var tStart = Stopwatch.GetTimestamp();

        // ---- 首帧快路径：打开界面时不为"同一份 EC 数据"再读一遍 ----
        // 需求到达之前的那一拍是精简档，它刚读过 EC（≤2 秒，见 EcFastReuseAge）；
        // 而这一拍多出来的段（hwmon / pch / vendor / device / env…）
        // 全是"只有界面看得见"的东西，跟 EC 读数没有关系。再读一遍 EC 要付
        // 两发 0.45 秒的人为节流 ≈ 0.9 秒，而这 0.9 秒**全额**落在
        // 「点开窗口 → 首帧出数」这条路径上（实测出数 1.4 秒就是这么来的）。
        // 所以：上一帧是精简档 + EC 缓存还新鲜 ⇒ 复用那份 EC 读数与档位，只补显示段。
        // ⚠️ 只影响**这一帧**：下一拍（≤1 秒后）照常实时读 EC，复用的数据最多老 2 秒。
        // ⚠️ 控制路径（风扇曲线 / 拔电切档 / 熄灯）走的是各自读到的实时 EC，不经这里。
        var prev = _frame;
        var fastFirst = full && prev is { Full: false }
                         && _ec.CachedSample(EcFastReuseAge) is not null;
        // 精简档档位复用：只省 EC 往返，控制路径（热键/自动切档/写后读回）不碰这里。
        // ⚠️ 年龄从 `_perfReadAt`（上次真读 APMD）算，**不是**上一帧的 `StartedAt`：
        //    后者每拍刷新，两拍间隔小于 1.2 秒时复用会无限接力、档位再不刷新
        //    （见 `_perfReadAt` 的注释）。
        var perfReuse = !full && prev is { Full: false, Failed: false }
                        && Environment.TickCount64 - Volatile.Read(ref _perfReadAt) < PerfReuseAgeMs;

        // 先只读核心三段。展示段（磁盘 / WMI / 显示）放在 EC 与历史采样之后补，
        // 烤机时那几段能拖到秒级，不能让它们挡住 EC 往返与曲线采样。
        var snap = _sensors.Read(false);     // cpu / gpu / battery，见 StatusSnapshot.ReadCore
        var tSensors = Stopwatch.GetTimestamp();

        ApplyPowerSource(snap);

        AddCpuAndGpuExtras(snap);

        ReadEcSection(snap, fastFirst);

        // 转速环满量程：EC 没有"最大转速"这个字段（tach 只报当前转速，固件表运行时读不到），
        // 所以刻度只能来自观察 —— 把这一拍三路转速喂给备忘，峰值刷新时才落盘。
        // 一次都没超过 5500 就按 5000 画；改装了更大风扇的机器会自动跟上（不主动拉满标定）。
        // ⚠️ 第三路必须喂：三风扇机型的 SYS 圈与另两个共用刻度，漏掉它就会顶格画假满转。
        if (snap["ec"] is JsonObject ecRpm)
            _rpmScale?.Observe(_fanMemoKey, I0(ecRpm["fan1_rpm"]), I0(ecRpm["fan2_rpm"]),
                               I0(ecRpm["fan3_rpm"]));
        snap["fan_rpm_scale"] = FanRpmScale;

        // ---- EC RAM 扩展读数（散热器温度 / 风扇实际占空，档案 `ec.ecram_read` 声明偏移才读）----
        // ⚠️ 与 FillEcFromNative 一样必须在**历史采样之前**：这些键跟着 ec 段进曲线与
        //    /api/status，读不到整键缺席，界面按缺席隐藏（见 AppState.EcRam 的通道纪律）。
        ReadEcramExtensions();
        if (snap["ec"] is JsonObject ecExt) MergeEcram(ecExt);

        // ---- EC 读不到的温度：原生通道兜底（2026-11-02 起）----
        // 未标定 layout 的机型（其他广达模具）EC 只回原始字节 ⇒ 这里把 CPU 温度（DTS）
        // 与显卡温度（NVML）补上，界面与历史曲线才有东西画。
        // ⚠️ 必须在**历史采样之前**（AppendHistory 读的就是这一帧的 ec），
        //    也必须在 EC 之后（原生有值时这个函数一个字节都不动）。
        // ⚠️ 只补快照，不补 `EcHal.CachedStatus()` —— 风扇曲线的温度来源保持"只认 EC"。
        FillEcFromNative(snap);

        // 历史点在这一刻记：EC / cpu / gpu 都已到位，后面慢速展示段再怎么拖都不会
        // 让这一拍从曲线上消失（CPU 满载时那些段能把整拍拖到几秒）。
        coreReady?.Invoke(snap);

        var tEc = Stopwatch.GetTimestamp();

        ReadPerfSection(snap, prev, fastFirst, perfReuse);
        var tPerf = Stopwatch.GetTimestamp();

        // ---- 背光按档重放的现状（界面据此知道"键盘上现在实际是哪一档的配色"）----
        // 重放是后台线程干的，完成时间不确定 ⇒ 不给界面猜，直接把后端结论推过去。
        snap["bl_follow"] = BacklightFollowState();

        // ---- FN+1 飓风镜像（WMI2Event 监听；还没收到过事件时是 null）----
        snap["fan_hw_max"] = _hotkey.FanHwMax;
        // ---- 「最大转速」在未开自定义风扇时的临时满转态（见 EcHal.SetOemFanMax）----
        // 界面靠它决定按钮写「最大转速」还是「恢复自动」。EC 读不回 UFA，
        // 真源只能是进程内这一步状态；重启/睡眠唤醒后 EC 自己回原生，标志归零也正好对得上。
        snap["fan_oem_max"] = _ec.OemFanMax;
        // ⚠️ 让位标志必须**每帧重新对齐**，不能只在 FN+1 事件回调里设一次
        //    （早先实现 2026-10-17 踩过）：`Stop()` / 故障自停会把 YieldHw 清成 false，
        //    而镜像还停在 true ⇒ 曲线恢复运行后会重新每秒写 UFA，把固件的 max 压掉。
        //    开机自动接管 + 30 秒自愈让这条路径变得更容易走到，所以这里是必须的。
        // ⚠️ 传 nullable 镜像本身，不要 `== true`：没收到过事件时镜像是 null，
        //    转换会把它当成 false ⇒ 采样线程反复清掉 YieldHw，FN+1 进 max 后
        //    Step 下一轮不再钉 100、按温度写回 59% ⇒「max 升到一半就不升了」。
        //    null 在 ApplyHwMax 里是"没消息，什么都别做"。
        // ⚠️ 采集/观察期间**不调**：热键回调只记镜像、不动硬件（见 HotkeyService），
        //    这一帧若照调等于绕过了那道保护，下一拍照样交回 EC / 写 UFA，把扫速与
        //    负载转速样本带偏。采集结束后下一帧会拿最新镜像重放，按回自动也不会
        //    被旧镜像钉在满转。
        if (AdoptStep <= 0 && !Observing)
        {
            try { _fan.ApplyHwMax(_hotkey.FanHwMax); } catch { /* 采样线程不许抛 */ }
        }

        ReadGfxMode(snap);

        // ---- PCH：变化很慢，但 PawnIO 能每拍现读（几微秒）----
        // 唯一来源是 PawnIO 的 IntelPCHThermal（PWRM 窗口）。
        // 不可用（没装驱动 / 非 Intel）时 `pch` 为 null，冷却页整行隐藏。
        if (full)
        {
            if (Pawn()?.PchTempC() is { } pt) _pch = pt;
            snap["pch"] = _pch;
        }

        // ---- 原厂软件扫描：**与全量/精简无关** ----
        // ⚠️ 2026-12-06：这段原来只在 `if (full)` 里，于是"窗口关着、没人轮询"的精简档
        //    永远不重算闸门 —— 而那正是最危险的时候：风扇曲线还在每秒写 EC，
        //    用户中途打开原厂控制中心，我们却要等到有人开窗才发现冲突。
        //    进程扫描约 10 ms、10 拍一次（≈5 s），精简档也承担得起。
        //    原厂是否在跑仍然是"只有界面看得见"的展示字段，`snap["vendor"]` 留在 full 里。
        //
        //    ⚠️ 采集/观察期间改成**每拍**扫（2026-12-08）：标定段会主动收发 EC 命令，
        //       用户（或登录自启）中途把原厂拉起来时，等 5~10 秒才发现就有几发命令踩进去 ——
        //       而这正是"两边同时 Put、EC 卡在半条命令上"的入口。采集本来就是前台可见的动作，
        //       每拍多花 ~10 ms 枚举进程完全值得。（观察段只用 PeekBuffer，不受影响。）
        if (_vendor is null || _tick % 10 == 5 || AdoptStep > 0 || Observing)
        {
            _vendor = VendorRunning();
            // 同一次扫描顺带重算 EC 闸门（原厂碰 EC 的那几只一在跑，我们一条命令都不发）
            RefreshEcContention(_vendor);
        }

        AddFullSections(snap, dev, full);

        // ⚠️ 报的是**最终写许可**（机型 ∧ 用户总闸），不是进程内部那道 `_writesEnabled`
        //    （生产路径恒 true）。同名键在 `/api/app/settings` 与 `/api/app/about` 里
        //    一直是 `WritesAllowed`；这里以前给的是内部值，于是用户关掉 EC 总闸后
        //    区间记录的心跳仍写「EC写:开」（2026-11-26 审查）。
        snap["ec_writes"] = dev.WritesAllowed;
        snap["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

        // 拆账（微秒）：`/api/debug/mem` 只用来回答"这一拍花在哪"，不参与任何判断。
        UsSensors = Us(tStart, tSensors);
        UsEc = Us(tSensors, tEc);
        UsPerf = Us(tEc, tPerf);
        UsTotal = Us(tStart, Stopwatch.GetTimestamp());

        return snap;
    }

    private void ApplyPowerSource(JsonObject snap)
    {
        // ---- 供电形态 → 下一拍睡多久（见 AppState.SampleIntervalAcMs）----
        // 取不到就**保持上一拍的值**：没有电池的机器（台式机 / 虚拟机）`battery.present`
        // 为 false，那种机器一直按插电的 1 秒跑，不会莫名其妙掉成 2 秒。
        // ⚠️ 而且只认**确认过**的读数（2026-11-17）：本机偶发把 ACLineStatus 报成 0 一秒多，
        //    照单全收会让采样节奏跟着 500 → 2000 → 500 抖一下（日志里还会多两行
        //    「电池供电 / 已接电源」，看着像用户真的拔插过）。去抖的判据与
        //    `WatchPowerSource` 里那道确认门同源，见 `PowerFlipConfirmMs`。
        if (snap["battery"] is JsonObject batt
            && batt["plugged"] is JsonValue pv
            && pv.TryGetValue<bool>(out var plugged)
            && PowerReadingSettled(plugged))
            _onBattery = !plugged;

    }

    private void AddCpuAndGpuExtras(JsonObject snap)
    {
        // ---- CPU 功耗 / 电压 ----
        // 功耗：PawnIO 直读 RAPL 能量计数（0x611）**优先** —— 与 PDH 那条同源，
        //       但每拍现读、不受 PDH 采样窗口影响。它第一拍只建基线（返回 null），
        //       那几帧正好由 PDH 的旧路顶上。
        // 电压：Windows 没有这个接口、EC 也没有这个字段 —— PawnIO 读 0x198 的 VID。
        //       两条通道都没有时，这个键**整个不出现**（界面隐藏），绝不给 0。
        if (snap["cpu"] is JsonObject cpu)
        {
            var pawn = Pawn();
            if (pawn?.PkgPowerW() is { } pw) cpu["power"] = pw;
            if (pawn?.CpuVoltageV() is { } cv) cpu["voltage"] = cv;
    }

    // ---- GPU 热点 / 显存温度（只读）----
    // NVML / nvidia-smi 对 GeForce 只有核心温度，没有热点与显存结温。
    //   · 50 系（GB20x）：官方 PawnIO Nvidia.bin 按芯片白名单读 BAR0 + 0xAD0A90
    //     的 6 路热区寄存器（channel 0 = 热点）与 BAR0 + 0x900000 的显存传感器；
    //   · 50 系之前（Pascal/Turing/Ampere/Ada）：PawnIO 的热区白名单不放行，
    //     改走驱动自带 nvapi64.dll 的私有热通道 0x65FE3AAD（槽位 9 = 热点）；
    //     50 系的同一通道已被锁定为 0xFF00，所以两条路互不重叠。
    // 读不到就整键不出现（界面隐藏），绝不给 0 或上次的值顶替。
    if (snap["gpu"] is JsonObject gpu
        && gpu["available"] is JsonValue av && av.TryGetValue<bool>(out var gpuOk) && gpuOk)
    {
        try
        {
            if (GpuHotspot().Value is { } hs) gpu["hotspot"] = hs;
            if (GpuThermal()?.MemTempC() is { } mt) gpu["mem_temp"] = mt;
        }
        catch { /* 单路读失败只让这两个键缺席，不影响这一帧其它段 */ }
    }

    }

    private void ReadEcSection(JsonObject snap, bool fastFirst)
    {
        // ---- EC ----
        // ⚠️ 「在线吗」不再每帧问一次 `Available()`（2026-11-02）：那一问本身是一次
        //    完整的 WMI 枚举，而 EC 在不在**开机后就不会变**。判据改成：
        //      · 读成功 ⇒ 在线（每次真读都比探测准，这就是主判据）；
        //      · 读失败 ⇒ 才回头探一次，并置 false；
        //      · 每 60 拍兜底探一次，覆盖"一直没读过、实例被拔掉"的死角。
        if (_ecAvailable is null || _tick % 60 == 1)
        {
            var (probe, _) = _ec.Transport.Available();
            _ecAvailable = probe;
    }
    // 首帧快路径（见方法开头）：上一拍刚读到的 EC 原始字节，直接拿来用。
    if (fastFirst && _ec.CachedStatus(EcFastReuseAge) is { } cachedEc)
    {
        snap["ec"] = cachedEc;
        _ecAvailable = true;
    }
    else
    {
        try
        {
            snap["ec"] = _ec.ReadStatus();
            _ecAvailable = true;
        }
        catch (Exception e)
        {
            // ⚠️ 不能把 ec 段整个换成 error 帧就完事（2026-11-19 用户报"风扇圈突然变 0"）：
            // fan*_rpm 字段一消失，UI 的 SetRpm(null) 立刻把转速环归零、数字变 "--"，
            // 下一拍读到真值又扫回来。gfx / pch / perf 读失败都沿用上次值，这里对齐。
            // 用 CachedStatus(5s) 而不是上一帧快照：EC 真挂了不会一直显示旧温度。
            var ec = new JsonObject { ["error"] = e.Message };
            // ⚠️ 让给原厂时**不回填**：那 5 秒的窗口里界面上会继续显示"最后读到的转速"，
            //    而实际上我们一条命令都没发 —— 那就是在拿旧值冒充实时值。
            //    让位是明确的、可见的状态（胶囊 + 说明行），不是"抖动"，不需要糊一下。
            EcStaleFallback.Merge(ec, _ecBlock is not null ? null : _ec.CachedStatus(EcStaleMaxAge));
            snap["ec"] = ec;
            // ⚠️ 断路器断开时**不再**探 Available()：那本身是一次完整的 WMI 枚举，
            //    每秒探一次等于把"停手"又还回去了一半。断开期间按"不可用"报，
            //    恢复与否由断路器自己的探针决定（探针一通，下一拍就读到了）。
            if (_ec.Transport.Breaker.IsOpen)
            {
                _ecAvailable = false;
            }
            else
            {
                var (probe, _) = _ec.Transport.Available();
                _ecAvailable = probe;
            }
        }
    }
    // EC 链路状态（断路器）跟着 ec 段走：界面靠它说"EC 无响应，已暂停写入"。
    // 放在两条路径之外，成功帧与失败帧都带 —— 少了它界面就会把"暂停"显示成"正常"。
    if (snap["ec"] is JsonObject ecNode) AttachEcLink(ecNode);
    snap["ec_available"] = _ecAvailable ?? false;

    }

    private void ReadPerfSection(JsonObject snap, SnapshotFrame? prev, bool fastFirst, bool perfReuse)
    {
        // ---- 性能模式（读组 0x0300，无副作用）----
        // 首帧快路径**也省掉这一发**：上一拍刚读过（≤2 秒），再读就是纯等待。
        // 精简档同样复用最近 ≤1.2 秒的 APMD（PerfReuseAgeMs）：档位是分钟级慢变量，
        // 而每发一条 WMI 往返的托管分配与温度一样贵。Fn+F5 / 自动切档是自己写后读回的，
        // 不等这条显示路径；外部软件改档最迟 1.2 秒进界面与历史。
        if ((fastFirst || perfReuse) && Num(prev!.Node["perf"]?["apmd"]) is { } prevApmd)
        {
            var (prevKey, _) = _ec.PerfModeKey((uint)Math.Round(prevApmd));
            snap["perf"] = new JsonObject { ["mode"] = prevKey, ["apmd"] = (uint)Math.Round(prevApmd) };
            if (prevKey is not null) _fan.ObservePerfMode(prevKey);
            // 背光跟着模式走：与风扇曲线同一个观测点（外部改档 / Fn 键也生效）
            if (prevKey is not null) ObserveBacklightMode(prevKey, CurrentBacklightLevel(snap));
            // CPU 配置跟随模式：同一观测点，档位变化才动手（首拍只记基线，见 ObserveCpuMode）
            if (prevKey is not null) ObserveCpuMode(prevKey);
    }
    else
    {
        try
        {
            var apmd = _ec.ReadPerfApmd();
            // 真读成功才续复用窗口（见 `_perfReadAt`）
            Interlocked.Exchange(ref _perfReadAt, Environment.TickCount64);
            var (key, value) = _ec.PerfModeKey(apmd);
            snap["perf"] = new JsonObject { ["mode"] = key, ["apmd"] = value };
            // 曲线绑模式：每秒把 EC 真值喂给引擎（原厂控制中心 / Fn 键改模式也生效）。
            // 放在这里而不是采样线程里，是因为这一帧已经读到了 APMD，没必要再读一次。
            _fan.ObservePerfMode(key);
            // 同上：背光的档位联动也只认 EC 真值（原厂软件 / Fn 键改的档一样算）
            ObserveBacklightMode(key, CurrentBacklightLevel(snap));
            // CPU 配置跟随模式：同一个真值源
            ObserveCpuMode(key);
            _perfErrLogged = null;          // 读回来了 ⇒ 下次失败照常报一行
        }
        catch (Exception e)
        {
            // ⚠️ 退出流程 Stop() 会 Interrupt 采样线程：正在 WMI 等 APMD 时被中断
            //    是正常退出（2026-11-19 实证：00:07:41 那条 ERR 出现在 00:07:42 quit 之前），
            //    记成 ERR 会让人误以为系统模式读不到、界面卡在「读取中…」。
            if (e is ThreadInterruptedException)
            {
                snap["perf"] = null;
            }
            else
            {
                // ⚠️ 不许静默（见 _perfErrLogged 的注释）：这一帧 perf 是 null，
                //    界面就停在「读取中…」，而空 catch 会让这个状态在日志里毫无痕迹。
                var why = e.GetType().Name + ": " + e.Message;
                if (why != _perfErrLogged)
                {
                    _perfErrLogged = why;
                    Console.Error.WriteLine(
                        Loc.T("[perf] 读系统模式失败（这一帧 perf 为空，界面会停在「读取中…」）：") + why);
                }
                snap["perf"] = null;
            }
        }
    }
    }

    private void ReadGfxMode(JsonObject snap)
    {
        // ---- 显卡模式：多一次 EC 往返，降频到每 10 轮读一次 ----
        if (_gfxMode is null || _tick % 10 == 1)
        {
            try { _gfxMode = (int)_ec.ReadGfxMode()["gfx_mode"]!.GetValue<uint>(); }
            catch { /* 读不到就沿用上次，与早先实现一致 */ }
    }
    snap["gfx_mode"] = _gfxMode;

    }

    private void AddFullSections(JsonObject snap, Device dev, bool full)
    {
        // ---- 只给界面/诊断看的几段：精简档一个都不拼 ----
        if (full)
        {
            // 展示段排在最后：它们的速度与 EC 通道、历史采样无关，慢时也不该挡前面那些。
            //
            // ⚠️ **逐段隔离**（2026-12-13 用户报「睡一夜起来整页停在读取中…、点什么都没反应」）：
            //    这一段里全是 WMI / PDH / 磁盘 IOCTL / 驱动查询 —— 长时间待机、显卡进 D3、
            //    驱动重新枚举之后，其中某一段可能一直抛。以前一处抛就把**整拍**作废，
            //    而界面拿快照的规矩是「必须是全量帧」⇒ 全量帧永远出不来 ⇒ 整页永远没有数据：
            //    数字停在「读取中…」、按钮都是初始态、点下去什么都不发生，只有重启进程能恢复，
            //    而且日志里一个字都没有。现在一段坏只让它自己缺席（界面按"这一段读不到"处理），
            //    EC 读数、历史采样、其它段全部照常，并由 TrySeg 留一行带原因的证据。
            TrySeg("hwmon", () => snap["hwmon"] = Hwmon(snap));
            TrySeg("extras", () => _sensors.ReadFullExtras(snap));

            // 计划中的重启：有就报剩余秒数，没有就如实报 planned=false
            TrySeg("reboot", () => snap["reboot"] = RebootState());

            snap["vendor"] = _vendor?.DeepClone();

            TrySeg("device", () =>
            {
                snap["device"] = dev.Summary();
                // 显卡模式备忘（`state\gfx-modes.json`，见 GfxModeMemo）：accepted/rejected 是兼容字段，
                // 目前没有运行时写入方（0x0203 回读是上次开机的 SAPD，不能当证据）；
                // acknowledged 才是未适配机型勾选门的依据。
                // ⚠️ 三个键**恒存在**（空数组也发）：契约往返靠它们对齐，别按需省略。
                if (snap["device"] is JsonObject devObj)
                {
                    // 本会话实测固件拒绝 0x0205：能力表按"不支持"下发，散热页才不会继续摆
                    // 一颗点了必被拒的开关，也避免自愈/界面反复尝试。重启后重新判定。
                    if (_ec.FanWriteRejected && devObj["caps"] is JsonObject fanCaps)
                    {
                        fanCaps["fan_manual"] = false;
                        fanCaps["fan_curve"] = false;
                    }
                    devObj["gfx_modes_accepted"] = Modes(GfxMemo?.Accepted(MachineKey));
                    devObj["gfx_modes_rejected"] = Modes(GfxMemo?.Rejected(MachineKey));
                    devObj["gfx_modes_acknowledged"] = GfxMemo?.IsAcknowledged(MachineKey) == true;
                }
            });
            TrySeg("env", () => snap["env"] = _ec.EnvInfo());
    }

    }

    /// <summary>最近一帧里 EC / 性能模式 / 整帧的自耗时（微秒）。诊断专用。</summary>
    public long UsEc, UsPerf, UsTotal, UsSensors;

    private static long Us(long from, long to)
        => (long)((to - from) * 1_000_000.0 / Stopwatch.Frequency);

    /// <summary>整数数组（显卡模式备忘这类短清单用）。null ⇒ 空数组，别让键消失。</summary>
    private static JsonArray Modes(IReadOnlyList<int>? modes)
        => new((modes ?? []).Select(m => (JsonNode?)JsonValue.Create(m)).ToArray());

    /// <summary>
    /// `hwmon` 段：电池充放电功率 / 虚拟内存 —— **两项都是原生读数**。
    ///
    /// 这里不再有 GPU 那两项：
    ///   · 显存温度与热点温度现在走 `gpu.mem_temp` / `gpu.hotspot`（热点：50 系走官方
    ///     PawnIO `Nvidia.bin`，之前的卡走 NVAPI 私有热通道；显存仅 GB20x 有，见 BuildSnapshot），
    ///     不再放在 hwmon；GPU 核心电压仍无原生来源（`nvidia-smi` 的 `temperature.memory`
    ///     在笔记本 50 系上返回 N/A，NVML 只有核心温度）⇒ 按项目规矩整键不出现、界面隐藏；
    ///   · 电池功率 —— `battery` 段本来就有（`root\wmi BatteryStatus` 的 `Rate`）；
    ///   · 虚拟内存 —— `psapi!GetPerformanceInfo` 的 commit charge。
    /// </summary>
    private JsonObject Hwmon(JsonObject snap)
    {
        var outObj = new JsonObject();

        // 电池功率：`battery` 段本来就有（root\wmi BatteryStatus 的 Rate，见 SystemSensors）。
        if (snap["battery"]?["rate_w"] is JsonNode nativeRate)
            outObj["battery"] = new JsonObject { ["rate_w"] = nativeRate.DeepClone() };

        // 虚拟内存：psapi 的 commit charge。
        var vm = QControl.Hal.Sensors.SystemSensors.VirtualMemory();
        if (vm.Count > 0) outObj["vmem"] = vm;

        return outObj;
    }

    /// <summary>
    /// 跑一段「只有界面看得见」的展示段：**这一段失败只让它自己缺席，绝不作废整拍**。
    ///
    /// 为什么不能让它作废整拍：界面拿快照的规矩是"必须是全量帧"（见 LocalApi.Status），
    /// 所以一次全量拼装失败 = 界面这一拍没有数据；若失败是持续的（长期待机后某条
    /// WMI / IOCTL 通道坏掉就是这样），界面就**永远**没有数据 —— 只剩一个能拖动的窗口。
    /// 见调用点的长注释。
    /// </summary>
    private static void TrySeg(string name, Action act)
    {
        try { act(); }
        catch (Exception e) { NoteSegFail(name, e); }
    }

    /// <summary>同一个展示段每 60 秒最多记一行（它可能每拍都失败，不许把日志刷满）。</summary>
    private static void NoteSegFail(string name, Exception e)
    {
        var now = Environment.TickCount64;
        lock (SegLogGate)
        {
            if (SegLogAt.TryGetValue(name, out var last) && now - last < 60_000) return;
            SegLogAt[name] = now;
        }
        Console.Error.WriteLine(
            Loc.T($"[sample] 展示段 {name} 拼装失败（这一帧里这一段缺席，其它段与 EC 照常）：")
            + $"{e.GetType().Name}: {e.Message}");
    }

    private static readonly object SegLogGate = new();
    private static readonly Dictionary<string, long> SegLogAt = new(StringComparer.Ordinal);

    /// <summary>
    /// 把 EC 链路状态挂进快照的 `ec` 段（断路器）。
    ///
    /// <para>
    /// 三个状态，界面各说一句话，**互不冒充**：
    /// <list type="bullet">
    /// <item><c>ok</c>：这一段没失败过；</item>
    /// <item><c>retrying</c>：失败过但还在发（下一发成功就自动回 <c>ok</c>）；</item>
    /// <item><c>open</c>：连续失败到阈值，**已暂停写入**，<c>link_retry_in_s</c> 秒后放探针。</item>
    /// </list>
    /// </para>
    /// <para>
    /// ⚠️ 用空串而不是 null 表示"没有错误"：DTO 生成器把 null 当"类型未知"塞成
    ///    <c>JsonElement?</c>，界面那边要多写一层没用的大小写判定。
    /// </para>
    /// </summary>
    private void AttachEcLink(JsonObject ec)
    {
        var link = _ec.Transport.BreakerState();
        ec["link_state"] = link.Open ? "open" : link.Fails > 0 ? "retrying" : "ok";
        ec["link_fails"] = link.Fails;
        ec["link_retry_in_s"] = link.RetryInSeconds;
        ec["link_last_error"] = link.LastError ?? "";

        // 原厂占用 EC ⇒ 我们主动停手（不是链路坏了）。界面靠这个键区分
        // 「EC 无响应」（故障，要等自愈）和「EC 让给原厂」（我们自己的选择，退出原厂就好）。
        // ⚠️ 与 link_state 分开给：断路器此刻可能一条命令都还没失败过（ok），
        //    但闸门已经落下了 —— 把两者混成一个字段，界面就会显示成"一切正常"。
        ec["contended"] = _ecBlock is not null;
    }
}
