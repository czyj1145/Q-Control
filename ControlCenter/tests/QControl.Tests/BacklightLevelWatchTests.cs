using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 「EC 亮度变化算不算用户外部改的」判定（切档 / 接管切换时的亮度跳动防线）。
///
/// 真机事故（2026-11-19 13:41）：开「自定义接管」重放 50%，EC 里还挂着狂暴档的 100%；
/// 老实现拿「档案 1 ≠ EC 2」就写盘，把自定义档改成 100%，以后每次开接管亮度都跳。
/// 现在只有**相对上一拍真的变了**、且不在我们自己写 EC 的静默期内，才认。
/// </summary>
public class BacklightLevelWatchTests
{
    [Fact]
    public void FirstSampleOnlyBuildsBaseline()
    {
        Assert.False(BacklightLevelWatch.IsExternalChange(null, 2, null));
        Assert.False(BacklightLevelWatch.IsExternalChange(null, 0, null));
    }

    [Fact]
    public void UnchangedValueIsResidueNotUserIntent()
    {
        // 切档后 EC 一直挂着旧档的 100%，custom 档案是 50% —— 不能写盘
        Assert.False(BacklightLevelWatch.IsExternalChange(2, 2, null));
        Assert.False(BacklightLevelWatch.IsExternalChange(1, 1, 30_000));
    }

    [Fact]
    public void RealChangeWithoutOurWriteIsAdopted()
    {
        Assert.True(BacklightLevelWatch.IsExternalChange(1, 2, null));     // 从没写过 EC
        Assert.True(BacklightLevelWatch.IsExternalChange(2, 1, 10_000));   // 早就写完了
    }

    [Fact]
    public void ChangeInsideOurWriteQuietWindowIsIgnored()
    {
        Assert.False(BacklightLevelWatch.IsExternalChange(1, 2, 0));
        Assert.False(BacklightLevelWatch.IsExternalChange(1, 2, 200));
        Assert.False(BacklightLevelWatch.IsExternalChange(1, 2, BacklightLevelWatch.QuietMs - 1));
    }

    [Fact]
    public void QuietWindowBoundaryIsAdopted()
    {
        Assert.True(BacklightLevelWatch.IsExternalChange(1, 2, BacklightLevelWatch.QuietMs));
        Assert.True(BacklightLevelWatch.IsExternalChange(1, 2, BacklightLevelWatch.QuietMs + 1));
    }

    [Fact]
    public void ExternalTurnOffIsStillAChange_CallerFiltersZero()
    {
        // 0 的过滤在调用方做（关灯是临时动作，不是亮度偏好）；判定层只认"变了"
        Assert.True(BacklightLevelWatch.IsExternalChange(2, 0, null));
    }

    // ---- 2026-12-15：熄屏 / 锁屏 / 刚醒来时 EC 把亮度清零，不能当成用户按了 FN 灯键 ----

    [Fact]
    public void 锁屏或熄屏期间_亮度变化不算用户操作()
    {
        Assert.False(BacklightLevelWatch.IsUserChange(2, 0, null,
            locked: true, displayOff: false, inWakeGrace: false));
        Assert.False(BacklightLevelWatch.IsUserChange(2, 0, null,
            locked: false, displayOff: true, inWakeGrace: false));
    }

    [Fact]
    public void 刚解锁或刚亮屏的宽限期内_亮度变化不算用户操作()
    {
        Assert.False(BacklightLevelWatch.IsUserChange(2, 0, null,
            locked: false, displayOff: false, inWakeGrace: true));
    }

    [Fact]
    public void 正常使用中按FN关灯_仍算用户操作()
    {
        // 用户亲手关的灯必须照旧记成"用户关灯"，否则亮度自愈会把它点回来
        Assert.True(BacklightLevelWatch.IsUserChange(2, 0, 10_000,
            locked: false, displayOff: false, inWakeGrace: false));
        Assert.True(BacklightLevelWatch.IsUserChange(2, 1, null,
            locked: false, displayOff: false, inWakeGrace: false));
    }

    [Fact]
    public void 完整判据仍保留自己写EC的静默期()
    {
        Assert.False(BacklightLevelWatch.IsUserChange(1, 2, 0,
            locked: false, displayOff: false, inWakeGrace: false));
    }

    [Fact]
    public void 自动熄灯生效期间_EC的零不算用户关灯()
    {
        // 熄灯是我们自己发的 0：写批跨拍 / 电池档采样落在静默期外时，不能被记成用户按了 FN
        Assert.False(BacklightLevelWatch.IsUserChange(2, 0, 10_000,
            locked: false, displayOff: false, inWakeGrace: false, autoOffActive: true));
        Assert.True(BacklightLevelWatch.IsSuppressedContext(
            locked: false, displayOff: false, inWakeGrace: false, autoOffActive: true));
        // 自动熄灯不在时照旧认用户关灯
        Assert.True(BacklightLevelWatch.IsUserChange(2, 0, 10_000,
            locked: false, displayOff: false, inWakeGrace: false, autoOffActive: false));
    }

    [Fact]
    public void 唤醒宽限期边界()
    {
        Assert.False(BacklightLevelWatch.InWakeGrace(10_000, 0));              // 还没醒过
        Assert.True(BacklightLevelWatch.InWakeGrace(10_000, 10_000));          // 刚醒
        Assert.True(BacklightLevelWatch.InWakeGrace(10_000 + BacklightLevelWatch.WakeGraceMs - 1, 10_000));
        Assert.False(BacklightLevelWatch.InWakeGrace(10_000 + BacklightLevelWatch.WakeGraceMs, 10_000));
        Assert.False(BacklightLevelWatch.InWakeGrace(9_999, 10_000));          // 时刻还没到（不认负差）
    }
}
