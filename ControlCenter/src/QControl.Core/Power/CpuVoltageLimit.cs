namespace QControl.Core.Power;

/// <summary>
/// 「欠压（电压偏移）」的取值规则 —— 走 MSR 0x150 的 FIVR 四个平面，不是 EC、也不是电源计划。
///
/// 范围为什么是 -200 ~ 0（2026-11-28 本机实测，不是拍脑袋）：
///   · 本机当前 core/cache -125 mV、GT/SA -24 mV（0x150 读回来的原值）。
///     ⚠️ 那个 -125 **不是出厂默认**：是用户先前用 ThrottleStop 调的（2026-11-28 用户明确纠正），
///        出厂的原始偏移没有单独验证过 ⇒ 界面起点一律按**读回来的当前值**走，不假设 0、也不假设 -125；
///   · 上限 0 = 不偏移。**正偏移（加压）一律不给**：那是为了冲频率，代价是温度，
///     而这条产品线的散热本来就不富余；
///   · 下限 -200 mV：再往下基本是笔记本一跑负载就掉盘/蓝屏，界面上也不该摆得出来。
///
/// ⚠️ 步进 5 mV：1/1024 V 的量化粒度约 1 mV，5 mV 一步既不会让读数看起来"跳"，
///    也足够细（每一档 ≈ 0.5~1 ℃）。
/// </summary>
public static class CpuVoltageLimit
{
    /// <summary>允许的最深欠压（mV）。</summary>
    public const int Min = -200;

    /// <summary>上限 = 不偏移。加压不给。</summary>
    public const int Max = 0;

    /// <summary>滑块步进（与界面 TickFrequency 对齐）。</summary>
    public const int Step = 5;

    public static int Clamp(int milliVolts)
    {
        if (milliVolts <= Min) return Min;
        if (milliVolts >= Max) return Max;
        return milliVolts;
    }

    /// <summary>界面上的值文案（`-125 mV`；0 说成「不偏移」更好懂）。</summary>
    public static string Label(int milliVolts)
        => milliVolts == 0
            ? "不偏移"
            : milliVolts.ToString(System.Globalization.CultureInfo.InvariantCulture) + " mV";

    /// <summary>
    /// 「再往下压」是否已经贴到危险区 —— 只用来给界面加一句提醒，**不拦写入**。
    /// 判据取 -150：本机当前已经在 -125 上稳住了，再压 25 mV 以上就进入了"看体质"的区间。
    /// </summary>
    public static bool IsAggressive(int milliVolts) => milliVolts < -150;

    /// <summary>平面中文名（界面行标签 + 提示文案共用一处，改文案只改这里）。</summary>
    public static string PlaneLabel(string plane) => plane switch
    {
        "core" => "核心（Core）",
        "cache" => "缓存（Ring）",
        "gt" => "核显（GT）",
        "sa" => "SA（System Agent）",
        _ => plane,
    };
}
