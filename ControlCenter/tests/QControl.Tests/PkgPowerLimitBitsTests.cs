using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// MSR 0x610 的位域运算（I/O 在 Hal，这里只测位）。
///
/// 重点不是"能解出瓦数"，而是三件容易写错的事：
///   ① 使能位（bit15 / bit47）必须单独解出来 —— 它=0 时瓦数还在，但那条墙不生效；
///   ② 写瓦数时**时间窗、钳制位、使能位一个都不能动** —— 自己拼整条会把固件设的窗口抹成 0；
///   ③ 单位分母由 0x606 决定，不是恒定 8。
/// </summary>
public class PkgPowerLimitBitsTests
{
    /// <summary>按位域拼一条原始值，方便逐位核对。</summary>
    private static ulong Raw(int pl1W, int pl2W,
                             bool pl1On = true, bool pl2On = true,
                             int tau1 = 0x28, int tau2 = 0x28,
                             bool clamp1 = true, bool clamp2 = true,
                             bool locked = false, int div = 8)
        => ((ulong)pl1W * (uint)div)
           | (pl1On ? 1UL << 15 : 0)
           | (clamp1 ? 1UL << 16 : 0)
           | ((ulong)tau1 << 17)
           | (((ulong)pl2W * (uint)div) << 32)
           | (pl2On ? 1UL << 47 : 0)
           | (clamp2 ? 1UL << 48 : 0)
           | ((ulong)tau2 << 49)
           | (locked ? 1UL << 63 : 0);

    [Fact]
    public void 本机实测那条原始值解得对()
    {
        // 2026-11-28 现场读到的 0x0042828000DF8280：PL1 80 W / PL2 80 W、两条都启用、未锁
        var s = PkgPowerLimitBits.Decode(0x0042828000DF8280, 8);

        Assert.Equal(80, s.Pl1Watts);
        Assert.Equal(80, s.Pl2Watts);
        Assert.True(s.Pl1Enabled);
        Assert.True(s.Pl2Enabled);
        Assert.False(s.Locked);
    }

    [Fact]
    public void 使能位为0时瓦数照样解得出来()
    {
        // 这就是必须单独报使能位的原因：数值有、但这条墙不生效
        var s = PkgPowerLimitBits.Decode(Raw(110, 157, pl1On: false), 8);

        Assert.Equal(110, s.Pl1Watts);
        Assert.Equal(157, s.Pl2Watts);
        Assert.False(s.Pl1Enabled);
        Assert.True(s.Pl2Enabled);
    }

    [Fact]
    public void 没启用的固件墙不算实际上限()
    {
        // 寄存器里留着 110 W，但 bit15=0：CPU 不按它跑，不能拿去跟用户设的 PL1 比
        var off = PkgPowerLimitBits.Decode(Raw(110, 157, pl1On: false), 8);
        Assert.Equal(110, off.Pl1Watts);
        Assert.Null(PkgPowerLimitBits.EffectivePl1Watts(off));
        Assert.Null(PkgPowerLimitBits.EffectivePl1Watts(null));

        var on = PkgPowerLimitBits.Decode(Raw(55, 157), 8);
        Assert.Equal(55, PkgPowerLimitBits.EffectivePl1Watts(on));

        // 瓦数 0 也不能当上限（读不到 / 没初始化的防线在 Hal 那一层，这里再兜一次）
        Assert.Null(PkgPowerLimitBits.EffectivePl1Watts(
            PkgPowerLimitBits.Decode(Raw(0, 157), 8)));
    }

    [Fact]
    public void 锁位单独解出来()
        => Assert.True(PkgPowerLimitBits.Decode(Raw(35, 157, locked: true), 8).Locked);

    [Fact]
    public void 单位分母不是恒定8()
    {
        // 分母 4 的机型：240 计数 = 60 W。按 /8 解就会报 30 W
        Assert.Equal(60, PkgPowerLimitBits.Decode(Raw(60, 120, div: 4), 4).Pl1Watts);
        Assert.Equal(30, PkgPowerLimitBits.Decode(Raw(60, 120, div: 4), 8).Pl1Watts);
    }

    [Fact]
    public void 写瓦数不动时间窗钳制位和使能位()
    {
        var before = Raw(110, 157, tau1: 0x2D, tau2: 0x1E, clamp1: true, clamp2: false);
        var after = PkgPowerLimitBits.WithWatts(before, 60, 120, 8);

        var s = PkgPowerLimitBits.Decode(after, 8);
        Assert.Equal(60, s.Pl1Watts);
        Assert.Equal(120, s.Pl2Watts);
        Assert.True(s.Pl1Enabled);                  // 原样保留
        Assert.True(s.Pl2Enabled);
        Assert.Equal(0x2DUL, (after >> 17) & 0x7F); // PL1 时间窗
        Assert.Equal(0x1EUL, (after >> 49) & 0x7F); // PL2 时间窗
        Assert.Equal(1UL, (after >> 16) & 1);       // clamp1 保留
        Assert.Equal(0UL, (after >> 48) & 1);       // clamp2 保留（原来是 0 就还是 0）
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(false, false, false)]
    public void 显式启用或关闭两条墙(bool enable, bool expect1, bool expect2)
    {
        var after = PkgPowerLimitBits.WithWatts(Raw(110, 157, pl1On: false, pl2On: false), 35, 157, 8, enable);
        var s = PkgPowerLimitBits.Decode(after, 8);

        Assert.Equal(expect1, s.Pl1Enabled);
        Assert.Equal(expect2, s.Pl2Enabled);
    }

    [Fact]
    public void 不给enableWall就不碰使能位()
    {
        var after = PkgPowerLimitBits.WithWatts(Raw(110, 157, pl1On: false), 35, 157, 8, null);
        var s = PkgPowerLimitBits.Decode(after, 8);

        Assert.False(s.Pl1Enabled);     // 原来关着，写完还关着
        Assert.True(s.Pl2Enabled);
    }

    [Fact]
    public void 负数瓦数按0处理不会写坏高位()
    {
        var after = PkgPowerLimitBits.WithWatts(Raw(110, 157), -5, 157, 8);

        Assert.Equal(0, PkgPowerLimitBits.Decode(after, 8).Pl1Watts);
        Assert.Equal(157, PkgPowerLimitBits.Decode(after, 8).Pl2Watts);
        Assert.True(PkgPowerLimitBits.Decode(after, 8).Pl1Enabled);   // 使能位没被负数污染
    }

    [Fact]
    public void 解码瓦数相同但寄存器有余数时仍需写入()
    {
        // 低 15 位 563 = 70*8 + 3：解码出来是 70 W，但写 70 W 会把计数改成 560。
        // 写前记账不能拿"整数瓦数相等"当"不用写"，否则这一笔真发了 wrmsr 却没 pending。
        var raw = 563UL | (1UL << 15) | (150UL * 8 << 32) | (1UL << 47);
        var s = PkgPowerLimitBits.Decode(raw, 8);
        Assert.Equal(70, s.Pl1Watts);
        Assert.Equal(150, s.Pl2Watts);
        Assert.True(PkgPowerLimitBits.NeedsWrite(raw, 70, 150, 8, null));

        // 逐位一致（含使能位）时不用写
        var exact = Raw(70, 150);
        Assert.False(PkgPowerLimitBits.NeedsWrite(exact, 70, 150, 8, true));
        Assert.True(PkgPowerLimitBits.NeedsWrite(exact, 70, 150, 8, false));
    }

    [Fact]
    public void 写后读回核对使能位()
    {
        var on = PkgPowerLimitBits.Decode(Raw(60, 120), 8);
        var off = PkgPowerLimitBits.Decode(Raw(60, 120, pl1On: false, pl2On: false), 8);

        // 不动使能位时不核对；显式要求启用 / 关闭时必须一致。
        Assert.True(PkgPowerLimitBits.EnableBitsMatch(on, null));
        Assert.True(PkgPowerLimitBits.EnableBitsMatch(off, null));
        Assert.True(PkgPowerLimitBits.EnableBitsMatch(on, true));
        Assert.False(PkgPowerLimitBits.EnableBitsMatch(off, true));
        Assert.True(PkgPowerLimitBits.EnableBitsMatch(off, false));
        Assert.False(PkgPowerLimitBits.EnableBitsMatch(on, false));
    }

    [Fact]
    public void 编码会溢出15位字段时拒绝写入而不是截断成另一对墙()
    {
        // 本机单位 1/8 W，400 W 编码 3200 仍在 15 位内
        Assert.True(PkgPowerLimitBits.FitsField(400, 400, 8));
        // 15 位上限 32767：4096*8 = 32768 刚好溢出
        Assert.False(PkgPowerLimitBits.FitsField(4096, 157, 8));
        Assert.False(PkgPowerLimitBits.FitsField(110, 4096, 8));
        // 别的机型单位 1/512 W：125*512 = 64000 会截断成 144 W（与请求完全不同）
        Assert.False(PkgPowerLimitBits.FitsField(125, 157, 512));
        Assert.True(PkgPowerLimitBits.FitsField(63, 63, 512));
        // 分母异常时按 8 兜底，与 WithWatts / Decode 同一口径
        Assert.True(PkgPowerLimitBits.FitsField(110, 157, 0));
    }

    [Fact]
    public void MCHBAR未使能那一头的陈旧瓦数不参与配对校验()
    {
        // PL1 未启用但寄存器留着 110 W，当前有效的是 PL2 35 W：
        // 不能因为 35 < 110 就把整条动态墙当成读不到。
        var stalePl1 = PkgPowerLimitBits.Decode(Raw(110, 35, pl1On: false), 8);
        Assert.True(PkgPowerLimitBits.IsPlausibleMmio(stalePl1));

        var stalePl2 = PkgPowerLimitBits.Decode(Raw(35, 157, pl2On: false), 8);
        Assert.True(PkgPowerLimitBits.IsPlausibleMmio(stalePl2));

        // 两头都启用时仍要求 PL2 >= PL1
        Assert.False(PkgPowerLimitBits.IsPlausibleMmio(
            PkgPowerLimitBits.Decode(Raw(110, 35), 8)));
        Assert.True(PkgPowerLimitBits.IsPlausibleMmio(
            PkgPowerLimitBits.Decode(Raw(35, 157), 8)));

        // 数值越界照旧拒绝，PL2 为 0 视作未设
        Assert.False(PkgPowerLimitBits.IsPlausibleMmio(
            PkgPowerLimitBits.Decode(Raw(9, 157, pl1On: false), 8)));
        Assert.False(PkgPowerLimitBits.IsPlausibleMmio(
            PkgPowerLimitBits.Decode(Raw(110, 999, pl1On: false), 8)));
        Assert.True(PkgPowerLimitBits.IsPlausibleMmio(
            PkgPowerLimitBits.Decode(Raw(110, 0, pl1On: false), 8)));
    }
}
