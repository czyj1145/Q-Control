using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 显卡模式「摆哪几档 / 能不能写 / 要不要勾选」的判定闸。
///
/// 背景（2026-12-01）：档位枚举 1/2/3 是广达 `0x0203` 的固定值，猜不错的只有"这台有没有这一档"。
/// 已验证机型按档案白名单走；未适配机型三档全摆，靠「首次勾选、写成功后按机器记账」兜风险。
/// 0x0203 写后回读读到的是上次开机的 SAPD，不能当"固件认不认"的证据。
/// 这两条一旦走散，代价是用户开机黑屏、要刷 BIOS —— 所以逐条钉死。
/// </summary>
public class GfxModePolicyTests
{
    [Fact]
    public void 已验证机型只画档案声明的档位()
    {
        Assert.Equal([1, 2, 3], GfxModePolicy.Drawable([1, 2, 3], verified: true));
        Assert.Equal([1, 2], GfxModePolicy.Drawable([1, 2], verified: true));
        Assert.Empty(GfxModePolicy.Drawable([], verified: true));
    }

    [Fact]
    public void 未适配机型三档全画()
    {
        Assert.Equal([1, 2, 3], GfxModePolicy.Drawable([], verified: false));
        // 档案里声明过一两档也一样：未适配就三档都给，多出来的是"未验证"
        Assert.Equal([1, 2, 3], GfxModePolicy.Drawable([1], verified: false));
    }

    [Fact]
    public void 备忘标成拒绝的档位不再画()
    {
        Assert.Equal([1, 2], GfxModePolicy.Drawable([], verified: false, rejected: [3]));
        // 已验证机型同样摘掉（档案没错，但这台固件就是没收）
        Assert.Equal([1], GfxModePolicy.Drawable([1, 2], verified: true, rejected: [2]));
    }

    [Fact]
    public void 未适配机型放行三档_但不再放行已拒绝的那一档()
    {
        Assert.Equal([1, 2, 3], GfxModePolicy.Writable([], verified: false));
        Assert.Equal([1, 2], GfxModePolicy.Writable([], verified: false, rejected: [3]));
        // 手工清过备忘、但固件接受过 2：照样放行
        Assert.Equal([1, 2, 3], GfxModePolicy.Writable([], verified: false, accepted: [2]));
    }

    [Fact]
    public void 已验证机型不因未适配规则而多放行()
    {
        Assert.Equal([1, 2], GfxModePolicy.Writable([1, 2], verified: true));
        Assert.Empty(GfxModePolicy.Writable([], verified: true));
    }

    [Fact]
    public void 未适配机型三档都要勾_按机器认过一次就不再勾()
    {
        Assert.True(GfxModePolicy.NeedsCheck(verified: false, acknowledged: false));
        Assert.False(GfxModePolicy.NeedsCheck(verified: false, acknowledged: true));
        // 已验证机型从不勾选
        Assert.False(GfxModePolicy.NeedsCheck(verified: true, acknowledged: false));
    }

    [Fact]
    public void 角标只标没证据的档位()
    {
        Assert.True(GfxModePolicy.IsProven([1, 2, 3], verified: true, mode: 2));
        Assert.False(GfxModePolicy.IsProven([1, 2], verified: true, mode: 3));
        Assert.False(GfxModePolicy.IsProven([], verified: false, mode: 2));
        Assert.True(GfxModePolicy.IsProven([], verified: false, mode: 2, accepted: [2]));
    }

    [Fact]
    public void 没有0203命令时一档都不给_哪怕档案声明过()
    {
        Assert.Empty(GfxModePolicy.Drawable([1, 2, 3], verified: true, hasCommand: false));
        Assert.Empty(GfxModePolicy.Drawable([], verified: false, hasCommand: false));
        Assert.Empty(GfxModePolicy.Writable([1, 2, 3], verified: true, hasCommand: false));
        Assert.Empty(GfxModePolicy.Writable([], verified: false, hasCommand: false));
    }

    [Fact]
    public void 脏值一律丢掉_不认零和九()
    {
        Assert.Equal([1, 2, 3], GfxModePolicy.Drawable([0, 4, 9, 1, 2, 3, 2], verified: true));
        Assert.Equal([1, 2, 3], GfxModePolicy.Writable([0, 9], verified: false, accepted: [9], rejected: [0]));
    }
}
