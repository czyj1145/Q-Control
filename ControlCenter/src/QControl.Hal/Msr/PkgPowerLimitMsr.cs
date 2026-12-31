using QControl.Core.Power;

namespace QControl.Hal.Msr;

/// <summary>
/// MSR 0x610（`MSR_PKG_POWER_LIMIT`）的 I/O —— 通道由 <see cref="MsrAccess"/> 提供（PawnIO）。
/// 位域运算全在 <see cref="PkgPowerLimitBits"/>（Core，有单测），这里只管"读一条 / 写一条 + 读回校验"。
///
/// ⚠️ 单位不是硬编码 1/8 W：真实分母由 `MSR_PKG_POWER_INFO(0x606)` 的低 4 位给出（2^n 分之一瓦）。
///    本机 0x606 = 0xA0E03 ⇒ n = 3 ⇒ 1/8 W；换机型可能变，所以现算（<see cref="UnitDivisor"/>，读成功即缓存）。
/// </summary>
public static class PkgPowerLimitMsr
{
    public const uint MsrPkgPowerLimit = PkgPowerLimitBits.MsrAddress;
    private const uint MsrPkgPowerInfo = 0x606;

    /// <summary>
    /// 读当前功耗墙。通道不在 / 读失败 / **读到一整条 0** ⇒ null（界面整块隐藏）。
    ///
    /// ⚠️ 为什么要专门挡「全 0」这一种（2026-11-29，换机型时才会撞上）：
    ///    有些固件把 0x610 藏进 SMM 或干脆不初始化，`rdmsr` 能读到、但返回 0 ——
    ///    按位域解出来就是 PL1 0 W / PL2 0 W。那个数**不可能**是真的（PL1=0 等于不让 CPU 跑），
    ///    却会让界面摆出「PL1 0 W」和一支停在 15 W 下限的滑块，看着像这台机器真能调到 0 W。
    ///    宁可当作"读不到"，也不要显示一个假值。
    /// </summary>
    public static PkgPowerLimitState? Read()
        => MsrAccess.Read(MsrPkgPowerLimit) is { } v && v != 0
            ? PkgPowerLimitBits.Decode(v, UnitDivisor())
            : null;

    /// <summary>
    /// 功率单位分母（1 W = 多少计数）。读不到 0x606 就按 8 算（本机实测值）。
    ///
    /// ⚠️ **读成功后缓存**：单位是"这颗 CPU 的固定属性"，一秒钟读十几次没有意义
    ///    （`Read()` 每次解码都要用它，缓存省下的是一条 ioctl）。读失败**不缓存** ——
    ///    通道可能晚一点才可用，别把"当时没通道"当成"这颗 CPU 就是 1/8 W"钉死。
    /// </summary>
    private static int _divisor;

    /// <summary>
    /// 功率单位分母（公开版）：MCHBAR 那份 PL 与 MSR 同一位域、同一单位，
    /// <see cref="MchBarPowerLimit"/> 解码时直接复用，别各读一遍 0x606。
    /// </summary>
    public static int Unit => UnitDivisor();

    private static int UnitDivisor()
    {
        if (_divisor != 0) return _divisor;

        if (MsrAccess.Read(MsrPkgPowerInfo) is not { } info) return 8;
        var exp = (int)(info & 0xF);
        if (exp is < 0 or > 20) return 8;

        _divisor = 1 << exp;
        return _divisor;
    }

    /// <summary>
    /// 目标（瓦数与使能位）与寄存器现值逐位一致 ⇒ 不用发 wrmsr。
    /// <see cref="Write"/> 与调用方的"写前记账"判据共用这一条，避免一边判定不用写、一边真发了写。
    /// </summary>
    public static bool NeedsWrite(PkgPowerLimitState now, int pl1Watts, int pl2Watts,
                                  bool? enableWall = null)
        => PkgPowerLimitBits.NeedsWrite(now.Raw, pl1Watts, pl2Watts, UnitDivisor(), enableWall);

    /// <summary>
    /// 写 PL1 / PL2（瓦特）。**只改这两条瓦数** —— 使能位、钳制位、时间窗、锁位原样保留
    /// （见 <see cref="PkgPowerLimitBits.WithWatts"/> 的说明）。
    ///
    /// <param name="enableWall">true = 顺手把两条墙的使能位置 1（界面"应用"用：用户就是要它生效）；
    /// false = 置 0；null（默认）= 不动。自动重放（切档 / TS 收回 / 恢复出厂）一律 null ——
    /// 那些动作只是"把值交回去"，不该顺手改变固件的启用状态。</param>
    /// 回包 `(ok, 读回值, 错误说明)`：ok 只代表**写后读回一致**，不猜。
    /// </summary>
    public static (bool Ok, PkgPowerLimitState? Now, string? Error) Write(
        int pl1Watts, int pl2Watts, bool? enableWall = null)
    {
        if (MsrAccess.Read(MsrPkgPowerLimit) is not { } v)
            return (false, null, "MSR 0x610 读不到（PawnIO 通道不可用）");

        var div = UnitDivisor();
        var now = PkgPowerLimitBits.Decode(v, div);
        if (now.Locked) return (false, now, "MSR 0x610 被固件锁定（bit63=1），软件写不进去");

        // 编码会溢出 15 位字段时绝不能发 wrmsr：截断后写进 0x610 的是另一对墙，
        // 而读回校验拿目标瓦数比又未必能发现「恰好解出同样整数」的错值。
        if (!PkgPowerLimitBits.FitsField(pl1Watts, pl2Watts, div))
            return (false, now, $"目标 {pl1Watts} / {pl2Watts} W 超出 MSR 0x610 的 15 位字段（单位 1/{div} W），拒绝写入");

        // 目标值与寄存器现值逐位相同（瓦数、使能位都没变）⇒ 不再发一次 wrmsr：
        // 读回就是现值，直接按成功返回。重放同一套配置、或重复点「应用」时省一次写。
        // 判据与调用方（SetCpuLimit 的写前记账）共用同一个 NeedsWrite，别各算各的。
        if (!NeedsWrite(now, pl1Watts, pl2Watts, enableWall)) return (true, now, null);

        var next = PkgPowerLimitBits.WithWatts(v, pl1Watts, pl2Watts, div, enableWall);

        if (!MsrAccess.Write(MsrPkgPowerLimit, next))
            return (false, null, "写 MSR 0x610 被拒（模块不放行这条寄存器）");

        var after = Read();
        if (after is not { } got) return (false, null, "写后读不回来");
        if (got.Pl1Watts != pl1Watts || got.Pl2Watts != pl2Watts
            || !PkgPowerLimitBits.EnableBitsMatch(got, enableWall))
            return (false, got, $"写后读回不一致（{got.Pl1Watts}W / {got.Pl2Watts}W"
                                + (enableWall is null ? "" : $"，使能 {got.Pl1Enabled}/{got.Pl2Enabled}") + "）");

        return (true, got, null);
    }
}
