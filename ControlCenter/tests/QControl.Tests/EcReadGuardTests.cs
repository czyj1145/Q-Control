using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// 「哪些读命令可以发」的判定（见 <see cref="EcReadGuard"/>）。
///
/// 采集 / 报告 / 采样会按档案的 `ec.read_only` 通读一遍，而 `ec.read_only` 里
/// 同时躺着公共读（0x0200/0x0201/0x0202/0x0203）和 `0x0207`。
/// `0x0207` 原厂按 SKU 才发，没实现它的固件会让整条 ACPI EC 事务链等超时 ——
/// 2026-12-09 之前采集就是这么把未适配机型的 EC 敲死的（采集一开始就读不到数据）。
/// </summary>
public class EcReadGuardTests
{
    [Theory]
    [InlineData(0x0200)]      // status：每帧都要读的那条
    [InlineData(0x0201)]      // sku
    [InlineData(0x0202)]      // read_perf
    [InlineData(0x0203)]      // gfx
    [InlineData(0x0100)]      // backlight（不是读命令，但判定不该拦）
    public void 公共读命令无条件放行(ushort sub)
    {
        Assert.True(EcReadGuard.Allowed(sub, allowSys: false));
        Assert.True(EcReadGuard.Allowed(sub, allowSys: true));
    }

    [Fact]
    public void SYS第三路只有声明三风扇才放行()
    {
        Assert.False(EcReadGuard.Allowed(EcReadGuard.ConditionalSys, allowSys: false));
        Assert.True(EcReadGuard.Allowed(EcReadGuard.ConditionalSys, allowSys: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EC_RAM测试区永远不发(bool allowSys)
    {
        // 铁律：0x0400 连读都不读 —— allowSys 也不能把它放出来。
        Assert.False(EcReadGuard.Allowed(EcReadGuard.Forbidden, allowSys));
        Assert.Equal(0x0400, EcReadGuard.Forbidden);
    }

    [Fact]
    public void 两个常量不许互换()
    {
        // 这两个数字各自对应一条现场事故，抄错一个就是把 EC 敲死一次。
        Assert.Equal(0x0207, EcReadGuard.ConditionalSys);
        Assert.Equal(0x0400, EcReadGuard.Forbidden);
        Assert.NotEqual(EcReadGuard.ConditionalSys, EcReadGuard.Forbidden);
    }
}
