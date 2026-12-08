using QControl.Core.Concurrency;

namespace QControl.Tests;

public class SingleFlightGateTests
{
    [Fact]
    public void 抢到门之后第二次进入失败_退出后恢复()
    {
        var gate = new SingleFlightGate();

        Assert.False(gate.Busy);
        Assert.True(gate.TryEnter());
        Assert.True(gate.Busy);
        Assert.False(gate.TryEnter());

        gate.Exit();
        Assert.False(gate.Busy);
        Assert.True(gate.TryEnter());
        gate.Exit();
        Assert.False(gate.Busy);
    }

    [Fact]
    public void 并发抢占只有一路能进()
    {
        var gate = new SingleFlightGate();
        var winners = 0;
        using var start = new ManualResetEventSlim(false);
        var threads = Enumerable.Range(0, 16).Select(_ => new Thread(() =>
        {
            start.Wait();
            if (!gate.TryEnter()) return;
            Interlocked.Increment(ref winners);
            Thread.Sleep(10);
            gate.Exit();
        })).ToList();

        foreach (var thread in threads) thread.Start();
        start.Set();
        foreach (var thread in threads) thread.Join();

        Assert.Equal(1, winners);
        Assert.False(gate.Busy);
    }
}
