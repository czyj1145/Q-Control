using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// 0x0200 读副作用的恢复动作判据。
///
/// 读 0x0200 本身会把 0x0206 从 0 置为 1，所以清接管标志一次都不能省；
/// 但三路 UFA 的 0xFF 交回只需要做一次，不能每拍都往 8051 上压一发 0x0205 写。
/// </summary>
public sealed class StatusGuardPolicyTests
{
    [Fact]
    public void 非接管且读到零_首次要连UFA一起交回()
    {
        var a = StatusGuardPolicy.Decide(
            canGuard: true, controlling: false, beforeZero: true,
            ufaClearedOnce: false, fanWriteRejected: false);
        Assert.Equal(StatusGuardAction.ReleaseFanToEc, a);
    }

    [Fact]
    public void 已交回过一次后_后续只清接管标志不再写UFA()
    {
        var a = StatusGuardPolicy.Decide(
            canGuard: true, controlling: false, beforeZero: true,
            ufaClearedOnce: true, fanWriteRejected: false);
        Assert.Equal(StatusGuardAction.ClearTakeoverOnly, a);
    }

    [Fact]
    public void UFA写被拒时_即便首次也只清接管标志()
    {
        var a = StatusGuardPolicy.Decide(
            canGuard: true, controlling: false, beforeZero: true,
            ufaClearedOnce: false, fanWriteRejected: true);
        Assert.Equal(StatusGuardAction.ClearTakeoverOnly, a);
    }

    [Theory]
    [InlineData(false, false, true, false, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, false, false, false, false)]
    public void 采集观察探针或原已接管时不发恢复动作(
        bool canGuard, bool controlling, bool beforeZero, bool ufaClearedOnce, bool fanWriteRejected)
    {
        Assert.Equal(StatusGuardAction.None, StatusGuardPolicy.Decide(
            canGuard, controlling, beforeZero, ufaClearedOnce, fanWriteRejected));
    }
}
