namespace QControl.Core.Power;

/// <summary>
/// 「欠压（电压偏移）」的取值规则 —— 走 MSR 0x150 的 FIVR 四个平面，不是 EC、也不是电源计划。
///
/// 范围为什么是 -125 ~ 0（2026-11-28 本机实测 + 用户定，不是拍脑袋）：
///   · 本机当前 core/cache -125 mV、GT/SA -24 mV（0x150 读回来的原值）。
///     ⚠️ 那个 -125 **不是出厂默认**：是用户先前用 ThrottleStop 调的（2026-11-28 用户明确纠正），
///        出厂的原始偏移没有单独验证过 ⇒ 界面起点一律按**读回来的当前值**走，不假设 0、也不假设 -125；
///   · 上限 0 = 不偏移。**正偏移（加压）一律不给**：那是为了冲频率，代价是温度，
///     而这条产品线的散热本来就不富余；
///   · 下限 -125 mV：本机就在这一档上稳住了，更深的档位属于"换机器才谈"的区间
///     （-150 及以下一跑负载就掉盘/蓝屏），2026-11-28 用户拍定只给到 -125。
///
/// ⚠️ 步进 5 mV：1/1024 V 的量化粒度约 1 mV，5 mV 一步既不会让读数看起来"跳"，
///    也足够细（每一档 ≈ 0.5~1 ℃）。
/// </summary>
public static class CpuVoltageLimit
{
    /// <summary>允许的最深欠压（mV）。</summary>
    public const int Min = -125;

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

    // ⚠️ 2026-11-28 删掉了原来的 `IsAggressive`（判据 -150）：下限收到 -125 之后
    //    "再往下就进危险区"这句话已经不成立 —— 滑块拉到底就是允许的极限，
    //    再弹一条"要不要继续"的提醒纯属噪声。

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
