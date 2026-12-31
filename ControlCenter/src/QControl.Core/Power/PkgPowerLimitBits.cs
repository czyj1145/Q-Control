namespace QControl.Core.Power;

/// <summary>`MSR_PKG_POWER_LIMIT`(0x610) 解出来的可读形态。</summary>
/// <param name="Pl1Enabled">bit15：1 = PL1 这条墙生效。0 的时候瓦数照样有值，但 CPU 不按它限功率。</param>
/// <param name="Pl2Enabled">bit47：同上，PL2。</param>
public readonly record struct PkgPowerLimitState(
    int Pl1Watts, int Pl2Watts,
    bool Pl1Enabled, bool Pl2Enabled,
    bool Locked, ulong Raw);

/// <summary>
/// MSR 0x610 的**纯位域逻辑** —— I/O 在 Hal（`PkgPowerLimitMsr`），这里只做位运算，好写单测。
///
/// 字段布局（Intel SDM，本机 0x610 = 0x0042828000DF8280 实测对得上）：
/// <code>
///   PL1 瓦数 bits 14:0   使能 15   钳制(clamp) 16   时间窗 23:17
///   PL2 瓦数 bits 46:32  使能 47   钳制(clamp) 48   时间窗 55:49
///   锁位 63（1 = 固件锁死，软件写不进去）
/// </code>
///
/// ⚠️ **使能位必须解出来**（2026-11-29）：它=0 时这条墙不生效，而瓦数字段里照样留着上一次的值。
///    只报瓦数就会出现"界面写着 110 W、CPU 实际不按它限"这种看着有数、其实没用的状态。
///    我们对它的口径是：**只显示、不替用户改** —— 写值时不强制置 1（见 <see cref="WithWatts"/>），
///    界面标出"未启用"，要不要启用是用户/固件的事。
/// ⚠️ **单位不是硬编码 1/8 W**：真实分母由 `MSR_PKG_POWER_INFO(0x606)` 的低 4 位给（2^n 分之一瓦），
///    由调用方读出来传进来。本机 n=3 ⇒ 8。
/// </summary>
public static class PkgPowerLimitBits
{
    /// <summary>寄存器地址（读写在 Hal）。</summary>
    public const uint MsrAddress = 0x610;

    private const ulong Mask15 = 0x7FFF;
    private const int Pl1EnableBit = 15;
    private const int Pl2Shift = 32;
    private const int Pl2EnableBit = 47;
    private const int LockBit = 63;

    /// <summary>解一条原始值。<paramref name="unitDivisor"/> ≤ 0 时按 8（本机实测值）兜底。</summary>
    public static PkgPowerLimitState Decode(ulong raw, int unitDivisor)
    {
        var div = unitDivisor > 0 ? unitDivisor : 8;
        return new PkgPowerLimitState(
            (int)((raw & Mask15) / (uint)div),
            (int)(((raw >> Pl2Shift) & Mask15) / (uint)div),
            ((raw >> Pl1EnableBit) & 1) == 1,
            ((raw >> Pl2EnableBit) & 1) == 1,
            ((raw >> LockBit) & 1) == 1,
            raw);
    }

    /// <summary>
    /// 真正生效的 PL1 瓦数：使能位关着时瓦数还在寄存器里，但 CPU 不按它限功率，
    /// 对外不能拿它当"实际上限"（否则会报出一条假的「CPU 实际按 X W 跑」）。
    /// 读不到 / 没启用 / 瓦数为 0 一律返回 null。
    /// </summary>
    public static int? EffectivePl1Watts(PkgPowerLimitState? state)
        => state is { Pl1Enabled: true, Pl1Watts: > 0 } s ? s.Pl1Watts : null;

    /// <summary>
    /// 只改两条瓦数，**其余位一个不动**：使能位、钳制位、时间窗、锁位都保留原样。
    ///
    /// ⚠️ 为什么这次不再强制置使能位（2026-11-29 改）：以前每次写都置 bit15/bit47=1，
    ///    等于"顺手把固件关掉的墙打开"。想启用请显式用 <paramref name="enableWall"/>。
    /// ⚠️ 时间窗尤其不能动：自己拼整条 MSR 会把固件设的窗口抹成 0，那等于改了"短时爆发"的语义。
    /// </summary>
    public static ulong WithWatts(ulong raw, int pl1Watts, int pl2Watts, int unitDivisor,
                                  bool? enableWall = null)
    {
        var div = unitDivisor > 0 ? unitDivisor : 8;
        var w1 = (ulong)Math.Max(0, pl1Watts) * (ulong)div;
        var w2 = (ulong)Math.Max(0, pl2Watts) * (ulong)div;

        var next = raw & ~Mask15;
        next |= w1 & Mask15;

        next &= ~(Mask15 << Pl2Shift);
        next |= (w2 & Mask15) << Pl2Shift;

        if (enableWall is { } on)
        {
            if (on)
            {
                next |= 1UL << Pl1EnableBit;
                next |= 1UL << Pl2EnableBit;
            }
            else
            {
                next &= ~(1UL << Pl1EnableBit);
                next &= ~(1UL << Pl2EnableBit);
            }
        }

        return next;
    }

    /// <summary>
    /// 目标瓦数按 <paramref name="unitDivisor"/> 编码后能否完整放进 15 位瓦数字段。
    ///
    /// <para>
    /// <see cref="WithWatts"/> 用 <c>w1 &amp; Mask15</c> 截断；单位分母较大时（例如 0x606 给出
    /// 1/512 W），400 W × 512 会溢出 15 位被截成另一个完全不同的墙。写之前必须过这一关，
    /// 宁可拒绝写入，也不能发一条会变成别的值的 wrmsr。
    /// </para>
    /// </summary>
    public static bool FitsField(int pl1Watts, int pl2Watts, int unitDivisor)
    {
        var div = unitDivisor > 0 ? unitDivisor : 8;
        return (ulong)Math.Max(0, pl1Watts) * (ulong)div <= Mask15
               && (ulong)Math.Max(0, pl2Watts) * (ulong)div <= Mask15;
    }

    /// <summary>
    /// 目标（瓦数 + 使能位）与寄存器现值是否已经逐位一致。
    ///
    /// ⚠️ 不能拿解出来的整数瓦数比较：分母不是 1 时，寄存器低 15 位可能不是 unitDivisor 的整数倍，
    ///    解码后瓦数相同、但写下去仍会改动寄存器。调用方若据此判断"不用写"，就会漏掉写前记账。
    /// </summary>
    public static bool NeedsWrite(ulong raw, int pl1Watts, int pl2Watts, int unitDivisor,
                                  bool? enableWall = null)
        => WithWatts(raw, pl1Watts, pl2Watts, unitDivisor, enableWall) != raw;

    /// <summary>
    /// MCHBAR `0x59A0` 那份 PL 的合理性判据：每一头各自在合理范围（PL2 允许 0 = 未设），
    /// **只有两头都使能时**才要求 PL2 ≥ PL1。
    ///
    /// 使能位为 0 时寄存器里留着上一次的陈旧瓦数，它并不生效；拿它参与配对会把当前有效的
    /// 动态墙整条误杀（例如 PL1 未使能留着 110、PL2 使能 35 ⇒ 原本判成"读不到"）。
    /// </summary>
    public static bool IsPlausibleMmio(PkgPowerLimitState st)
    {
        var okPl1 = st.Pl1Watts is >= CpuPowerLimit.Pl1Min and <= CpuPowerLimit.HardMax;
        var okPl2 = st.Pl2Watts == 0
                    || st.Pl2Watts is >= CpuPowerLimit.Pl2Min and <= CpuPowerLimit.HardMax;
        if (!okPl1 || !okPl2) return false;
        return !st.Pl1Enabled || !st.Pl2Enabled || st.Pl2Watts == 0
               || st.Pl2Watts >= st.Pl1Watts;
    }

    /// <summary>
    /// 写后读回时核对使能位：显式请求过启用 / 关闭，固件却把 bit15 / bit47 改回原样 ⇒ 算写失败。
    /// <paramref name="enableWall"/> 为 null 表示"不动使能位"，不核对。
    /// </summary>
    public static bool EnableBitsMatch(PkgPowerLimitState state, bool? enableWall)
        => enableWall is null || (state.Pl1Enabled == enableWall && state.Pl2Enabled == enableWall);
}
