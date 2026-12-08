using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// `0x0207` 发放判据（见 <see cref="SysReadPolicy"/>）。
///
/// 2026-12-08 定：**只有「这台机器被证明有三风扇」才发** —— 本机可信（档案验过 ∧
/// 型号名命中 `calibrated_for`，或档案来自一键采集）∧ 档案自己声明三风扇。
/// 同模具的双风扇机一条都不发；靠 SKU 判上来的三路也不发（SKU 只说产线档位，
/// 说不出这台有第三颗风扇）。
/// </summary>
public class SysReadPolicyTests
{
    private static bool Read(bool trusted = true, bool three = true,
                             bool cmd = true, bool layout = true)
        => SysReadPolicy.ShouldRead(trusted, three, cmd, layout);

    [Fact]
    public void 三风扇且本机可信才读()
    {
        // 两条路都算"本机可信"：内置档案命中 calibrated_for，或一键采集的档案
        // （采集时已经实发过 0x0207 并读到可信 SYS 转速才写 fans=3）。
        Assert.True(Read());
    }

    [Fact]
    public void 未验证且不是本机档案一条都不发()
    {
        // generic 档案（verified: false、也不是用户目录里的）：连三风扇都不认，更别读 SYS。
        // 隐星 G15 那条也一样：档案 verified 但没命中 calibrated_for ⇒ MachineTrusted=false。
        Assert.False(Read(trusted: false));
    }

    [Fact]
    public void 验证过但只有两风扇不读()
    {
        // 本机 G16 Pro 就是这条：档案 verified、型号名也对，但档案写的是 fans: 2 ——
        // 第三路根本不存在，读它就是拿 EC 通道去赌。
        Assert.False(Read(three: false));
    }

    [Fact]
    public void 缺命令或缺布局不读()
    {
        Assert.False(Read(cmd: false));
        Assert.False(Read(layout: false));
    }
}
