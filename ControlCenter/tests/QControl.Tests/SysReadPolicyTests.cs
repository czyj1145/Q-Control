using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// `0x0207` 发放判据（见 <see cref="SysReadPolicy"/>）。
/// 2026-12-07 定：**未验证档案一条都不发**，验证过的照旧。
/// </summary>
public class SysReadPolicyTests
{
    [Fact]
    public void 未验证档案一条都不发_哪怕本来就要读SYS()
    {
        // generic 档案：verified: false、fans 3、探测也到点 —— 仍然不发。
        Assert.False(SysReadPolicy.ShouldRead(
            profileVerified: false, fans: 3, sysProbe: true, probeDue: true,
            hasCommand: true, hasLayout: true));
    }

    [Fact]
    public void 未验证档案的探测拍同样不发()
    {
        Assert.False(SysReadPolicy.ShouldRead(
            profileVerified: false, fans: 2, sysProbe: true, probeDue: true,
            hasCommand: true, hasLayout: true));
    }

    [Fact]
    public void 验证档案判了三风扇就每拍读()
    {
        Assert.True(SysReadPolicy.ShouldRead(
            profileVerified: true, fans: 3, sysProbe: false, probeDue: false,
            hasCommand: true, hasLayout: true));
    }

    [Fact]
    public void 验证档案两风扇_只按探测节奏读()
    {
        // 到点 → 读；没到点 → 不读（本机 NL5 就是这条：平时两路，靠探测兜底第三路）
        Assert.True(SysReadPolicy.ShouldRead(
            profileVerified: true, fans: 2, sysProbe: true, probeDue: true,
            hasCommand: true, hasLayout: true));
        Assert.False(SysReadPolicy.ShouldRead(
            profileVerified: true, fans: 2, sysProbe: true, probeDue: false,
            hasCommand: true, hasLayout: true));
    }

    [Fact]
    public void 档案没关探测也不探()
    {
        Assert.False(SysReadPolicy.ShouldRead(
            profileVerified: true, fans: 2, sysProbe: false, probeDue: true,
            hasCommand: true, hasLayout: true));
    }

    [Fact]
    public void 缺命令或缺布局不读()
    {
        Assert.False(SysReadPolicy.ShouldRead(
            profileVerified: true, fans: 3, sysProbe: true, probeDue: true,
            hasCommand: false, hasLayout: true));
        Assert.False(SysReadPolicy.ShouldRead(
            profileVerified: true, fans: 3, sysProbe: true, probeDue: true,
            hasCommand: true, hasLayout: false));
    }
}
