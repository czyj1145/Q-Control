namespace QControl.Hal.Msr;

/// <summary>
/// MSR 0x610（`MSR_PKG_POWER_LIMIT`）的读写 —— 通道由 <see cref="MsrAccess"/> 提供（PawnIO）。
///
/// 字段布局（Intel 公开语义，本机 0x610 = 0x0042828000DF8280 实测对得上）：
/// <code>
///   PL1 瓦数 bits 14:0   使能 15   钳制(clamp) 16   时间窗 23:17
///   PL2 瓦数 bits 46:32  使能 47   钳制(clamp) 48   时间窗 55:49
///   锁位 63（1 = 固件锁死，软件写不进去）
/// </code>
/// ⚠️ 单位不是硬编码 1/8 W：真实单位由 `MSR_PKG_POWER_INFO(0x606)` 的低 4 位给出（2^n 分之一瓦）。
///    本机 0x606 = 0xA0E03 ⇒ n = 3 ⇒ 1/8 W，和以前的硬编码一致；换机型就可能变，所以现算。
/// </summary>
public static class PkgPowerLimitMsr
{
    public const uint MsrPkgPowerLimit = 0x610;
    private const uint MsrPkgPowerInfo = 0x606;

    /// <summary>`MSR_PKG_POWER_LIMIT` 解出来的可读形态。</summary>
    public readonly record struct PkgPowerLimit(int Pl1Watts, int Pl2Watts, bool Locked, ulong Raw);

    /// <summary>
    /// 读当前功耗墙。通道不在 / 读失败 / **读到一整条 0** ⇒ null（界面整块隐藏）。
    ///
    /// ⚠️ 为什么要专门挡「全 0」这一种（2026-11-29，换机型时才会撞上）：
    ///    有些固件把 0x610 藏进 SMM 或干脆不初始化，`rdmsr` 能读到、但返回 0 ——
    ///    按位域解出来就是 PL1 0 W / PL2 0 W。那个数**不可能**是真的（PL1=0 等于不让 CPU 跑），
    ///    却会让界面摆出「PL1 0 W」和一支停在 15 W 下限的滑块，看着像这台机器真能调到 0 W。
    ///    宁可当作"读不到"，也不要显示一个假值。
    /// </summary>
    public static PkgPowerLimit? Read()
        => MsrAccess.Read(MsrPkgPowerLimit) is { } v && v != 0 ? Decode(v) : null;

    /// <summary>
    /// 功率单位分母（1 W = 多少计数）。读不到 0x606 就按 8 算（本机实测值）。
    ///
    /// ⚠️ **读成功后缓存**：单位是"这颗 CPU 的固定属性"，一秒钟读十几次没有意义
    ///    （`Read()` 每次解码都要用它，缓存省下的是一条 ioctl）。读失败**不缓存** ——
    ///    通道可能晚一点才可用，别把"当时没通道"当成"这颗 CPU 就是 1/8 W"钉死。
    /// </summary>
    private static int _divisor;

    private static int UnitDivisor()
    {
        if (_divisor != 0) return _divisor;

        if (MsrAccess.Read(MsrPkgPowerInfo) is not { } info) return 8;
        var exp = (int)(info & 0xF);
        if (exp is < 0 or > 20) return 8;

        _divisor = 1 << exp;
        return _divisor;
    }

    public static PkgPowerLimit Decode(ulong v)
    {
        var div = UnitDivisor();
        return new(
            (int)((v & 0x7FFF) / (uint)div),
            (int)(((v >> 32) & 0x7FFF) / (uint)div),
            ((v >> 63) & 1) == 1,
            v);
    }

    /// <summary>
    /// 写 PL1 / PL2（瓦特）。**只改这两个字段和它们的使能位** ——
    /// 时间窗（bit23:17 / bit55:49）与锁位原样保留：自己拼整条 MSR 会把固件设好的
    /// 时间窗抹成 0，那等于把"短时爆发"的语义也一起改了。
    ///
    /// 回包 `(ok, 读回值, 错误说明)`：ok 只代表**写后读回一致**，不猜。
    /// </summary>
    public static (bool Ok, PkgPowerLimit? Now, string? Error) Write(int pl1Watts, int pl2Watts)
    {
        if (MsrAccess.Read(MsrPkgPowerLimit) is not { } v)
            return (false, null, "MSR 0x610 读不到（PawnIO 通道不可用）");

        var now = Decode(v);
        if (now.Locked) return (false, now, "MSR 0x610 被固件锁定（bit63=1），软件写不进去");

        var div = UnitDivisor();
        const ulong Mask15 = 0x7FFF;

        var next = v;
        next &= ~Mask15;                                        // 清 PL1
        next |= ((ulong)pl1Watts * (uint)div) & Mask15;
        next |= 1UL << 15;                                      // PL1 enable
        next &= ~(Mask15 << 32);                                // 清 PL2
        next |= (((ulong)pl2Watts * (uint)div) & Mask15) << 32;
        next |= 1UL << 47;                                      // PL2 enable

        if (!MsrAccess.Write(MsrPkgPowerLimit, next))
            return (false, null, "写 MSR 0x610 被拒（模块不放行这条寄存器）");

        var after = Read();
        if (after is not { } got) return (false, null, "写后读不回来");
        if (got.Pl1Watts != pl1Watts || got.Pl2Watts != pl2Watts)
            return (false, got, $"写后读回不一致（{got.Pl1Watts}W / {got.Pl2Watts}W）");

        return (true, got, null);
    }
}
