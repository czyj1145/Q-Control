using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 按档 DPTF PL1 观测的档位稳定闸：切档瞬间状态快照的档位可能滞后，观测又只抬不降，
/// 所以必须由现读的档位稳定一小段时间后才允许记录。
/// </summary>
public class DptfObserveGateTests
{
    [Fact]
    public void 同档持续满稳定时间才放行()
    {
        var g = new DptfObserveGate();
        Assert.False(g.Allow("game", 10_000));            // 首次见到：只计时，不放行
        Assert.False(g.Allow("game", 10_000 + DptfObserveGate.SettleMs - 1));
        Assert.True(g.Allow("game", 10_000 + DptfObserveGate.SettleMs));
        Assert.True(g.Allow("game", 10_000 + DptfObserveGate.SettleMs + 1_000));
    }

    [Fact]
    public void 档位变化后重新计时()
    {
        var g = new DptfObserveGate();
        Assert.False(g.Allow("office", 0));
        Assert.True(g.Allow("office", 2_000));
        // 切到 beast：即使距上次已满 1.5 s，也要从这一刻重新计时
        Assert.False(g.Allow("beast", 3_000));
        Assert.False(g.Allow("beast", 3_000 + DptfObserveGate.SettleMs - 1));
        Assert.True(g.Allow("beast", 3_000 + DptfObserveGate.SettleMs));
    }

    [Fact]
    public void 空白档位一律拒绝()
    {
        var g = new DptfObserveGate();
        Assert.False(g.Allow(null, 0));
        Assert.False(g.Allow("", 5_000));
        Assert.False(g.Allow("  ", 5_000));
    }

    [Fact]
    public void 重置后需要重新稳定()
    {
        var g = new DptfObserveGate();
        Assert.False(g.Allow("game", 0));
        Assert.True(g.Allow("game", DptfObserveGate.SettleMs));
        g.Reset();
        Assert.False(g.Allow("game", DptfObserveGate.SettleMs + 1));
        Assert.True(g.Allow("game", DptfObserveGate.SettleMs * 2 + 1));
    }
}
