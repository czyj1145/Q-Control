using QControl.Hal.Wmi;

namespace QControl.Tests;

public class WmiWorkerTests
{
    [Fact]
    public async Task UsesOneDedicatedThreadAndReleasesItOnDispose()
    {
        using var worker = new WmiWorker<Thread>();
        var first = await worker.Start(() => Thread.CurrentThread);
        Assert.False(first.IsThreadPoolThread);
        for (var i = 0; i < 100; i++)
            Assert.Same(first, await worker.Start(() => Thread.CurrentThread));
        worker.Dispose();
        Assert.True(first.Join(3000));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => worker.Start(() => Thread.CurrentThread));
    }

    [Fact]
    public async Task RetirementDoesNotQueueOrBlockRecovery()
    {
        using var old = new WmiWorker<int>();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var pending = old.Start(() =>
        {
            entered.Set();
            return release.Wait(5000) ? 1 : -1;
        });
        try
        {
            Assert.True(entered.Wait(3000));
            await Assert.ThrowsAsync<InvalidOperationException>(() => old.Start(() => 2));
            old.Dispose();
            Assert.False(pending.IsCompleted);
            using var next = new WmiWorker<int>();
            Assert.Equal(3, await next.Start(() => 3).WaitAsync(TimeSpan.FromSeconds(2)));
        }
        finally { release.Set(); }
        Assert.Equal(1, await pending);
    }

    [Fact]
    public async Task FailureIsPropagatedWithoutRetry()
    {
        using var worker = new WmiWorker<int>();
        var error = new IOException();
        var calls = 0;
        var task = worker.Start(() => { calls++; throw error; });
        Assert.Same(error, await Assert.ThrowsAsync<IOException>(() => task));
        Assert.Equal(1, calls);
    }
}
