namespace QControl.App.Tests;

/// <summary>
/// 退出收尾的幂等与限时隔离：ProcessExit 与正常退出路径重入时只清一次，
/// 原生清理卡住时不能把进程挂在 CLR 卸载路径上。
/// </summary>
public sealed class ShutdownCleanupTests
{
    [Fact]
    public void 同一门禁只执行一次清理()
    {
        var gate = new ShutdownOnce();
        var runs = 0;
        var first = gate.Run(() => Interlocked.Increment(ref runs));
        var second = gate.Run(() => Interlocked.Increment(ref runs));

        Assert.True(first);
        Assert.False(second);
        Assert.True(gate.Done);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task 并发调用同一门禁也只清理一次()
    {
        var gate = new ShutdownOnce();
        var runs = 0;
        var tasks = Enumerable.Range(0, 16)
            .Select(_ => Task.Run(() => gate.Run(() => Interlocked.Increment(ref runs))))
            .ToArray();
        var results = await Task.WhenAll(tasks);

        Assert.Equal(1, runs);
        Assert.Equal(1, results.Count(r => r));
    }

    [Fact]
    public void 限时收尾到点返回并如实回调()
    {
        var timedOut = false;
        var ok = ShutdownCleanup.RunBounded(
            () => Thread.Sleep(2000),
            50,
            null,
            () => timedOut = true);

        Assert.False(ok);
        Assert.True(timedOut);
    }

    [Fact]
    public void 限时收尾捕获异常不让它漏出线程()
    {
        string? reported = null;
        var ok = ShutdownCleanup.RunBounded(
            () => throw new InvalidOperationException("退出测试异常"),
            2000,
            err => reported = err,
            null);

        Assert.True(ok);
        Assert.Equal("退出测试异常", reported);
    }
}
