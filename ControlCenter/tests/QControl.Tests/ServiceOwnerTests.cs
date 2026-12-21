using QControl.Core.Startup;

namespace QControl.Tests;

/// <summary>服务所有权（每次启动最前面抢的那把全局互斥体）的互斥语义。</summary>
public class ServiceOwnerTests
{
    private static int NewPort() => Random.Shared.Next(20000, 60000);

    private static ServiceOwner Start(int port) => ServiceOwner.Start(port, allowSessionFallback: true);

    [Fact]
    public void 先来的拿到所有权()
    {
        using var a = Start(NewPort());
        Assert.True(a.IsOwner);
        Assert.False(string.IsNullOrEmpty(a.Name));
    }

    [Fact]
    public void 同端口后来的拿不到()
    {
        var port = NewPort();
        using var first = Start(port);
        using var second = Start(port);

        Assert.True(first.IsOwner);
        Assert.False(second.IsOwner);
    }

    [Fact]
    public void 不同端口互不影响()
    {
        using var a = Start(NewPort());
        using var b = Start(NewPort());
        Assert.True(a.IsOwner);
        Assert.True(b.IsOwner);
    }

    [Fact]
    public void 放掉之后另一个能接手()
    {
        var port = NewPort();
        var first = Start(port);
        Assert.True(first.IsOwner);

        var second = Start(port);
        Assert.False(second.IsOwner);

        first.Dispose();
        Assert.True(second.WaitForRelease(2000));
        Assert.True(second.IsOwner);
        second.Dispose();
    }
}
