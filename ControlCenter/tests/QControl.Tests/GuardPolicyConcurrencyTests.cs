using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>
/// 防护策略热加载与采样判定 / EC 写入分属不同线程：
/// 更新整组参数必须原子，一次 Update 内不能混用新旧阈值。
/// </summary>
public class GuardPolicyConcurrencyTests
{
    private static GuardSample Hot(double cpu) => new(
        CpuTempC: cpu, GpuTempC: null, CpuRpm: 1000, GpuRpm: 1000,
        EcLinkOpen: false, EcLinkError: null, FanStuck: false,
        FanStuckReason: null, FanStuckFan: null, WritesAllowed: true, Admin: true,
        DeniedWritesTotal: 0, StormTripped: false, StormBlocks: 0);

    [Fact]
    public void StormGuard_Apply_整组原子替换且并发Allow不抛异常()
    {
        var storm = new WriteStormGuard();
        storm.Apply(3, 1.0, 0.5, true);
        Assert.Equal(3, storm.MaxWrites);
        Assert.Equal(1.0, storm.WindowSeconds);
        Assert.Equal(0.5, storm.CooldownSeconds);
        Assert.True(storm.Enforce);

        Parallel.Invoke(
            () =>
            {
                for (var i = 0; i < 400; i++)
                    storm.Apply(2 + (i & 3), 1.0, 0.5, (i & 1) == 0);
            },
            () =>
            {
                for (var i = 0; i < 2000; i++) storm.Allow(i * 0.001);
            });
    }

    [Fact]
    public void GuardWatch_并发切换策略与判定不破坏状态()
    {
        var watch = new GuardWatch();
        var fast = GuardPolicy.CreateDefault();
        fast.WarnSeconds = 0;
        var slow = GuardPolicy.CreateDefault();
        slow.WarnSeconds = 60;

        Parallel.Invoke(
            () =>
            {
                for (var i = 0; i < 500; i++) watch.Policy = (i & 1) == 0 ? fast : slow;
            },
            () =>
            {
                for (var i = 0; i < 500; i++)
                {
                    watch.Update(100 + i, Hot(97));
                    _ = watch.Active;
                    if (i % 100 == 0) watch.Reset();
                }
            });

        // 热加载完成后新策略立即生效：0 秒持续阈值下首拍即报高温
        watch.Reset();
        watch.Policy = fast;
        var snap = watch.Update(500, Hot(97));
        Assert.Contains(snap.Raised, a => a.Code == GuardCodes.ThermalHigh);
    }
}
