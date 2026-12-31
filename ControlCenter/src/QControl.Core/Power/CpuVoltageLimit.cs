namespace QControl.Core.Power;

/// <summary>
/// 「欠压（电压偏移）」的取值规则 —— 走 MSR 0x150 的 FIVR 四个平面，不是 EC、也不是电源计划。
///
/// 范围为什么是 -125 ~ 0（2026-11-28 本机实测 + 用户定，不是拍脑袋）：
///   · 本机当前 core/cache -125 mV、GT/SA -24 mV（0x150 读回来的原值）。
///     ⚠️ 那个 -125 **不是出厂默认**：是用户先前用 ThrottleStop 调的（2026-11-28 用户明确纠正），
///        出厂的原始偏移没有单独验证过 ⇒ 界面起点一律按**读回来的当前值**走，不假设 0、也不假设 -125；
///   · 上限 0 = 不偏移（**不发写命令**，不是把偏移写成 0）。**正偏移（加压）一律不给**：
///     那是为了冲频率，代价是温度，而这条产品线的散热本来就不富余；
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
    /// `0`（界面上叫「不偏移」）的含义是**什么都不写**，不是「把偏移写成 0」：
    /// 用户可能在 BIOS 里设过 -50 mV，或先前用 XTU / ThrottleStop 调过，固件开机时已经把
    /// 那组偏移写进 0x150。我们再发一个 0，就是把这些设定静默抹掉（电压升高、温度上去），
    /// 而 BIOS 里的设置本身没变 —— 只要软件的总开关开着，就变成每次开机清一遍。
    /// `FivrOffset` 的类注释早就写了这条规矩，写入侧以前一直把 0 当真值发下去。
    /// </para>
    ///
    /// <para>
    /// 所以：明确的负值照写，0 与"没给"一样返回 null（调用方跳过这一路，一个字节都不写）。
    /// 只有用户**显式点「复位」**（<paramref name="clear"/>=true）时，0 才作为真值写进
    /// MSR —— 那是明确的"我要清掉偏移"的动作，不是普通应用里顺手抹掉固件设定。
    /// </para>
    /// </summary>
    /// <param name="requested">用户存的 / 界面上提交的值（mV，≤0）。</param>
    /// <param name="clear">
    /// true = 用户**显式点「复位」**，0 就是要把这一路写回 0（真正的清零，不是「不偏移」）。
    /// 默认 false：普通「应用」里的 0 仍然一个字节都不发，保住 BIOS / XTU / TS 的既有偏移。
    /// </param>
    public static int? ResolveWrite(int? requested, bool clear = false)
    {
        if (requested is not { } want) return null;      // 没给 = 不动
        var v = Clamp(want);
        return clear ? v : v == 0 ? null : v;             // 不偏移 = 什么都不写；显式复位才把 0 真写下去
    }

    /// <summary>
    /// 目标值与当前读回值是否已经算同一档（±1 mV 量化容差，与 `FivrOffset.Write` 的写后读回校验同一口径）。
    ///
    /// <para>
    /// 给写入侧做"值已经在位就不再重复写"的判据：再发一遍写命令没有任何收益，而功耗墙被固件
    /// 锁住时自动重试每 30 秒来一趟，会把六路欠压原样重写一遍。
    /// </para>
    /// <para>
    /// ⚠️ 读不到当前值（null）一律当"不在位" —— 宁可多写一次，也不能把未知当成一致。
    /// </para>
    /// </summary>
    public static bool AlreadyAt(int? currentMv, int targetMv)
        => currentMv is { } c && Math.Abs(c - targetMv) <= 1;

    /// <summary>
    /// 硬件里这一路的现状，是不是**本程序自己写进去的**（切套清残留的判据）。
    ///
    /// <para>
    /// 背景：切到「不偏移」的套时，上一套由我们写进 0x150 的负偏移会残留 —— 「0 = 不写」
    /// 挡住了它。但那条规矩（2026-12-13）保护的是 BIOS / XTU / ThrottleStop 的设定，不是
    /// 我们自己的写入。判据：硬件当前读回值与已确认提交记录（<c>CpuPowerBoot</c> 的
    /// Committed）一致（±1 mV，同 <see cref="AlreadyAt"/> 容差）⇒ 现状就是我们写的，
    /// 切套时把它真的写 0 清掉；对不上（外部设定、读不到、我们没写过）一律 false，
    /// 维持「不写」，不抹外部设定。
    /// </para>
    /// </summary>
    public static bool OwnedResidue(int? currentMv, int? committedMv)
        => currentMv is { } c && committedMv is { } m && Math.Abs(c - m) <= 1;

    /// <summary>界面上的值文案（`-125 mV`；0 说成「不偏移」更好懂）。</summary>
    public static string Label(int milliVolts)
        => milliVolts == 0
            ? "不偏移"
            : milliVolts.ToString(System.Globalization.CultureInfo.InvariantCulture) + " mV";

    // ⚠️ 2026-11-28 删掉了原来的 `IsAggressive`（判据 -150）：下限收到 -125 之后
    //    "再往下就进危险区"这句话已经不成立 —— 滑块拉到底就是允许的极限，
    //    再弹一条"要不要继续"的提醒纯属噪声。
}
