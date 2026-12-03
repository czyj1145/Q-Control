namespace QControl.Core.Power;

/// <summary>
/// 「CPU 功耗墙」的取值规则 —— 这次是真的 PL1/PL2（MSR 0x610）。
///
/// 进得来只有一条路：PawnIO 的 IntelMSR 模块（用户态直接写 MSR 一律 STATUS_DEBUGGER_INACTIVE）。
/// ⚠️ 2026-11-29 起"没有 ring0 通道时的降级手段"（电源计划的 Turbo 开关 + 能效偏好）已整块删除。
///
/// 三层边界，**别混成一个数**（2026-11-29 重构，为的是"换机型也能正常调"）：
///   · <see cref="Pl1Max"/> / <see cref="Pl2Max"/> = **界面默认范围**，按本机 i9-13900HX 定的
///     （PL1 三档实测 35/55/110 ⇒ 上限 125 留余量；PL2 固件 157 ⇒ 上限 175）。
///     别的机型原生墙可能更大，所以真正的上限是 `max(默认, 当前值)` —— 见
///     <see cref="ClampPl1(int, int)"/>：**读到多少就能调到多少**，不会把 200 W 的机器压到 175。
///   · <see cref="HardMax"/> = **硬顶**，只防"手改配置里写个天文数字"，不代表机器承受得了。
///     配置解析（<see cref="ParsePl1"/>）用它，不用界面默认范围 —— 否则别的机型的 200 W
///     存一次就被静默改成 175，用户看到的是"我设的值自己变了"。
///   · <see cref="Pl1Min"/> / <see cref="Pl2Min"/> = 下限 15 W：再低 CPU 连基础频率都撑不住。
///
/// ⚠️ 三档的**原厂值**这里没有，也不该有（2026-11-29 用户定：0x610 里根本没有三档表，
///    原厂软件也不写功耗墙 ⇒ 那几个数没有可信出处）。所以「恢复默认 / 恢复出厂 / 切到没配过的档」
///    一律不动功耗墙，只把六路欠压归零，并在界面与日志里说清。
/// ⚠️ 写高了不会烧（有 Tjmax 会自己降频），但会立刻撞温度墙然后频率乱跳，
///    所以界面文案里要如实写"超过机身散热能力就会降频"。
/// </summary>
public static class CpuPowerLimit
{
    public const int Pl1Min = 15;
    public const int Pl1Max = 125;
    public const int Pl2Min = 15;
    public const int Pl2Max = 175;

    /// <summary>硬顶（W）：配置解析的物理上限，防手改出天文数字。**不是**散热能力。</summary>
    public const int HardMax = 400;

    /// <summary>滑块步进（与界面 TickFrequency 对齐）。</summary>
    public const int Step = 5;

    /// <summary>
    /// 钳到 `[15, max(默认上限, 当前值)]`。
    ///
    /// <paramref name="currentWatts"/> = **这一刻从 MSR 读到的值**（读不到给 0）。
    /// 为什么必须传它：别的机型原厂 PL2 可能就是 200 W，只用固定的 175 当上限的话，
    /// 用户"什么都不改、点一下应用"也会把 200 改成 175 —— 那是偷改固件设定。
    /// </summary>
    public static int ClampPl1(int watts, int currentWatts = 0)
        => Clamp(watts, Pl1Min, Math.Max(Pl1Max, currentWatts));

    public static int ClampPl2(int watts, int currentWatts = 0)
        => Clamp(watts, Pl2Min, Math.Max(Pl2Max, currentWatts));

    /// <summary>
    /// 只钳边界，**不做步进对齐**。理由：固件默认的 PL2 是 157W，不是 5 的倍数 ——
    /// 一对齐，界面一进页就把 157 显示成 155（甚至回写 155），等于一打开就偷改了固件设定。
    /// 5W 的步进交给滑块自己的 TickFrequency 就够。
    /// </summary>
    private static int Clamp(int watts, int lo, int hi)
    {
        if (watts <= lo) return lo;
        if (watts >= hi) return hi;
        return watts;
    }

    /// <summary>解析配置里存过的墙：只防硬顶（<see cref="HardMax"/>），不套界面默认范围。</summary>
    public static int ParsePl1(int watts) => Clamp(watts, Pl1Min, HardMax);

    public static int ParsePl2(int watts) => Clamp(watts, Pl2Min, HardMax);

    /// <summary>界面上的值文案（`80 W`）。</summary>
    public static string Label(int watts)
        => watts.ToString(System.Globalization.CultureInfo.InvariantCulture) + " W";

    /// <summary>
    /// 两个墙的合理性检查：PL2 低于 PL1 时 Intel 会按 PL1 跑，
    /// 用户看到的"两个值"就有一半是摆设。
    /// ⚠️ 2026-11-29 用户定：不能只提示 —— 界面挡住「应用」，写入通道也拒绝这一对值。
    ///    但**不擅自改用户的输入**（不把 PL2 抬到 PL1），由用户自己决定调哪一头。
    /// </summary>
    public static bool Pl2BelowPl1(int pl1Watts, int pl2Watts) => pl2Watts < pl1Watts;

    /// <summary>
    /// 非法配对的统一回执：界面提示与写入拒绝共用同一句话。
    /// null = 这一对合法（相等也合法）。
    /// </summary>
    public static string? PairError(int pl1Watts, int pl2Watts)
        => Pl2BelowPl1(pl1Watts, pl2Watts)
            ? $"PL2（{pl2Watts} W）低于 PL1（{pl1Watts} W）：CPU 会按 PL1 跑，PL2 不会生效；请把 PL2 调到不低于 PL1。"
            : null;

    /// <summary>
    /// 界面「应用」时判断功耗墙这一对有没有被用户**真正改过**。
    ///
    /// 基线缺项（null = 这套配置还没存过那一头）= 跟随固件 ⇒ 不提交。
    /// 配置没值时滑块停在它自己的 Minimum（15W），那是控件默认值，不是用户的选择；
    /// 拿它当改动发出去，新机型上只是改个欠压就会把 CPU 功耗墙写成 15W（2026-12-03）。
    /// 两头都得有基线才认这次改动 —— 只存了一头的配置同样不能把另一头的默认值写进去。
    /// </summary>
    public static bool WallsChanged(int? basePl1, int? basePl2, int shownPl1, int shownPl2)
        => basePl1 is { } b1 && basePl2 is { } b2
           && (b1 != shownPl1 || b2 != shownPl2);
}
