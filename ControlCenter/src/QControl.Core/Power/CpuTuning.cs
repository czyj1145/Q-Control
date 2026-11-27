namespace QControl.Core.Power;

/// <summary>
/// 「CPU 功耗调节」的取值规则。**两项都不是 PL1/PL2**。
///
/// 背景（2026-11-26 本机 i9-13900HX 实测，别凭直觉改回去）：
///   · PL1/PL2 在 `MSR 0x610`，用户态调用 `NtSystemDebugControl` 恒返回
///     `STATUS_DEBUGGER_INACTIVE`（0xC0000354）⇒ 不装内核驱动就写不进去。
///   · 电源计划的「最大处理器状态」（`PROCTHROTTLEMAX`）看着是最像的替身，
///     写入成功、读回一致，但**实际不生效** —— Intel HWP（Speed Shift）让 CPU
///     自己按 EPP 决定频率，OS 那个百分比没映射进 HWP 请求。实测设 30% 满负载
///     仍跑 171~186%（≈3.9GHz / 80W），等于什么都没做。
///
/// 真正管用的是这两项（都由 Windows 官方接口落地，不需要驱动）：
///   · **Turbo Boost** → `PERFBOOSTMODE`：0 = 禁用，2 = Aggressive（本机默认）。
///     实测 80W → 20W，频率封在基础频率（2.1GHz / 96%）。
///   · **能效偏好** → `PERFEPP` 0~100（默认 33）：越大约省电。软调，
///     实测 80W → 50~70W 且波动大 —— 别在界面上把它说成"上限"。
/// </summary>
public static class CpuTuning
{
    /// <summary>禁用 Turbo 时写入 `PERFBOOSTMODE` 的值（0 = Disabled）。</summary>
    public const int BoostOff = 0;

    /// <summary>
    /// 重新启用时写回的值 = **2（Aggressive）**，不是 1（Enabled）。
    /// 本机四条电源计划的默认都是 2，写 1 等于悄悄给用户改了策略。
    /// </summary>
    public const int BoostOn = 2;

    public const int EppMin = 0;
    public const int EppMax = 100;

    /// <summary>本机四条计划的默认 EPP。**33 不是 5 的倍数** —— 所以这里不做步进对齐：
    /// 一对齐，界面进页就会把 33 钳成 30，等于一打开就偷偷改了用户的设置。</summary>
    public const int EppDefault = 33;

    /// <summary>EPP 钳到 [0,100]。步进交给滑块（1 格 1 点），这里只兜住越界。</summary>
    public static int ClampEpp(int value)
    {
        if (value <= EppMin) return EppMin;
        if (value >= EppMax) return EppMax;
        return value;
    }

    /// <summary>
    /// `PERFBOOSTMODE` → 开关状态。0 = 关；1/2/3/4/5/6 = 开；null = 读不到。
    /// 判据用 `> 0` 而不是 `== 2`：用户可能本来用的是 1（Enabled）或 3（Efficient）。
    /// </summary>
    public static bool? IsBoostOn(int? boostMode)
        => boostMode is null ? null : boostMode.Value > 0;

    /// <summary>开关 → 要写入 `PERFBOOSTMODE` 的值。</summary>
    public static int BoostValue(bool on) => on ? BoostOn : BoostOff;

    /// <summary>EPP 的界面文案：正好是默认值 33 时标出来，让"改过没改过"一眼可辨。</summary>
    public static string EppLabel(int epp)
    {
        var v = ClampEpp(epp);
        return v == EppDefault ? $"{v}（默认）" : v.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }
}
