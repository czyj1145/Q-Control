using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// EC 通道闩锁（纯逻辑：时间由用例直接喂，往返用 Task 代替）。
///
/// 现场形态（2026-12-09 晚）：连续调键盘背光颜色 ⇒ 某一发 `0x0100` 超过 8 秒没回来 ⇒
/// 旧实现把"通道卡死"立成永久常量，控制中心此后读不到也写不了，而 EC 本身是好的
/// （原厂控制中心同一时刻照常可用），用户只能重启程序。
///
/// 用例围着四条不变量写：
///   ① 被放弃的那次往返还在跑时，**一个字节都不许发**（连探针也不发）；
///   ② 冷却到点、且那次往返已经结束 ⇒ 只放**一条读**（写仍被挡）；
///   ③ 那条读成功 ⇒ 整段恢复，写也能发；失败 ⇒ 重新锁上且冷却翻倍；
///   ④ 被放弃的那次往返一直不返回时，不能无限等（宽限期后放一条读探通）；
///      否则"程序再也不发"与"通道真死了"没有区别。
/// </summary>
public sealed class EcChannelLatchTests
{
    private static Task Never() => new TaskCompletionSource().Task;   // 永不完成 = Put 没回来

    private static EcChannelLatch Armed(double now = 0, Task? pending = null)
    {
        var latch = new EcChannelLatch();
        latch.Arm("EC 未响应", pending, now);
        return latch;
    }

    [Fact]
    public void 没锁死时读写都放行()
    {
        var latch = new EcChannelLatch();
        Assert.False(latch.Armed);
        Assert.Null(latch.Allow(0, isWrite: false, out var probe));
        Assert.False(probe);
        Assert.Null(latch.Allow(0, isWrite: true, out _));
    }

    [Fact]
    public void 锁死且上一发还在跑_连探针都不发()
    {
        var latch = Armed(pending: Never());
        var block = latch.Allow(30, isWrite: false, out var probe);
        Assert.NotNull(block);
        Assert.False(probe);
        Assert.Contains("仍未返回", block);
    }

    [Fact]
    public void 冷却没到_一条都不发()
    {
        var done = Task.CompletedTask;
        var latch = Armed(pending: done);
        var block = latch.Allow(EcChannelLatch.FirstCooldownSeconds - 1, isWrite: false, out var probe);
        Assert.NotNull(block);
        Assert.False(probe);
        Assert.Contains("秒后自动探测", block);
    }

    [Fact]
    public void 冷却到点且上一发已结束_只放一条读()
    {
        var latch = Armed(pending: Task.CompletedTask);
        var t = EcChannelLatch.FirstCooldownSeconds;

        // 写不放行（要先有一条读探通）
        Assert.NotNull(latch.Allow(t, isWrite: true, out var writeProbe));
        Assert.False(writeProbe);

        // 读放行，并且是探针
        Assert.Null(latch.Allow(t, isWrite: false, out var probe));
        Assert.True(probe);
        Assert.True(latch.Probing);

        // 并发进来的第二条读仍被挡（一次只放一条探针）
        Assert.NotNull(latch.Allow(t, isWrite: false, out var second));
        Assert.False(second);
    }

    [Fact]
    public void 探通成功_整段恢复()
    {
        var latch = Armed(pending: Task.CompletedTask);
        latch.Allow(EcChannelLatch.FirstCooldownSeconds, isWrite: false, out _);

        Assert.True(latch.Success());
        Assert.False(latch.Armed);
        Assert.False(latch.Probing);
        Assert.Null(latch.Allow(0, isWrite: true, out _));
        Assert.Equal(EcChannelLatch.FirstCooldownSeconds, latch.Cooldown);
    }

    [Fact]
    public void 探通失败_重新锁上且冷却翻倍()
    {
        var latch = Armed(pending: Task.CompletedTask);
        var t = EcChannelLatch.FirstCooldownSeconds;
        latch.Allow(t, isWrite: false, out _);

        Assert.True(latch.Fail(t, "COMException: 超时"));
        Assert.True(latch.Armed);
        Assert.False(latch.Probing);
        Assert.Equal(EcChannelLatch.FirstCooldownSeconds * 2, latch.Cooldown);
        // 翻倍后的冷却之内一条都不放
        Assert.NotNull(latch.Allow(t + 1, isWrite: false, out _));
    }

    [Fact]
    public void 正常收发期间的失败不动闩锁()
    {
        var latch = Armed(pending: Task.CompletedTask);
        latch.Allow(EcChannelLatch.FirstCooldownSeconds, isWrite: false, out _);
        latch.Success();                      // 已恢复

        // 恢复之后的失败是断路器的活，闩锁不该被重新拉起来
        Assert.False(latch.Fail(99, "回显不符"));
        Assert.False(latch.Armed);
    }

    [Fact]
    public void 被放弃的往返一直不回来_宽限期后放过一条读()
    {
        var latch = Armed(pending: Never());

        // 宽限期内：不发
        Assert.NotNull(latch.Allow(EcChannelLatch.InFlightGraceSeconds - 1, isWrite: false, out _));
        // 过了宽限：写仍被挡，读放行（当探针）
        var t = EcChannelLatch.InFlightGraceSeconds;
        Assert.NotNull(latch.Allow(t, isWrite: true, out _));
        Assert.Null(latch.Allow(t, isWrite: false, out var probe));
        Assert.True(probe);
    }

    [Fact]
    public void 探通名额半路被挡_归还后还能再试()
    {
        // 探针放出去之后，那一发可能在任何一道闸门前被挡掉（EC 通道被别的实例占着 /
        // 关机中 / 原厂在跑 / 断路器冷却）—— 命令根本没上通道，Success/Fail 都不会被调。
        // 不归还 `_probing` 就是一次永久锁死：此后每条读都撞「探通往返在途」，
        // 只有重启进程能恢复，而触发它的"冷却到点时原厂正好在跑"是会自己消退的（2026-12-10 修）。
        var latch = Armed(pending: Task.CompletedTask);
        var t = EcChannelLatch.FirstCooldownSeconds;

        Assert.Null(latch.Allow(t, isWrite: false, out var probe));
        Assert.True(probe);
        Assert.True(latch.Probing);
        Assert.NotNull(latch.Allow(t, isWrite: false, out _));       // 名额被占着，第二条读得等

        latch.CancelProbe();

        Assert.False(latch.Probing);
        Assert.True(latch.Armed);                                     // 归还名额 ≠ 通道恢复
        Assert.NotNull(latch.Allow(t - 1, isWrite: false, out var early));
        Assert.False(early);                                          // 冷却**没被动**：没上通道就不算链路变差
        Assert.Null(latch.Allow(t, isWrite: false, out var again));
        Assert.True(again);                                           // 到点还能再放一条探针
    }

    [Fact]
    public void 没拿到探通名额时归还无副作用()
    {
        var latch = Armed(pending: Task.CompletedTask);
        latch.CancelProbe();                                          // 没放过探针也不该把闩锁解开
        Assert.True(latch.Armed);
        Assert.NotNull(latch.Allow(0, isWrite: false, out _));
    }

    [Fact]
    public void 冷却有上限()
    {
        var latch = Armed(pending: Task.CompletedTask);
        var t = 0.0;
        for (var i = 0; i < 10; i++)
        {
            t += latch.Cooldown;
            if (latch.Allow(t, isWrite: false, out _) is not null) break;
            latch.Fail(t, "还是不通");
        }
        Assert.Equal(EcChannelLatch.MaxCooldownSeconds, latch.Cooldown);
    }
}
