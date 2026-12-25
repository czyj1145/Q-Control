using System.Text.Json.Nodes;
using QControl.Core.FanCurve;
using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>
/// 手改的 `presets.fan.guard` 不能把风扇自救变成抖动源：
/// 越界钳住、关系倒过来就地纠正，并且每条纠正都留一句人话。
/// </summary>
public sealed class FanGuardConfigTests
{
    private static JsonObject Cfg(string json) => JsonNode.Parse(json)!.AsObject();

    [Fact]
    public void RepeatedReadsDoNotMutateStoredValuesOrCacheOldThresholds()
    {
        var guard = new FanStuckGuard();
        var cfg = Cfg("""{"hot_temp":80,"hot_rpm":99999}""");
        var before = cfg.ToJsonString();
        FanGuardConfig.Apply(guard, cfg, out _);
        Assert.Equal(before, cfg.ToJsonString());
        Assert.Equal(8000, guard.HotRpm);
        cfg["hot_rpm"] = 2600;
        FanGuardConfig.Apply(guard, cfg, out _);
        Assert.Equal(2600, guard.HotRpm);
    }

    [Fact]
    public void 正常配置逐项生效且没有纠正说明()
    {
        var g = new FanStuckGuard();
        FanGuardConfig.Apply(g, Cfg("""
            {"hot_temp":80,"hot_rpm":2500,"hot_frozen_s":60,"frozen_s":120,
             "temp_swing":9,"swing_max_rpm":2100,"cooldown_s":180,"max_attempts":3,
             "rpm_tol":30,"response_s":20,"risk_temp":65,"danger_temp":92,
             "danger_frozen_s":20,"min_frozen_s":15,"rise_warn":2}
            """), out var notes);

        Assert.Empty(notes);
        Assert.Equal(80, g.HotTemp);
        Assert.Equal(2500, g.HotRpm);
        Assert.Equal(60, g.HotFrozenSeconds);
        Assert.Equal(9, g.TempSwing);
        Assert.Equal(2100, g.SwingMaxRpm);
        Assert.Equal(30, g.RpmTolerance);
        Assert.Equal(2, g.RiseRateWarn);
    }

    [Fact]
    public void 手误写成零或天文数字时钳到安全区间()
    {
        var g = new FanStuckGuard();
        FanGuardConfig.Apply(g, Cfg("""
            {"hot_frozen_s":0,"frozen_s":-10,"hot_temp":999,"hot_rpm":99999,
             "max_attempts":99,"rpm_tol":1,"response_s":1e9,"min_frozen_s":0}
            """), out var notes);

        Assert.Equal(5, g.HotFrozenSeconds);
        Assert.Equal(5, g.FrozenSeconds);
        Assert.Equal(110, g.HotTemp);
        Assert.Equal(8000, g.HotRpm);
        Assert.Equal(5, g.MaxAttempts);
        Assert.Equal(5, g.RpmTolerance);
        Assert.Equal(300, g.ResponseSeconds);
        Assert.Equal(1, g.MinFrozenSeconds);
        Assert.Equal(9, notes.Count);   // 8 项越界 + hot_temp 抬高后 danger_temp 的顺序纠正
        Assert.All(notes, n => Assert.Contains("已按", n));
    }

    [Fact]
    public void 有限但超出整数范围的天文数字钳到上限而不是溢出后的下限()
    {
        var g = new FanStuckGuard();
        FanGuardConfig.Apply(g, Cfg("""
            {"hot_rpm":1e300,"swing_max_rpm":-1e300,"max_attempts":1e300,"rpm_tol":1e300}
            """), out var notes);

        // 直接 (int)1e300 会溢出成 int.MinValue，再钳就成了下限（hot_rpm=0 会让高温判据失效）。
        // 负值本来就该落下限，不是这条回归的判据；正值必须落上限。
        Assert.Equal(8000, g.HotRpm);
        Assert.Equal(0, g.SwingMaxRpm);
        Assert.Equal(5, g.MaxAttempts);
        Assert.Equal(600, g.RpmTolerance);
        Assert.Equal(4, notes.Count);
        Assert.All(notes, n => Assert.Contains("已按", n));
    }

    [Fact]
    public void 非数字保持默认并说明原因()
    {
        var g = new FanStuckGuard();
        var before = g.HotTemp;
        FanGuardConfig.Apply(g, Cfg("""{"hot_temp":"很热"}"""), out var notes);

        Assert.Equal(before, g.HotTemp);
        Assert.Single(notes);
        Assert.Contains("不是有限数字", notes[0]);
    }

    [Fact]
    public void 三项隐含顺序倒过来时就地纠正()
    {
        var g = new FanStuckGuard();
        FanGuardConfig.Apply(g, Cfg("""
            {"hot_temp":100,"danger_temp":80,"risk_temp":110,"min_frozen_s":100,"danger_frozen_s":20}
            """), out var notes);

        Assert.Equal(101, g.DangerTemp);
        Assert.Equal(g.DangerTemp, g.RiskTemp);
        Assert.Equal(20, g.MinFrozenSeconds);
        Assert.Equal(3, notes.Count);
    }

    [Fact]
    public void 缺键时不猜_全部保持默认()
    {
        var g = new FanStuckGuard();
        var before = (g.HotTemp, g.HotFrozenSeconds, g.MaxAttempts, g.DangerTemp);
        FanGuardConfig.Apply(g, Cfg("""{"enabled":true}"""), out var notes);

        Assert.Empty(notes);
        Assert.Equal(before, (g.HotTemp, g.HotFrozenSeconds, g.MaxAttempts, g.DangerTemp));
    }
}
