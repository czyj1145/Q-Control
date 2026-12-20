using System.Globalization;
using System.Text.Json.Nodes;
using QControl.Core.Safety;

namespace QControl.App;

/// <summary>
/// AppState 分片：**上次运行有没有崩溃过**，以及由此触发的自动降级（2026-12-02）。
///
/// 为什么需要：`CpuPowerJournal` 的两阶段提交只覆盖"写入后 60 秒内崩溃"。降压不稳的典型
/// 表现是跑一阵子才崩，那时 pending 早已提交，机制看不见；GPU 侧的「重启后自动应用」同理，
/// 不知道上次是崩的就会把可疑值原样写回 —— 两条路都可能造成连环崩。
///
/// 判据来自系统事件日志（见 <see cref="BugcheckProbe"/>），锚点是**上次本程序启动的时刻**
/// （`state\session.json`），只认"上次运行期间"发生的事，不把上周的旧账算到这次头上。
///
/// 处置分三档（用户 2026-12-02 定：**证据要硬，别乱关**）：
/// <list type="number">
/// <item><b>蓝屏</b>（Kernel-Power 41 且 BugcheckCode ≠ 0 / WER 1001）⇒ 关「重启后自动应用」
///   + 关 CPU 调校总开关 + Critical 告警。两条路都可能是元凶，一起收。</item>
/// <item><b>TDR ≥ 2 次</b>（Display 4101）⇒ **只**关「重启后自动应用」+ Critical 告警。
///   反复的显卡驱动重置基本指向超频不稳；它跟 CPU 降压无关，不去动 CPU 的设置。</item>
/// <item><b>TDR 1 次</b> ⇒ 只记一条 Warn 提示，**不关任何开关**。单次可能是驱动自身问题、
///   外接屏热插拔、浏览器 GPU 进程 —— 凭一次就关掉用户的超频太粗暴。</item>
/// </list>
///
/// 断电 / 长按电源 / 强杀（41 但 BugcheckCode = 0）**一律不降级**：那类跟超频无关。
/// 全部只改配置、不碰硬件：MSR 与 NVML 偏移重启即归零，不重放就是固件默认。
/// </summary>
public sealed partial class AppState
{
    private const string SessionFileName = "session.json";

    /// <summary>TDR 判"反复"的门槛（一次不算，两次起算）。</summary>
    private const int TdrRepeatThreshold = 2;

    /// <summary>本次开机是否因为上次崩溃而跳过了重放。重放路径据此直接跳过（第二道闸）。</summary>
    private bool _skipReplayForCrash;

    /// <summary>
    /// 本次开机因崩溃降级的**一句人话**（给界面弹一次提示用）；null = 没有降级。
    /// 只在真的关掉了东西时才设 —— 否则"已关闭"会变成一句假话。
    /// </summary>
    private string? _crashDemoteNote;

    /// <summary>
    /// 上次运行是否以**蓝屏**结束（系统事件日志的硬证据）。
    ///
    /// 给 <see cref="RecoverUnconfirmedCpuWrite"/> 用：它要在"跨过重启的 pending"上做判断 ——
    /// 有蓝屏证据才回退并关掉 CPU 调校，没有就按正常关机处理（见 CpuPowerJournal.Settle）。
    /// 必须在它之前调用 <see cref="CheckLastSessionCrash"/>，否则这里恒为 false。
    /// </summary>
    public bool LastRunHadBugcheck { get; private set; }

    /// <summary>
    /// 上次运行到现在，系统中间**睡过**（或换过一次开机）吗？null = 读不到上次的锚点。
    ///
    /// 为什么要这个：进程重启有三种，处理必须分开 ——
    ///   · 刚开机（`TickCount64 &lt; 180s`）：EC 上电，灯是上电默认色 ⇒ 必须补；
    ///   · 睡眠 / 休眠醒来后进程才起来：EC 被重新初始化 ⇒ 必须补；
    ///   · **纯进程重启**（托盘重启、覆盖安装、被任务调度器拉起）：EC 一直没断电，
    ///     键盘上是用户自己的灯效（可能是在原厂软件里设的、我们档案里没有的那一种）
    ///     ⇒ **一个字节都不能写**，否则就是"重启把用户的灯改回默认"。
    ///
    /// 判据是「墙钟 − 醒着的时间」（`QueryUnbiasedInterruptTime`）：睡过它会跳一大截，
    /// 纯重启不跳。基线随 <c>state\session.json</c> 存，所以跨进程也能比
    /// （同一 boot 内 `AwakeMs` 是连续的）。
    /// </summary>
    internal bool? SleptSinceLastRun => _sleptKnown ? _slept : null;

    private bool _slept;
    private bool _sleptKnown;

    /// <summary>差值超过它就算"中间睡过"（普通校时是毫秒级，不会误判）。</summary>
    private const long SleptJumpMs = 5_000;

    /// <summary>
    /// 降级说明（界面启动后弹一次 Toast；`/api/gpu/oc` 的 `auto.note` 也用它）。
    /// null = 本次开机没有因为崩溃关掉任何东西。
    /// </summary>
    public string? CrashDemoteNote => _crashDemoteNote;

    /// <summary>
    /// 启动时调一次（**只在服务路径**，见 Program.cs 的 ephemeral 判定）：
    /// 读上次启动时刻 → 查区间内的崩溃证据 → 写新的锚点 → 按档处置。
    ///
    /// ⚠️ 无论有没有命中都要写锚点，否则下一次开机永远不知道"上次"从哪算起。
    /// ⚠️ 任何异常都只记日志：这段跑在服务启动路径上，绝不能因为它让控制中心起不来。
    /// </summary>
    public void CheckLastSessionCrash()
    {
        try
        {
            var path = SessionPath;
            var since = ReadSessionStart(path);
            var scan = since is { } s ? BugcheckProbe.Scan(s) : CrashScan.Empty;

            // 睡眠判定要用**旧**锚点（下面写新锚点会把旧值盖掉）：
            // 「墙钟 − 醒着的时间」在睡眠期间会跳，纯进程重启不会（见 SleptSinceLastRun）
            var skewNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - AwakeMs();
            if (ReadSessionSkew(path) is { } prevSkew)
            {
                _slept = Math.Abs(skewNow - prevSkew) > SleptJumpMs;
                _sleptKnown = true;
            }

            WriteSessionStart(path, DateTimeOffset.Now, skewNow);

            if (scan.IsEmpty) return;

            // ① 蓝屏：硬证据，一次就降级，两条路一起收
            if (scan.Bugcheck is { } hit)
            {
                LastRunHadBugcheck = true;
                _skipReplayForCrash = true;
                DemoteAfterBugcheck(hit, scan.TdrCount);
                return;
            }

            // ② 只有 TDR：反复才降级，且只收显卡这一半
            if (scan.TdrCount >= TdrRepeatThreshold)
            {
                _skipReplayForCrash = true;
                DemoteAfterRepeatedTdr(scan.Tdr);
                return;
            }

            // ③ 单次 TDR：只提示
            WarnSingleTdr(scan.Tdr[0]);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T("[guard] 检查上次是否崩溃过时出错（跳过降级）：") + e.Message);
        }
    }

    private string? SessionPath
    {
        get
        {
            var dir = Path.GetDirectoryName(_model.Path);
            return string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, "state", SessionFileName);
        }
    }

    /// <summary>上次本程序启动的时刻（null = 第一次运行 / 文件坏了）。</summary>
    private static DateTimeOffset? ReadSessionStart(string? path)
    {
        if (path is null) return null;
        try
        {
            if (!File.Exists(path)) return null;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return null;
            return o["started_at"] is JsonValue v
                   && v.TryGetValue<string>(out var s)
                   && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out var at)
                ? at
                : null;
        }
        catch
        {
            return null;    // 文件坏了就当第一次运行：宁可漏一次降级，也不要卡住启动
        }
    }

    private static void WriteSessionStart(string? path, DateTimeOffset now, long awakeSkewMs)
    {
        if (path is null) return;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, new JsonObject
            {
                ["started_at"] = now.ToString("O", CultureInfo.InvariantCulture),
                // 「墙钟 − 醒着的时间」的基线：下次启动靠它的跳变判断"中间睡过没"，
                // 纯进程重启不该动 EC 的灯（见 BacklightFollow 的启动恢复）
                ["awake_skew_ms"] = awakeSkewMs,
                ["version"] = typeof(AppState).Assembly.GetName().Version?.ToString() ?? "",
            }.ToJsonString());
        }
        catch (Exception e)
        {
            // 写不进去只影响"下次能不能判定"，不影响本次启动
            Console.Error.WriteLine(Loc.T("[guard] 写会话锚点失败：") + e.Message);
        }
    }

    /// <summary>上次会话存下的「墙钟 − 醒着的时间」基线（null = 没有 / 老版本写的文件）。</summary>
    private static long? ReadSessionSkew(string? path)
    {
        if (path is null) return null;
        try
        {
            if (!File.Exists(path)) return null;
            if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return null;
            return o["awake_skew_ms"] is JsonValue v && v.TryGetValue<long>(out var ms) ? ms : null;
        }
        catch
        {
            return null;    // 文件坏了就当不知道：宁可按老路子补一次，也不要卡住启动
        }
    }

    /// <summary>
    /// 蓝屏命中：关掉两条会自动写硬件的记忆，并抬一条 Critical 告警。
    /// **只改配置** —— 硬件侧不用管（MSR 与 NVML 偏移重启即归零，不重放就是固件默认）。
    /// </summary>
    private void DemoteAfterBugcheck(BugcheckHit hit, int tdrCount)
    {
        var turned = new List<string>();
        var names = new List<string>();

        var gpu = GpuOcAutoPref;
        var gpuWasOn = gpu.Enabled;
        if (gpuWasOn)
        {
            SaveGpuOcPreset(false, gpu.Core, gpu.Mem);
            MarkGpuOcDemoted("bugcheck:" + hit.Code);
            turned.Add($"超频自动应用（核心 {Signed(gpu.Core)} / 显存 {Signed(gpu.Mem)} MHz）");
            names.Add("「重启后自动应用」");
        }

        // AMD 在电池供电暂停期间 CpuConfigEnabled=false，但用户偏好仍是开：蓝屏后必须关掉偏好
        // 并释放 EC 覆盖，否则接入交流电会按原开关自动重放，可能再次触发同样的蓝屏。
        var cpuWasOn = IsAmdPlatform ? CpuConfigRequested : CpuConfigEnabled;
        if (cpuWasOn)
        {
            // 走配置而不是 SetCpuConfigEnabled(false)：后者会立刻写 MSR，而这里可能连 PawnIO
            // 都还没就绪；本进程不再重放，重启后 MSR 本来就是固件值。
            _model.Set(["cpu", "enabled"], JsonValue.Create(false));
            // AMD 的 EC 覆盖不随 MSR 一起在重启时归零：蓝屏降级时一并释放回固件默认。
            if (IsAmdPlatform) TryReleaseAmdOverrides("上次蓝屏自动关闭 CPU 调校");
            turned.Add("CPU 调校（功耗墙与欠压）");
            names.Add("CPU 调校");
        }

        var what = turned.Count > 0
            ? "已关闭：" + string.Join("、", turned)
            : "当时没有开启的项目，本次也没有重放";
        var when = hit.At.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        var tdrNote = tdrCount > 0 ? $"，另有 {tdrCount} 次显卡驱动重置" : "";

        // 给界面的那句提示：只在真关了东西时说，否则"已关闭"是假话
        if (names.Count > 0)
            _crashDemoteNote = $"上次蓝屏（{when}），已自动关闭{string.Join("和", names)}。"
                               + "详情见「关于 → 硬件防护」，确认稳定后可重新打开。";

        Console.Error.WriteLine(
            Loc.T($"[guard] 上次运行以蓝屏结束（{hit.Detail}，系统记录于 {when}{tdrNote}）：{what}。")
            + Loc.T("确认机器稳定后，再在性能页重新打开。"));

        _guardLog.Add(new GuardAlert(
            GuardCodes.BugcheckRollback,
            GuardSeverity.Critical,
            "上次蓝屏，已跳过超频与降压",
            $"系统事件日志显示上次运行以蓝屏结束（{hit.Detail}，{when}）{tdrNote}。"
            + $"为避免开机又把可疑设定写回去造成连环崩溃，{what}；本次开机没有重放任何超频 / 降压值。"
            + "确认机器稳定（比如先只开一项、跑一段时间）后，再到性能页重新打开。",
            0), DateTimeOffset.Now);
    }

    /// <summary>反复 TDR：**只**收显卡这一半（CPU 降压与 TDR 无关，不动它）。</summary>
    private void DemoteAfterRepeatedTdr(IReadOnlyList<DateTimeOffset> tdr)
    {
        var gpu = GpuOcAutoPref;
        var turned = false;
        if (gpu.Enabled)
        {
            SaveGpuOcPreset(false, gpu.Core, gpu.Mem);
            MarkGpuOcDemoted("tdr:" + tdr.Count);
            turned = true;
        }

        var last = tdr[^1].ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        var what = turned
            ? $"已关闭超频自动应用（核心 {Signed(gpu.Core)} / 显存 {Signed(gpu.Mem)} MHz），本次开机没有重放"
            : "当时「重启后自动应用」没开，本次开机也没有重放";

        if (turned)
            _crashDemoteNote = $"显卡驱动上次反复重置（{tdr.Count} 次），已自动关闭「重启后自动应用」。"
                               + "详情见「关于 → 硬件防护」，把偏移降一档、稳定后可重新打开。";

        Console.Error.WriteLine(
            Loc.T($"[guard] 上次运行期间显卡驱动被重置 {tdr.Count} 次（TDR 4101，最近 {last}）：{what}。")
            + Loc.T("CPU 调校未受影响（TDR 与 CPU 降压无关）。"));

        _guardLog.Add(new GuardAlert(
            GuardCodes.TdrRepeat,
            GuardSeverity.Critical,
            "显卡驱动反复重置，已关闭超频",
            $"上次运行期间显卡驱动被系统重置了 {tdr.Count} 次（TDR，事件 4101，最近一次 {last}）。"
            + $"反复重置基本指向超频不稳，{what}。CPU 调校没有动（TDR 与 CPU 降压无关）。"
            + "建议把核心 / 显存偏移降一档，稳定一段时间后再重新打开。",
            0), DateTimeOffset.Now);
    }

    /// <summary>单次 TDR：只提示，一个开关都不碰。</summary>
    private void WarnSingleTdr(DateTimeOffset at)
    {
        var when = at.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);
        Console.WriteLine(Loc.T($"[guard] 上次运行期间显卡驱动被重置过 1 次（TDR 4101，{when}）：只提示，不关任何开关"));

        _guardLog.Add(new GuardAlert(
            GuardCodes.TdrOnce,
            GuardSeverity.Warn,
            "显卡驱动重置过一次",
            $"上次运行期间显卡驱动停止响应并被系统恢复（TDR，事件 4101，{when}）。"
            + "单次不一定是超频引起（驱动自身问题、外接屏热插拔、浏览器 GPU 进程都会触发），"
            + "所以没有关闭你的设置。如果反复出现，建议把核心 / 显存偏移降一档再试。",
            0), DateTimeOffset.Now);
    }
}
