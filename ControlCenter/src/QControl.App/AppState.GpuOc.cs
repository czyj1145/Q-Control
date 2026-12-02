using System.Text.Json.Nodes;
using QControl.Core.Display;
using QControl.Hal.Nvml;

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

    /// <summary>重放单飞：开机与唤醒那几条延迟任务可能撞在一起。</summary>
    private int _gpuOcReplayBusy;

    /// <summary>配置里的记忆（读的都是配置，不碰硬件）。</summary>
    public GpuOcAuto GpuOcAutoPref => GpuOcAuto.Read(_model.Presets);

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
            Console.WriteLine("[gpu-oc] 已关闭「重启后自动应用」：开机 / 唤醒不再写驱动");
            return new JsonObject { ["ok"] = true, ["enabled"] = false, ["applied"] = false };
        }

        // 用户明确重新打开 ⇒ 本次的"崩溃降级"标记与提示一起作废：
        // 之后唤醒重放照常走，界面也不会再弹"已自动关闭"。
        _skipReplayForCrash = false;
        _crashDemoteNote = null;

        var cap = Nvml.Capability(refresh: true);
        if (cap["ok"] is not JsonValue okv || !okv.TryGetValue<bool>(out var ok) || !ok)
        {
            var why = Str(cap["error"]) ?? "未知原因";
            Console.WriteLine("[gpu-oc] 开启「重启后自动应用」失败：读不到显卡（" + why + "）");
            return new JsonObject
            {
                ["ok"] = false,
                ["enabled"] = false,
                ["error"] = "读不到 NVIDIA 显卡，无法记录当前超频值：" + why,
            };
        }

        var core = Num(cap["core"]?["eff"]) is { } c ? (int)Math.Round(c) : 0;
        var mem = Num(cap["mem"]?["eff"]) is { } m ? (int)Math.Round(m) : 0;
        SaveGpuOcPreset(true, core, mem);

        var noop = core == 0 && mem == 0;
        Console.WriteLine(noop
            ? "[gpu-oc] 已开启「重启后自动应用」，但当前偏移是 0 / 0（先把滑块拖到想要的值并点「应用」）"
            : $"[gpu-oc] 已开启「重启后自动应用」：记住核心 {Signed(core)} / 显存 {Signed(mem)} MHz");

        return new JsonObject
        {
            ["ok"] = true,
            ["enabled"] = true,
            ["core"] = core,
            ["mem"] = mem,
            // 记下的是 0/0 ⇒ 开关虽然开着，开机其实什么都不会发生。界面要说出来。
            ["noop"] = noop,
            ["applied"] = false,
        };
    }

    /// <summary>
    /// `POST /api/gpu/oc` 写成功后调用：**已开启**时把驱动回读的生效值同步进记忆。
    ///
    /// 不这么做的话：用户开着自动应用、把 +100 改成 +150 并点应用 ⇒ 记忆里还是 +100，
    /// 下次开机把旧值写回去（用户看到的就是"我的改动过一夜自己变回去了"）。
    /// 写失败 / 开关关着时一个字节都不动配置。
    /// </summary>
    internal void SyncGpuOcAutoAfterApply()
    {
        var cfg = GpuOcAutoPref;
        if (!cfg.Enabled) return;

        // 必须重新读：Apply 内部已经把 capability 缓存打掉了，这次拿到的是写后的真值
        var cap = Nvml.Capability(refresh: true);
        if (cap["ok"] is not JsonValue okv || !okv.TryGetValue<bool>(out var ok) || !ok) return;

        var core = Num(cap["core"]?["eff"]) is { } c ? (int)Math.Round(c) : cfg.Core;
        var mem = Num(cap["mem"]?["eff"]) is { } m ? (int)Math.Round(m) : cfg.Mem;
        if (core == cfg.Core && mem == cfg.Mem) return;

        SaveGpuOcPreset(true, core, mem);
        Console.WriteLine($"[gpu-oc] 记住的超频值已跟着更新：核心 {Signed(core)} / 显存 {Signed(mem)} MHz");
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
                    Console.Error.WriteLine($"[gpu-oc] {why}异常：{e.Message}");
                    return;
                }
            }
        });
    }

    /// <summary>
    /// 把记得的超频值写回驱动（同步、幂等）。返回 `{ok, applied, why, …}`；
    /// `applied=false` 时 `why` 一定说明原因 —— 日志与诊断口共用这一份措辞。
    /// </summary>
    public JsonObject ReplayGpuOc(string why)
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
                Console.WriteLine($"[gpu-oc] {why}跳过：上次运行以崩溃结束，已关闭「重启后自动应用」");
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
                // 没开启这条不该刷日志（每台机器每次开机一行废话）；其余跳过原因值得留痕
                if (cfg.Enabled) Console.WriteLine($"[gpu-oc] {why}跳过：{plan.Why}");
                return new JsonObject { ["ok"] = true, ["applied"] = false, ["why"] = plan.Why };
            }

            var res = Nvml.Apply(NvmlOc.EffToRaw("core", plan.Core), NvmlOc.EffToRaw("mem", plan.Mem));
            var applied = res["ok"] is JsonValue rv && rv.TryGetValue<bool>(out var r) && r;

            Console.WriteLine(applied
                ? $"[gpu-oc] {why}已写回：{plan.Why}"
                : $"[gpu-oc] {why}失败：{Str(res["error"]) ?? "驱动拒绝写入"}（下次开机 / 唤醒会再试）");

            res["applied"] = applied;
            res["why"] = plan.Why;
            return res;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[gpu-oc] {why}异常：{e.Message}");
            return new JsonObject { ["ok"] = false, ["applied"] = false, ["error"] = e.Message };
        }
        finally
        {
            Interlocked.Exchange(ref _gpuOcReplayBusy, 0);
        }
    }

    /// <summary>整节落盘（持 SyncRoot；写坏不影响内存里的树，失败的调用方自己看日志）。</summary>
    private void SaveGpuOcPreset(bool enabled, int core, int mem)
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
            _model.Save();
        }
    }

    private static string Signed(int v) => v > 0 ? "+" + v : v.ToString();
}
