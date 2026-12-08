using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// `0x0207` 发放判据（见 <see cref="SysReadPolicy"/>）。
///
/// 2026-12-08 定：**只有「验证过有三风扇的那台机器」才发** —— 档案验过 ∧ 型号名命中
/// 档案的 `calibrated_for` ∧ 档案自己声明三风扇。同模具的双风扇机一条都不发；
/// 靠 SKU 判上来的三路也不发（SKU 只说产线档位，说不出这台有第三颗风扇）。
/// </summary>
public class SysReadPolicyTests
{
    private static bool Read(bool verified = true, bool calibrated = true, bool three = true,
                             bool cmd = true, bool layout = true)
        => SysReadPolicy.ShouldRead(verified, calibrated, three, cmd, layout);

    [Fact]
    public void 三风扇且就是标定那台才读()
    {
        Assert.True(Read());
    }

    [Fact]
    public void 未验证档案一条都不发()
    {
        // generic 档案（verified: false）：连三风扇都不认，更别读 SYS。
        Assert.False(Read(verified: false));
    }

    [Fact]
    public void 同模具的双风扇机不读()
    {
        // 2026-12-08 现场：隐星 G15 只靠模具码落进 quanta-nl5 那份 verified 档案，
        // 又按 SKU 被算成三路 —— 于是每一拍都在问一条它固件可能没实现的 0x0207，
        // EC 卡在半条命令上：不打开原厂控制中心也卡死、关机要长按、拔电 30 秒才清。
        // 现在这类机器（没命中 calibrated_for）一条都不发。
        Assert.False(Read(calibrated: false));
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
