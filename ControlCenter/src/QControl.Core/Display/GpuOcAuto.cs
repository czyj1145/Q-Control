using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Core.Display;

/// <summary>
/// 显卡超频的**跨重启记忆**（`presets.gpu_oc = { enabled, core, mem }`，单位都是有效 MHz）。
///
/// 为什么需要它：NVML 的时钟偏移是**驱动运行时状态**，重启 / 驱动重载即归零，官方没有任何
/// 持久化接口（原厂 `QNVOC.dll` 也没有）。要"重启后还是 +200"，只能自己记下来再写一遍 ——
/// 与 MSI Afterburner 的做法同源。
///
/// ⚠️ 默认**关**（缺键即关）：开机自动写 GPU 硬件属于"默认态不能动硬件"的反面，
///    必须由用户显式勾选过一次才成立。
/// ⚠️ 这里只负责**读配置、定计划**，一次硬件都不碰 —— 真正的写在 App 层
///    （`AppState.GpuOc.cs`），这样纯逻辑能离线单测。
/// </summary>
/// <param name="Core">「重启后自动应用」要写回的核心偏移（有效 MHz）。</param>
/// <param name="Mem">要写回的显存偏移（有效 MHz）。</param>
/// <param name="LastCore">
/// **最后一次真正写进驱动成功**的核心偏移，与开关无关。
///
/// 为什么要单独留一份：开关打开那一刻如果驱动里的偏移恰好是 0（刚重启还没重放、核显模式读不到、
/// 用户拖了滑块没点应用），只按"此刻的驱动值"记就会记成 0 / 0 —— 开关亮着、记忆是空的，
/// 下次开机什么都不会发生，用户看到的就是"设置了等于没设"。这份值只由写入成功来更新。
/// </param>
/// <param name="LastMem">同上，显存。</param>
public readonly record struct GpuOcAuto(bool Enabled, int Core, int Mem,
    int LastCore = 0, int LastMem = 0)
{
    /// <summary>两个域都是 0 = 记了等于没记（复位后的状态），开机不必白写一次驱动。</summary>
    public bool IsNoop => Core == 0 && Mem == 0;

    /// <summary>有没有"最后一次成功写入"可用（老配置没有这条时会退回 core/mem）。</summary>
    public bool HasLast => LastCore != 0 || LastMem != 0;

    /// <summary>
    /// 从 `presets` 根读出这一节。缺节 / 缺键 / 类型不对一律当"没开启"，
    /// 不抛 —— 手改坏的 model.json 不该让服务起不来。
    /// </summary>
    public static GpuOcAuto Read(JsonObject? presets)
    {
        if (presets?["gpu_oc"] is not JsonObject node) return default;

        var enabled = Truthy(node["enabled"]);
        var core = ReadClamped(node["core"], "gpu_oc_core");
        var mem = ReadClamped(node["mem"], "gpu_oc_mem");
        var lastCore = ReadClamped(node["last_core"], "gpu_oc_core");
        var lastMem = ReadClamped(node["last_mem"], "gpu_oc_mem");

        // 老配置（升级当天）没有 last_*：退回 core/mem —— 那一刻 core/mem 就是最后写进去的值
        if (lastCore == 0 && lastMem == 0)
        {
            lastCore = core;
            lastMem = mem;
        }

        return new GpuOcAuto(enabled, core, mem, lastCore, lastMem);
    }

    private static int ReadClamped(JsonNode? n, string boundKey)
    {
        if (n is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return 0;
        // ⚠️ 不能用 TryGetValue<double>（不跨数值类型，见 AppState.Num 的注释）：一律走文本解析
        if (!double.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture,
                out var raw) || double.IsNaN(raw) || double.IsInfinity(raw))
            return 0;
        // 配置可能被手改成越界值（换驱动后范围也可能变窄）⇒ 写入前一律回到边界内。
        // 必须先钳后转：1e300 这类有限数直接转 int 会溢出成 int.MinValue，再钳就变成
        // 下限（本该 +200 的超频变成 -1000 降压），开机自动重放时是实打实的硬件动作。
        return Bounds.Clamp(boundKey, raw);
    }

    private static bool Truthy(JsonNode? n)
    {
        if (n is not JsonValue v) return false;
        return v.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => double.TryParse(v.ToJsonString(), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var d) && d != 0,
            JsonValueKind.String => string.Equals(v.GetValue<string>(), "true",
                                          StringComparison.OrdinalIgnoreCase)
                                      || v.GetValue<string>() == "1",
            _ => false,
        };
    }
}

/// <summary>重放决策的结果（`Write=false` 时 `Why` 说明为什么跳过，日志直接用它）。</summary>
public readonly record struct GpuOcReplayPlan(bool Write, int Core, int Mem, string Why);

/// <summary>
/// 开机 / 唤醒时"要不要把记得的超频值再写一遍"的**唯一判定处**。
///
/// 判定顺序不能换：
/// <list type="number">
/// <item>没开启 ⇒ 不写（默认态，一个字节都不碰）。</item>
/// <item>记得的是 0/0 ⇒ 不写（复位态，写一遍也没意义，还多一次驱动往返）。</item>
/// <item>显卡此刻读不到（核显模式 / 驱动没加载）⇒ 不写，理由如实给。</item>
/// <item>驱动里的当前值已经等于目标 ⇒ 不写（幂等：唤醒不一定真的清了 offset，
///       没清就不该重复下发；重复写也省一次日志噪音）。</item>
/// </list>
/// </summary>
public static class GpuOcReplay
{
    public static GpuOcReplayPlan Plan(GpuOcAuto cfg, bool gpuAvailable, int? liveCore, int? liveMem)
    {
        if (!cfg.Enabled) return new GpuOcReplayPlan(false, 0, 0, "「重启后自动应用」没有开启");
        if (cfg.IsNoop) return new GpuOcReplayPlan(false, 0, 0, "记住的是 0 / 0（没有超频），无需重放");
        if (!gpuAvailable)
            return new GpuOcReplayPlan(false, 0, 0, "读不到 NVIDIA 显卡（核显模式或驱动未加载）");

        // 只有一个域读得到时，保守照写：宁可多写一次，也别让另一个域停在 0
        if (liveCore is { } lc && liveMem is { } lm && lc == cfg.Core && lm == cfg.Mem)
            return new GpuOcReplayPlan(false, cfg.Core, cfg.Mem, "驱动里已经是这组值");

        return new GpuOcReplayPlan(true, cfg.Core, cfg.Mem,
            $"核心 {Signed(cfg.Core)} / 显存 {Signed(cfg.Mem)} MHz");
    }

    private static string Signed(int v) => v > 0 ? "+" + v : v.ToString();
}
