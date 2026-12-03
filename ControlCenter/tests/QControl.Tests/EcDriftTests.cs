using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>
/// EC 设定漂移判定：我们写进 EC 的值被别的程序改掉时，在判定器里的行为。
///
/// 只报事实、不指控来源：用户自己按 Fn+3 也会命中，所以级别是「提示」而不是「告警」。
/// </summary>
public sealed class EcDriftTests
{
    private static GuardSample S(string? ec = null)
        => new(null, null, null, null, false, null, false, null, null, true, true, 0, false, 0, ec);

    [Fact]
    public void EC设定被改写只是提示级别()
    {
        var w = new GuardWatch();
        var r = w.Update(0, S(ec: "性能模式从 2 变成 3"));

        var a = Assert.Single(r.Active);
        Assert.Equal(GuardCodes.EcDrift, a.Code);
        Assert.Equal(GuardSeverity.Info, a.Severity);   // 用户按 Fn+3 也会命中，不该报警告
    }

    [Fact]
    public void 漂移消失后告警会自己清掉()
    {
        var w = new GuardWatch { Policy = new GuardPolicy { ClearSeconds = 1 } };
        w.Update(0, S(ec: "变了"));

        // 恢复也要"连续成立"：第一次不满足只开始计时，过了 ClearSeconds 才真的清
        Assert.NotEmpty(w.Update(2, S()).Active);
        var r = w.Update(3.5, S());
        Assert.Empty(r.Active);
        Assert.Contains(GuardCodes.EcDrift, r.Cleared);
    }
}
