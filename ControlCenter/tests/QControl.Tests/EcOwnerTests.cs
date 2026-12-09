using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// EC 通道的跨进程唯一主人（见 <see cref="EcOwner"/>）。
///
/// 钉死三件事：先来的拿到、后来的拿不到（这是全部意义）、放掉之后后来的能接手。
/// 名字每次唯一（`Global\` 前缀下同进程并行跑测试也不会互相污染）。
/// </summary>
public class EcOwnerTests
{
    private static string NewName() => "QControl-EcOwnerTest-" + Guid.NewGuid().ToString("N")[..10];

    /// <summary>
    /// 生产只认 `Global\`（拿不到就没有通道），但单测经常跑在非管理员下、建不了全局互斥体。
    /// 这里显式放开会话级退回，保证测的是"互斥语义"而不是"当前进程有没有 SeCreateGlobalPrivilege"。
    /// </summary>
    private static EcOwner Start(string name) => EcOwner.Start(name, allowSessionFallback: true);

    [Fact]
    public void 先来的拿到所有权()
    {
        using var a = Start(NewName());

        Assert.True(a.IsOwner);
        Assert.False(string.IsNullOrEmpty(a.Name));
    }

    [Fact]
    public void 后来的拿不到()
    {
        var name = NewName();
        using var first = Start(name);
        using var second = Start(name);

        Assert.True(first.IsOwner);
        Assert.False(second.IsOwner);          // 同一时刻只允许一个进程碰 EC
        Assert.False(second.TryAcquire());     // 再试也不给（对方还活着，30 秒节流）
    }

    [Fact]
    public void 放掉之后另一个能接手()
    {
        var name = NewName();
        var first = Start(name);
        Assert.True(first.IsOwner);

        var second = Start(name);
        Assert.False(second.IsOwner);

        first.Dispose();                       // 相当于那个实例退出 / 被关掉

        Assert.True(second.TryAcquire());      // 立刻接手，不用重启
        Assert.True(second.IsOwner);
        second.Dispose();
    }

    [Fact]
    public void 不同名字互不影响()
    {
        using var a = Start(NewName());
        using var b = Start(NewName());

        Assert.True(a.IsOwner);
        Assert.True(b.IsOwner);
    }

    [Fact]
    public void 多次Dispose不炸()
    {
        var a = Start(NewName());
        a.Dispose();
        a.Dispose();
        Assert.False(a.IsOwner);
    }
}
