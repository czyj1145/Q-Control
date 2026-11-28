namespace QControl.Core.Power;

/// <summary>
/// 「CPU 功耗墙」的取值规则 —— 这次是真的 PL1/PL2（MSR 0x610）。
///
/// 与 <see cref="CpuTuning"/> 的分工：那个是"没有 ring0 通道时"的降级手段
/// （Turbo 开关 + 能效偏好），本类是拿到 MSR 通道（PawnIO 的 IntelMSR 模块）后的正路。
///
/// 范围怎么定的（本机 i9-13900HX 实测数据，不是拍脑袋）：
///   · PL1 三档实测 办公 35W / 游戏 55W / 狂暴 110W ⇒ 上限给到 125W 留一点余量；
///   · PL2 固件常年 157W ⇒ 上限 175W；
///   · 下限 15W：再低 CPU 连基础频率都撑不住，滑到那儿只会让人以为机器坏了。
/// ⚠️ 写高了不会烧（有 Tjmax 会自己降频），但会立刻撞温度墙然后频率乱跳，
///    所以界面文案里要如实写"超过机身散热能力就会降频"。
/// </summary>
public static class CpuPowerLimit
{
    public const int Pl1Min = 15;
    public const int Pl1Max = 125;
    public const int Pl2Min = 15;
    public const int Pl2Max = 175;

    /// <summary>滑块步进（与界面 TickFrequency 对齐）。</summary>
    public const int Step = 5;

    public static int ClampPl1(int watts) => Clamp(watts, Pl1Min, Pl1Max);

    public static int ClampPl2(int watts) => Clamp(watts, Pl2Min, Pl2Max);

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

    /// <summary>界面上的值文案（`80 W`）。</summary>
    public static string Label(int watts)
        => watts.ToString(System.Globalization.CultureInfo.InvariantCulture) + " W";

    /// <summary>
    /// 两个墙的合理性检查：PL2 低于 PL1 时 Intel 会按 PL1 跑，
    /// 用户看到的"两个值"就有一半是摆设 —— 界面上要提示，但**不强行改用户的输入**。
    /// </summary>
    public static bool Pl2BelowPl1(int pl1Watts, int pl2Watts) => pl2Watts < pl1Watts;
}
