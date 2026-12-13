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

    /// <summary>
    /// 配置里的值 → **真正该写进 MSR 0x150 的值**。
    ///
    /// <para>
    /// `0` 的含义是「不叠加我们的偏移」，**不是**「把偏移清成 0」—— 这两件事在硬件上完全不同：
    /// 用户可能在 BIOS 里已经设了 -50 mV（或先前用 XTU / ThrottleStop 设过），固件开机时把那组
    /// 偏移写进 0x150；我们再写一个 0，就等于把别人的欠压静默抹掉（电压升高、温度上去，
    /// 用户只会觉得"开了你们的软件就变热了"）。`FivrOffset` 的类注释早就写了这条规矩，
    /// 但写入侧一直把 0 当真值发下去。
    /// </para>
    ///
    /// <para>
    /// 所以：0 一律落成**本次开机的固件基线** <paramref name="firmwareMv"/>（见
    /// `CpuPowerBoot.CaptureFirmwareOffsets`）；基线不知道（没采到 / 读到空）⇒ 返回 null，
    /// 这一路**不动** —— 宁可"不偏移"暂时等于当前值，也不去猜该写什么。
    /// </para>
    /// </summary>
    /// <param name="requested">用户存的 / 界面上提交的值（mV，≤0）。</param>
    /// <param name="firmwareMv">本次开机第一次读到的该路偏移（= 固件/BIOS 的值）；null = 不知道。</param>
    public static int? ResolveWrite(int? requested, int? firmwareMv)
    {
        if (requested is not { } want) return null;      // 没给 = 不动
        var v = Clamp(want);
        if (v != 0) return v;                            // 明确的欠压：照写
        return firmwareMv is { } fw ? Clamp(fw) : null;   // 不偏移：回到固件基线，不知道就不动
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
