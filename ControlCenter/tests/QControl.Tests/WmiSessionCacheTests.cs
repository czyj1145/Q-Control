using QControl.Hal.Wmi;

namespace QControl.Tests;

public sealed class WmiSessionCacheTests
{
    private sealed class FakeSession : IDisposable
    {
        public bool Poisoned;
        public int DisposeCount;
        public int Exchange()
        {
            if (Poisoned) throw new ArgumentNullException("pUnk");
            return 32;
        }
        public void Dispose() => DisposeCount++;
    }

    [Fact]
    public void FailedComSessionIsDiscardedAndNextProbeReconnects()
    {
        var created = new List<FakeSession>();
        using var cache = new WmiSessionCache<FakeSession>(() =>
        {
            var session = new FakeSession();
            created.Add(session);
            return session;
        });
        cache.Run(s => s.Exchange());
        var calls = 0;
        var error = Assert.Throws<ArgumentNullException>(() => cache.Run<int>(s =>
        {
            calls++;
            s.Poisoned = true;
            return s.Exchange();
        }));
        Assert.Equal("pUnk", error.ParamName);
        Assert.Equal(1, calls); // No automatic resend of the failed operation.
        Assert.Equal(1, created[0].DisposeCount);
        Assert.Equal(32, cache.Run(s => s.Exchange()));
        Assert.Equal(2, created.Count);
        Assert.Same(created[1], cache.Run(s => s)); // Healthy sessions remain cached.
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AbandonedCallCannotDisposeOrReplaceRecoverySession(bool failsLate)
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var cache = new WmiSessionCache<FakeSession>(() => new());
        FakeSession? abandoned = null;
        var oldCall = Task.Run(() => cache.Run(s =>
        {
            abandoned = s;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            if (failsLate) throw new ArgumentNullException("pUnk");
            return s.Exchange();
        }));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            cache.Reset(); // Watchdog timeout, while COM is still running.
            Assert.Equal(0, abandoned!.DisposeCount);
            var recovery = cache.Run(s => s);
            Assert.NotSame(abandoned, recovery);
            release.Set();
            if (failsLate) await Assert.ThrowsAsync<ArgumentNullException>(() => oldCall);
            else Assert.Equal(32, await oldCall);
            Assert.Equal(1, abandoned.DisposeCount);
            Assert.Same(recovery, cache.Run(s => s));
            Assert.Equal(0, recovery.DisposeCount);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task DisposeWaitsForInFlightObjectOwnershipAndPreventsResurrection()
    {
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var cache = new WmiSessionCache<FakeSession>(() => new());
        FakeSession? active = null;
        var call = Task.Run(() => cache.Run(s =>
        {
            active = s;
            entered.Set();
            Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
            return s.Exchange();
        }));
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
            cache.Dispose();
            Assert.Equal(0, active!.DisposeCount);
            Assert.Throws<ObjectDisposedException>(() => cache.Run(s => s));
            release.Set();
            Assert.Equal(32, await call);
            Assert.Equal(1, active.DisposeCount);
            cache.Dispose();
            Assert.Equal(1, active.DisposeCount);
        }
        finally { release.Set(); cache.Dispose(); }
    }

    [Fact]
    public void ResetDisposesIdleSessionAndForcesNewConnection()
    {
        using var cache = new WmiSessionCache<FakeSession>(() => new());
        var idle = cache.Run(s => s);
        cache.Reset();
        Assert.Equal(1, idle.DisposeCount);
        Assert.NotSame(idle, cache.Run(s => s));
    }
}
