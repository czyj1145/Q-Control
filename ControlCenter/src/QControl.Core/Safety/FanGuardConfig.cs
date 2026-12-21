using System.Text.Json.Nodes;
using QControl.Core.FanCurve;
using QControl.Core.Model;

namespace QControl.Core.Safety;

/// <summary>
/// 把用户可手改的 `presets.fan.guard` 套进风扇卡死自救器，**统一钳制并留下说明**。
///
/// <para>
/// 为什么必须有这一层（2026-12-13 审查）：这张表原先在 App 层逐个 `Num()` 直接赋值，
/// 除 max_attempts / rpm_tol / swing_max_rpm 外几乎没有边界。而这个文件是用户在记事本里
/// 改的：`hot_frozen_s: 0` 会让高温判据在头两拍就动手，`frozen_s: 0` 会让温度摆动判据
/// 同样立刻触发 —— 表现就是风扇被反复交回固件、曲线再接管，当着用户的面一直抖。
/// 相邻的 `GuardPolicy.FromJson` 早就是"越界钳住并留 note"的口径，这里对齐同一条规矩。
/// </para>
/// <para>
/// 边界只防手误，不改正常配置：默认值与现网档案里的值全部落在区间内，逐项结果不变。
/// </para>
/// </summary>
public static class FanGuardConfig
{
    /// <summary>
    /// 套用一份配置。缺键保持默认值；非数字 / 非有限数与越界值一律忽略或钳住，
    /// 每一次纠正都在 <paramref name="notes"/> 里留一句给日志与诊断口。
    /// </summary>
    public static void Apply(FanStuckGuard target, JsonObject? cfg, out List<string> notes)
    {
        notes = [];
        if (cfg is null) return;

        target.HotTemp = D(cfg["hot_temp"], target.HotTemp, 40, 110, "hot_temp", notes);
        target.HotRpm = I(cfg["hot_rpm"], target.HotRpm, 0, 8000, "hot_rpm", notes);
        target.HotFrozenSeconds = D(cfg["hot_frozen_s"], target.HotFrozenSeconds, 5, 600, "hot_frozen_s", notes);
        target.FrozenSeconds = D(cfg["frozen_s"], target.FrozenSeconds, 5, 900, "frozen_s", notes);
        target.TempSwing = D(cfg["temp_swing"], target.TempSwing, 1, 40, "temp_swing", notes);
        target.SwingMaxRpm = I(cfg["swing_max_rpm"], target.SwingMaxRpm, 0, 8000, "swing_max_rpm", notes);
        target.CooldownSeconds = D(cfg["cooldown_s"], target.CooldownSeconds, 10, 3600, "cooldown_s", notes);
        target.MaxAttempts = I(cfg["max_attempts"], target.MaxAttempts, 0, 5, "max_attempts", notes);
        target.RpmTolerance = I(cfg["rpm_tol"], target.RpmTolerance, 5, 600, "rpm_tol", notes);
        target.ResponseSeconds = D(cfg["response_s"], target.ResponseSeconds, 1, 300, "response_s", notes);
        target.RiskTemp = D(cfg["risk_temp"], target.RiskTemp, 30, 110, "risk_temp", notes);
        target.DangerTemp = D(cfg["danger_temp"], target.DangerTemp, 40, 115, "danger_temp", notes);
        target.DangerFrozenSeconds = D(cfg["danger_frozen_s"], target.DangerFrozenSeconds,
                                       5, 300, "danger_frozen_s", notes);
        target.MinFrozenSeconds = D(cfg["min_frozen_s"], target.MinFrozenSeconds, 1, 120, "min_frozen_s", notes);
        target.RiseRateWarn = D(cfg["rise_warn"], target.RiseRateWarn, 0.1, 30, "rise_warn", notes);

        // 三条判据之间有隐含顺序。用户只改一项时如果让顺序倒过来，有的判据会永远不成立，
        // 或者连最危险的那一档也要等满普通等待时间 —— 就地纠正并说清楚。
        if (target.DangerTemp <= target.HotTemp)
        {
            var fixedDanger = Math.Min(115, target.HotTemp + 1);
            notes.Add($"danger_temp（{target.DangerTemp:0.#}）不高于 hot_temp（{target.HotTemp:0.#}），"
                      + $"已按 {fixedDanger:0.#} 处理");
            target.DangerTemp = fixedDanger;
        }
        if (target.RiskTemp > target.DangerTemp)
        {
            notes.Add($"risk_temp（{target.RiskTemp:0.#}）高于 danger_temp（{target.DangerTemp:0.#}），"
                      + "风险判据会永远不成立，已按 danger_temp 处理");
            target.RiskTemp = target.DangerTemp;
        }
        if (target.MinFrozenSeconds > target.DangerFrozenSeconds)
        {
            notes.Add($"min_frozen_s（{target.MinFrozenSeconds:0.#}）大于 danger_frozen_s"
                      + $"（{target.DangerFrozenSeconds:0.#}），危险档永远到不了，已按后者处理");
            target.MinFrozenSeconds = target.DangerFrozenSeconds;
        }
    }

    private static double D(JsonNode? node, double fallback, double lo, double hi,
                            string key, List<string> notes)
    {
        if (node is null) return fallback;
        if (!Bounds.TryToDouble(node, out var v) || !double.IsFinite(v))
        {
            notes.Add($"{key} 不是有限数字，已忽略（保持 {fallback:0.#}）");
            return fallback;
        }
        var c = Math.Clamp(v, lo, hi);
        if (Math.Abs(c - v) > 1e-9)
            notes.Add($"{key}（{v:0.#}）超出 [{lo:0.#}, {hi:0.#}]，已按 {c:0.#} 处理");
        return c;
    }

    private static int I(JsonNode? node, int fallback, int lo, int hi,
                         string key, List<string> notes)
    {
        if (node is null) return fallback;
        if (!Bounds.TryToDouble(node, out var v) || !double.IsFinite(v))
        {
            notes.Add($"{key} 不是有限数字，已忽略（保持 {fallback}）");
            return fallback;
        }
        // 先在 double 空间钳到 [lo, hi] 再取整：1e300 这类有限但荒谬的值直接转 int
        // 会溢出成 int.MinValue，再钳就被当成"用户写了最小值"（hot_rpm 从 8000 变 0，
        // 高温判据从此永不成立）。与 GuardPolicy.ClampI 同一条规矩。
        var rounded = Math.Round(v, MidpointRounding.ToEven);
        var c = (int)Math.Clamp(rounded, lo, hi);
        if (c != rounded) notes.Add($"{key}（{v:0.#}）超出 [{lo}, {hi}]，已按 {c} 处理");
        return c;
    }
}
