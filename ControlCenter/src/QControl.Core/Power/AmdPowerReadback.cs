namespace QControl.Core.Power;

/// <summary>
/// AMD 功耗配置**应用后**的读回判据（纯逻辑，不碰硬件）。
///
/// 旧口径是「第一次读到目标值就算成功」；那分不出三种情况：一直没生效、刚刚写上还没稳、
/// 写上之后被别的控制源又改回去。`DragonRangePpt.Evaluate` 已经是「连续两次稳定」的口径，
/// 但它只比 Fast/Slow，且是给诊断用的。这里单列一条给应用路径用：**三项同时命中、
/// 最后一次命中之前不允许出现回变、末两次连续命中才算成功**。
///
/// 成功只代表「SMU 表里的限值是我们设的那三项」，不代表负载下的实际功耗 —— 文案里照实说。
/// </summary>
public static class AmdPowerReadback
{
    public static (bool Ok, string Message) Apply(AmdCpuProfile target, IReadOnlyList<DragonRangePpt> samples)
    {
        if (samples.Count == 0) return (false, "没有拿到任何 SMU 读回值。");

        var last = samples[^1];
        var detail = $"请求 {target.Summary()}。末次读回 {last.Describe()}。";

        static bool Hit(AmdCpuProfile t, DragonRangePpt s)
            => s.Matches(t.SplW, t.SpptW, t.FpptW);

        if (!samples.Any(s => Hit(target, s)))
            return (false, detail + "未观察到三项同时达到目标值，无法确认已生效。");

        var seen = false;
        foreach (var s in samples)
        {
            if (Hit(target, s)) { seen = true; continue; }
            if (seen)
                return (false, detail + "读到目标值后限值又发生变化，可能有其他控制源覆盖，来源未确定。");
        }

        if (samples.Count < 2 || !Hit(target, samples[^1]) || !Hit(target, samples[^2]))
            return (false, detail + "曾读到目标值，但还没有连续两次稳定读回。");

        return (true, detail + "连续两次读回匹配。实际限功耗效果需在负载下验证。");
    }
}
