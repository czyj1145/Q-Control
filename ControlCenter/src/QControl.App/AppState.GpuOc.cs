using System.Globalization;
using System.Text.Json.Nodes;
using QControl.Core.Display;
using QControl.Hal.Nvml;
using QControl.Hal.Sys;

namespace QControl.App;

/// <summary>
/// AppState 分片：**显卡超频的跨重启记忆与重放**（用户 2026-12-02 报「重启后超频恢复为 0」）。
///
/// 根因不在我们的写路径：NVML 的时钟偏移（`nvmlDeviceSetClockOffsets`）是**驱动运行时状态**，
/// 重启 / 驱动重载即归零，官方没有任何持久化接口 —— 原厂 `QNVOC.dll` 也一样。原来
/// <see cref="ApplyGpuOc"/> 刻意不落盘（见那里的注释），于是重启后滑块如实回 0。
///
/// 现在给一条**显式开启**的路：
///   `presets.gpu_oc = { enabled, core, mem }`（有效 MHz），默认**关**（缺键即关）。
///   用户在超频卡上打开「重启后自动应用」后，开机与睡眠唤醒各重放一次。
///
/// 三条铁律：
///   ① **默认不动硬件**：`enabled` 不是 true 时开机一个字节都不写（与 `presets.cpu` 同一口径）。
///   ② **幂等**：驱动里已经是这组值就不写（唤醒不一定真的清了 offset）。
///   ③ **不阻塞启动 / 唤醒**：NVML 初始化慢、开机时 dGPU 比服务晚就绪 ⇒ 全部丢后台延迟执行，
///      失败只记日志（下次开机再试），绝不弹窗、绝不写用户的配置文件。
/// </summary>
public sealed partial class AppState
{
    /// <summary>`presets` 下这一节的键名（与 `presets.cpu` 同级）。</summary>
    private const string GpuOcPresetKey = "gpu_oc";

    /// <summary>
    /// 当前有没有第三方超频工具在跑（返回真实大小写的进程名，逗号拼接；无则 null）。
    /// 用 Toolhelp 快照，不创建进程句柄；每次检查都是现场，不缓存。
    /// </summary>
    internal static string? GpuOcConflictName()
        => GpuOcConflict.Join(ProcessMatch.Scan(GpuOcConflict.KnownTools));

    /// <summary>重放单飞：开机与唤醒那几条延迟任务可能撞在一起。</summary>
    private int _gpuOcReplayBusy;

    /// <summary>配置里的记忆（读的都是配置，不碰硬件）。读配置树要持 SyncRoot：写侧在锁内原地改。</summary>
    public GpuOcAuto GpuOcAutoPref
    {
        get { lock (_model.SyncRoot) return GpuOcAuto.Read(_model.Presets); }
    }

    /// <summary>`GET /api/gpu/oc` 的 `auto` 段：界面据此初始化那颗开关。</summary>
    public JsonObject GpuOcAutoState()
    {
        var cfg = GpuOcAutoPref;
        return new JsonObject
        {
            ["enabled"] = cfg.Enabled,
            ["core"] = cfg.Core,
            ["mem"] = cfg.Mem,
            // 本次开机是否因崩溃被自动关掉（note 非空 = 界面要说明原因，
            // 否则用户只看到开关自己变灰，会以为设置丢了）
            ["demoted"] = _skipReplayForCrash,
            ["note"] = _crashDemoteNote,
        };
    }

    /// <summary>
    /// `POST /api/gpu/oc/auto` `{enabled}`：只改记忆，**不写硬件**。
    ///
    /// 打开时记的是**驱动里此刻真正生效**的值（读回 `cap.core/mem.eff`），不是界面滑块上待应用的值 ——
    /// 否则"拖了滑块没点应用"会变成记忆，开机时莫名其妙多出一档没人确认过的偏移。
    /// 关掉时保留 `core/mem`：用户再打开还能拿回原来那组（真正生效与否只看 `enabled`）。
    /// </summary>
    public JsonObject SetGpuOcAuto(bool on)
    {
        if (!on)
        {
            SaveGpuOcPreset(false, GpuOcAutoPref.Core, GpuOcAutoPref.Mem);
            Console.WriteLine(Loc.T("[gpu-oc] 已关闭「重启后自动应用」：开机 / 唤醒不再写驱动"));
            return new JsonObject { ["ok"] = true, ["enabled"] = false, ["applied"] = false };
        }

        // 第三方超频工具在跑时不开：否则一旦记住了非零值，开机 / 唤醒重放会写驱动，
        // 把对方的超频顶掉（哪怕这次打开只是 0/0，也会留下以后改值即冲突的隐患）。
        var conflict = GpuOcConflictName();
        if (conflict is not null)
        {
            Console.WriteLine(Loc.T("[gpu-oc] 开启「重启后自动应用」被拦：") + GpuOcConflict.Message(conflict));
            return new JsonObject
            {
                ["ok"] = false,
                ["enabled"] = false,
                ["conflict"] = conflict,
                ["error"] = GpuOcConflict.Message(conflict),
            };
        }

        // 用户明确重新打开 ⇒ 本次的"崩溃降级"标记与提示一起作废：
        // 之后唤醒重放照常走，界面也不会再弹"已自动关闭"。
        _skipReplayForCrash = false;
        _crashDemoteNote = null;

        var cfg = GpuOcAutoPref;
        var cap = Nvml.Capability(refresh: true);
        var live = cap["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var ok) && ok;

        var core = live && Num(cap["core"]?["eff"]) is { } c ? (int)Math.Round(c) : 0;
        var mem = live && Num(cap["mem"]?["eff"]) is { } m ? (int)Math.Round(m) : 0;

        // ⚠️ 驱动里读到 0 / 0 不等于"用户没超频"，最常见的两种情形就是：
        //    ① 刚重启，偏移已归零、还没到重放时间；② 切过显卡模式，驱动把 offset 清了。
        //    这时候如果照 0/0 记，等于把用户上次记住的超频**悄悄抹掉**（开关还亮着，
        //    下次开机什么都不写）。所以读不到 / 读到 0 时一律回退到"最后一次写成功的值"。
        var reused = false;
        if (core == 0 && mem == 0 && cfg.HasLast)
        {
            core = cfg.LastCore;
            mem = cfg.LastMem;
            reused = true;
        }

        if (!live && !cfg.HasLast)
        {
            var why = Str(cap["error"]) ?? "未知原因";
            Console.WriteLine(Loc.T("[gpu-oc] 开启「重启后自动应用」失败：读不到显卡（") + why + "）");
            return new JsonObject
            {
                ["ok"] = false,
                ["enabled"] = false,
                ["error"] = "读不到 NVIDIA 显卡，也没有可沿用的上次超频值：" + why,
            };
        }

        SaveGpuOcPreset(true, core, mem);

        var noop = core == 0 && mem == 0;
        Console.WriteLine(noop
            ? Loc.T("[gpu-oc] 已开启「重启后自动应用」，但当前偏移是 0 / 0（先把滑块拖到想要的值并点「应用」）")
            : Loc.T($"[gpu-oc] 已开启「重启后自动应用」：")
              + (reused ? Loc.T("沿用上次生效值") : Loc.T("记下当前生效值"))
              + Loc.T($" 核心 {Signed(core)} / 显存 {Signed(mem)} MHz"));

        return new JsonObject
        {
            ["ok"] = true,
            ["enabled"] = true,
            ["core"] = core,
            ["mem"] = mem,
            // 记下的是 0/0 ⇒ 开关虽然开着，开机其实什么都不会发生。界面要说出来。
            ["noop"] = noop,
            // 这个值不是从驱动现读的，而是沿用了上次写成功的记录
            ["reused"] = reused,
            ["applied"] = false,
        };
    }

    /// <summary>
    /// `POST /api/gpu/oc` 写成功后调用：**不管开关开没开**，都把驱动回读的生效值记成
    /// "最后一次写成功的值"（`last_core` / `last_mem`）；开关开着时再把它同步成要重放的目标。
    ///
    /// 为什么连开关关着也记：用户合理的操作顺序是「拖滑块 → 应用 → 再打开开关」，
    /// 也可能「先开开关再去调」。前一种如果只在开关开着时才记，就会在开启那一刻读到
    /// 一个恰好为 0 的驱动值，把记忆抹成 0/0（开关亮着、开机却没动作）。
    /// 写失败 / 读不到时不改任何配置。
    /// </summary>
    internal void SyncGpuOcAutoAfterApply()
    {
        var cfg = GpuOcAutoPref;

        // 必须重新读：Apply 内部已经把 capability 缓存打掉了，这次拿到的是写后的真值
        var cap = Nvml.Capability(refresh: true);
        if (cap["ok"] is not JsonValue okv || !okv.TryGetValue<bool>(out var ok) || !ok) return;

        var core = Num(cap["core"]?["eff"]) is { } c ? (int)Math.Round(c) : cfg.Core;
        var mem = Num(cap["mem"]?["eff"]) is { } m ? (int)Math.Round(m) : cfg.Mem;

        var targetChanged = cfg.Enabled && (core != cfg.Core || mem != cfg.Mem);
        var lastChanged = core != cfg.LastCore || mem != cfg.LastMem;
        if (!targetChanged && !lastChanged) return;

        SaveGpuOcPreset(cfg.Enabled,
            targetChanged ? core : cfg.Core,
            targetChanged ? mem : cfg.Mem,
            core, mem);

        Console.WriteLine(targetChanged
            ? Loc.T($"[gpu-oc] 记住的超频值已跟着更新：核心 {Signed(core)} / 显存 {Signed(mem)} MHz")
            : Loc.T($"[gpu-oc] 已记下最后生效值：核心 {Signed(core)} / 显存 {Signed(mem)} MHz")
              + Loc.T("（「重启后自动应用」关着，开机不会写）"));
    }

    /// <summary>
    /// 开机重放（`Program.Main` 的服务启动路径调用）。延迟到 dGPU 就绪之后再写：
    /// 服务比显卡驱动 / 显示栈早起来，第一拍 NVML 常常还拿不到设备。
    ///
    /// 两个窗口：8 秒、20 秒。第一次成功就不再补 —— 失败才补第二枪（第二枪也失败就等下次开机）。
    /// </summary>
    public void ScheduleBootGpuOcReplay()
        => ScheduleGpuOcReplay("开机重放", [8_000, 20_000]);

    /// <summary>
    /// 唤醒重放（由 <see cref="DetectResume"/> 在判定到睡眠唤醒时调用）。
    ///
    /// ⚠️ 唤醒后 NVML 句柄是否失效**本机没实测过**（S3 不卸载驱动，句柄通常还有效）。
    ///    所以这里不主动 shutdown/init NVML —— 那会和采样线程的并发读抢句柄，风险远大于收益。
    ///    真失效了 `ReplayGpuOc` 会把驱动的报错原样打进日志，而不是假装成功。
    /// </summary>
    public void ScheduleResumeGpuOcReplay()
        => ScheduleGpuOcReplay("唤醒重放", [4_000, 12_000]);

    private void ScheduleGpuOcReplay(string why, int[] delaysMs)
    {
        _ = Task.Run(async () =>
        {
            foreach (var delay in delaysMs)
            {
                try
                {
                    await Task.Delay(delay).ConfigureAwait(false);
                    if (ReplayGpuOc(why)["applied"]?.GetValue<bool>() == true) return;
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine(Loc.T($"[gpu-oc] {why}异常：{e.Message}"));
                    return;
                }
            }
        });
    }

    /// <summary>
    /// 把记得的超频值写回驱动（同步、幂等）。返回 `{ok, applied, why, …}`；
    /// `applied=false` 时 `why` 一定说明原因 —— 日志与诊断口共用这一份措辞。
    ///
    /// <paramref name="quiet"/> = 看护线程用：幂等跳过与"开关没开"这类**每拍都会发生的常态**
    /// 不写日志（否则一分钟一行废话），真写入 / 真失败照常留痕。
    /// </summary>
    public JsonObject ReplayGpuOc(string why, bool quiet = false)
    {
        if (Interlocked.Exchange(ref _gpuOcReplayBusy, 1) == 1)
            return new JsonObject { ["ok"] = true, ["applied"] = false, ["why"] = "另一次重放正在进行" };

        try
        {
            // 第二道闸（第一道是 CheckLastSessionCrash 已经把 enabled 关掉）：
            // 上次崩溃过（蓝屏，或显卡驱动反复重置），本次开机一律不重放 ——
            // 宁可这次少一个超频，也别连环崩。
            if (_skipReplayForCrash)
            {
                if (!quiet)
                    Console.WriteLine(Loc.T($"[gpu-oc] {why}跳过：上次运行以崩溃结束，已关闭「重启后自动应用」"));
                return new JsonObject
                {
                    ["ok"] = true,
                    ["applied"] = false,
                    ["why"] = "上次崩溃，已跳过重放",
                };
            }

            var cfg = GpuOcAutoPref;

            var cap = Nvml.Capability(refresh: true);
            var available = cap["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var ok) && ok;
            int? liveCore = available && Num(cap["core"]?["eff"]) is { } c ? (int)Math.Round(c) : null;
            int? liveMem = available && Num(cap["mem"]?["eff"]) is { } m ? (int)Math.Round(m) : null;

            var plan = GpuOcReplay.Plan(cfg, available, liveCore, liveMem);
            if (!plan.Write)
            {
                // 没开启这条不该刷日志（每台机器每次开机一行废话）；其余跳过原因值得留痕。
                // 看护线程（quiet）连"已经是这组值"也不打 —— 那是它的常态。
                if (cfg.Enabled && !quiet) Console.WriteLine(Loc.T($"[gpu-oc] {why}跳过：{plan.Why}"));
                return new JsonObject { ["ok"] = true, ["applied"] = false, ["why"] = plan.Why };
            }

            // 真要写驱动了才查冲突：0/0 的 noop 不该被报成"被第三方拦住"。
            var conflict = GpuOcConflictName();
            if (conflict is not null)
            {
                var whyConflict = GpuOcConflict.Message(conflict);
                if (!quiet) Console.WriteLine(Loc.T($"[gpu-oc] {why}跳过：") + whyConflict);
                return new JsonObject { ["ok"] = true, ["applied"] = false, ["why"] = whyConflict };
            }

            var res = Nvml.Apply(NvmlOc.EffToRaw("core", plan.Core), NvmlOc.EffToRaw("mem", plan.Mem));
            var applied = res["ok"] is JsonValue rv && rv.TryGetValue<bool>(out var r) && r;

            Console.WriteLine(applied
                ? Loc.T($"[gpu-oc] {why}已写回：{plan.Why}")
                : Loc.T($"[gpu-oc] {why}失败：{Str(res["error"]) ?? "驱动拒绝写入"}（下次开机 / 唤醒会再试）"));

            res["applied"] = applied;
            res["why"] = plan.Why;
            return res;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T($"[gpu-oc] {why}异常：{e.Message}"));
            return new JsonObject { ["ok"] = false, ["applied"] = false, ["error"] = e.Message };
        }
        finally
        {
            Interlocked.Exchange(ref _gpuOcReplayBusy, 0);
        }
    }

    /// <summary>
    /// 整节落盘（持 SyncRoot；写坏不影响内存里的树，失败的调用方自己看日志）。
    /// `lastCore/lastMem` 传 null = 保留原值（关开关、崩溃降级都走这条：用户重新打开时
    /// 还能拿回上一次生效的那组值）。
    /// </summary>
    private void SaveGpuOcPreset(bool enabled, int core, int mem,
        int? lastCore = null, int? lastMem = null)
    {
        lock (_model.SyncRoot)
        {
            if (_model.Presets[GpuOcPresetKey] is not JsonObject sec)
            {
                sec = new JsonObject();
                _model.Presets[GpuOcPresetKey] = sec;
            }
            sec["enabled"] = enabled;
            sec["core"] = core;
            sec["mem"] = mem;
            if (lastCore is { } lc) sec["last_core"] = lc;
            if (lastMem is { } lm) sec["last_mem"] = lm;
            // 用户自己重新打开 ⇒ 上一次"被防护关掉"的痕迹作废（见 MarkGpuOcDemoted）
            if (enabled)
            {
                sec.Remove("demoted_at");
                sec.Remove("demote_reason");
            }
            _model.Save();
        }
    }

    /// <summary>
    /// 记下"这颗开关是被硬件防护关掉的"以及关的时刻 / 原因。
    ///
    /// 为什么要落盘：`_crashDemoteNote` 只在本次进程内存里，日志又会轮转 / 被清
    /// （2026-12-03 就遇到过"开关自己关了但日志已经没了"，只能靠猜）。写进配置后，
    /// 下次再出现"重启后开关变灰"，直接看 model.json 就知道是不是降级、哪一天、因为什么。
    /// 用户重新打开开关时由 <see cref="SaveGpuOcPreset"/> 一并抹掉。
    /// </summary>
    private void MarkGpuOcDemoted(string reason)
    {
        lock (_model.SyncRoot)
        {
            if (_model.Presets[GpuOcPresetKey] is not JsonObject sec) return;
            sec["demoted_at"] = DateTimeOffset.Now.ToString("O", CultureInfo.InvariantCulture);
            sec["demote_reason"] = reason;
            _model.Save();
        }
    }

    private static string Signed(int v) => v > 0 ? "+" + v : v.ToString();
}
