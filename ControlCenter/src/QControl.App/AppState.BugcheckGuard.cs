using System.Globalization;
using System.Text.Json.Nodes;
using QControl.Core.Safety;

namespace QControl.App;

/// <summary>
/// AppState 分片：**上次运行是不是蓝屏结束的**，以及由此触发的自动降级（2026-12-02）。
///
/// 为什么需要：`CpuPowerJournal` 的两阶段提交只覆盖"写入后 60 秒内崩溃"。降压不稳的典型
/// 表现是跑一阵子才崩，那时 pending 早已提交，机制看不见；GPU 侧的「重启后自动应用」同理，
/// 不知道上次是崩的就会把可疑值原样写回 —— 两条路都可能造成连环崩。
///
/// 判据来自系统事件日志（见 <see cref="BugcheckProbe"/>），锚点是**上次本程序启动的时刻**
/// （`state\session.json`），只认"上次运行期间"发生的蓝屏，不把上周的旧账算到这次头上。
///
/// 处置（用户 2026-12-02 定：**只有确认蓝屏才降级**）：
///   · 关掉「重启后自动应用」+ 关掉 CPU 调校总开关（**只改配置、不碰硬件**：MSR 和 NVML 都是
///     易失的，重启后本来就是固件值，不重放就不会被写回去）；
///   · 本次开机不重放（<see cref="ReplayGpuOc"/> 里还有第二道闸）；
///   · 记一条 Critical 告警（关于页「硬件防护」卡能看到，日志里也有一行）。
/// 断电 / 长按电源 / 强杀（Kernel-Power 41 但 BugcheckCode = 0）**不降级** —— 那类跟超频无关，
/// 每次都关只会让用户觉得软件在乱动东西。
/// </summary>
public sealed partial class AppState
{
    private const string SessionFileName = "session.json";

    /// <summary>本次开机是否判定到"上次运行以蓝屏结束"。重放路径据此直接跳过。</summary>
    private bool _bugcheckLastRun;

    /// <summary>给诊断口 / 测试看：这次开机有没有因为上次蓝屏而降级。</summary>
    public bool BugcheckOnLastRun => _bugcheckLastRun;

    /// <summary>
    /// 启动时调一次（**只在服务路径**，见 Program.cs 的 ephemeral 判定）：
    /// 读上次启动时刻 → 查区间内的蓝屏证据 → 写新的锚点 → 命中则降级。
    ///
    /// ⚠️ 无论有没有命中都要写锚点，否则下一次开机永远不知道"上次"从哪算起。
    /// ⚠️ 任何异常都只记日志：这段跑在服务启动路径上，绝不能因为它让控制中心起不来。
    /// </summary>
    public void CheckLastSessionBugcheck()
    {
        try
        {
            var path = SessionPath;
            var since = ReadSessionStart(path);
            var hit = since is { } s ? BugcheckProbe.FindSince(s) : null;

            WriteSessionStart(path, DateTimeOffset.Now);

            if (hit is not { } h) return;

            _bugcheckLastRun = true;
            DemoteAfterBugcheck(h);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine("[guard] 检查上次是否蓝屏时出错（跳过降级）：" + e.Message);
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

    private static void WriteSessionStart(string? path, DateTimeOffset now)
    {
        if (path is null) return;
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            File.WriteAllText(path, new JsonObject
            {
                ["started_at"] = now.ToString("O", CultureInfo.InvariantCulture),
                ["version"] = typeof(AppState).Assembly.GetName().Version?.ToString() ?? "",
            }.ToJsonString());
        }
        catch (Exception e)
        {
            // 写不进去只影响"下次能不能判定"，不影响本次启动
            Console.Error.WriteLine("[guard] 写会话锚点失败：" + e.Message);
        }
    }

    /// <summary>
    /// 命中蓝屏：关掉两条会自动写硬件的记忆，并抬一条 Critical 告警。
    /// **只改配置** —— 硬件侧不用管（MSR 与 NVML 偏移重启即归零，不重放就是固件默认）。
    /// </summary>
    private void DemoteAfterBugcheck(BugcheckHit hit)
    {
        var turned = new List<string>();

        var gpu = GpuOcAutoPref;
        if (gpu.Enabled)
        {
            SaveGpuOcPreset(false, gpu.Core, gpu.Mem);
            turned.Add($"超频自动应用（核心 {Signed(gpu.Core)} / 显存 {Signed(gpu.Mem)} MHz）");
        }

        if (CpuConfigEnabled)
        {
            // 走配置而不是 SetCpuConfigEnabled(false)：后者会立刻写 MSR，而这里可能连 PawnIO
            // 都还没就绪；本进程不再重放，重启后 MSR 本来就是固件值。
            _model.Set(["cpu", "enabled"], JsonValue.Create(false));
            turned.Add("CPU 调校（功耗墙与欠压）");
        }

        var what = turned.Count > 0
            ? "已关闭：" + string.Join("、", turned)
            : "当时没有开启的项目，本次也没有重放";
        var when = hit.At.ToString("MM-dd HH:mm", CultureInfo.InvariantCulture);

        Console.Error.WriteLine(
            $"[guard] 上次运行以蓝屏结束（{hit.Detail}，系统记录于 {when}）：{what}。"
            + "确认机器稳定后，再在性能页重新打开。");

        _guardLog.Add(new GuardAlert(
            GuardCodes.BugcheckRollback,
            GuardSeverity.Critical,
            "上次蓝屏，已跳过超频与降压",
            $"系统事件日志显示上次运行以蓝屏结束（{hit.Detail}，{when}）。"
            + $"为避免开机又把可疑设定写回去造成连环崩溃，{what}；本次开机没有重放任何超频 / 降压值。"
            + "确认机器稳定（比如先只开一项、跑一段时间）后，再到性能页重新打开。",
            0), DateTimeOffset.Now);
    }
}
