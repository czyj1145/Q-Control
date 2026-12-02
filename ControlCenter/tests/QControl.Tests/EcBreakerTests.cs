using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// EC 链路断路器（纯逻辑，不碰硬件、不 Sleep：时间由用例直接喂）。
///
/// 对应的现场形态：EC 是一颗 51 单片机，命令在固件里忙等几百毫秒；一旦被拖住，
/// 后面每一发都要等满超时才返回，采样线程和风扇曲线一起钉在那里。
/// 断路器要保证的是三件事，用例就围着这三件事写：
///   ① 偶尔失败不该被当成"EC 死了"（不误停写）；
///   ② 连续失败到阈值必须**真的停手**（写一条都不发，读也立刻返回）；
///   ③ 停手之后必须能自己回来（探针成功即闭合），否则一次抖动等于永久瘫痪。
/// </summary>
public sealed class EcBreakerTests
{
    private static EcBreaker Make() => new()
    {
        Threshold = 3,
        FirstCooldownSeconds = 15,
        MaxCooldownSeconds = 120,
    };

    [Fact]
    public void 全新实例是闭合的_读写都放行()
    {
        var b = Make();
        Assert.False(b.IsOpen);
        Assert.True(b.Allow(0, isWrite: false));
        Assert.True(b.Allow(0, isWrite: true));
        Assert.Equal(0, b.Fails);
    }

    [Fact]
    public void 失败不到阈值仍然放行()
    {
        var b = Make();
        b.Fail(1, "回显不符");
        b.Fail(2, "回显不符");

        Assert.False(b.IsOpen);
        Assert.True(b.Allow(2.1, isWrite: true));   // 还没到 3 次，写照样发
        Assert.Equal(2, b.Fails);
    }

    [Fact]
    public void 连续失败到阈值就断开_写与读都被挡()
    {
        var b = Make();
        b.Fail(1, "超时");
        b.Fail(2, "超时");
        b.Fail(3, "超时");

        Assert.True(b.IsOpen);
        Assert.False(b.Allow(3, isWrite: true));
        Assert.False(b.Allow(3, isWrite: false));   // 冷却没到，读也不发
        Assert.Equal(1, b.Opens);
    }

    [Fact]
    public void 中途成功一次_计数归零()
    {
        var b = Make();
        b.Fail(1, "x");
        b.Fail(2, "x");
        b.Success();

        Assert.Equal(0, b.Fails);
        Assert.False(b.IsOpen);

        // 归零之后又要连失败 3 次才断 —— 偶发失败永远攒不满
        b.Fail(3, "x");
        b.Fail(4, "x");
        Assert.False(b.IsOpen);
    }

    [Fact]
    public void 冷却到点只放一条探针_且只放读()
    {
        var b = Make();
        for (var i = 1; i <= 3; i++) b.Fail(i, "x");
        Assert.True(b.IsOpen);

        // 冷却中：全挡
        Assert.False(b.Allow(10, isWrite: false));
        Assert.Equal(8, b.RetryIn(10));             // 3 + 15 - 10

        // 到点：第一条读放行（占用探针位），第二条读和任何写仍然被挡
        Assert.True(b.Allow(18.5, isWrite: false));
        Assert.False(b.Allow(18.6, isWrite: false));
        Assert.False(b.Allow(18.6, isWrite: true));
    }

    [Fact]
    public void 探针成功就闭合_恢复写入()
    {
        var b = Make();
        for (var i = 1; i <= 3; i++) b.Fail(i, "x");
        Assert.True(b.Allow(20, isWrite: false));
        b.Success();

        Assert.False(b.IsOpen);
        Assert.Equal(0, b.Fails);
        Assert.True(b.Allow(20, isWrite: true));
    }

    [Fact]
    public void 探针再失败_重新断开且冷却翻倍封顶()
    {
        var b = Make();
        for (var i = 1; i <= 3; i++) b.Fail(i, "x");
        Assert.True(b.Allow(20, isWrite: false));   // 探针
        b.Fail(20, "还是不通");

        Assert.True(b.IsOpen);
        Assert.Equal(2, b.Opens);
        Assert.Equal(30, b.RetryIn(20));            // 15 × 2

        // 第二根探针 → 再翻一倍 → 60
        Assert.True(b.Allow(55, isWrite: false));
        b.Fail(55, "还是不通");
        Assert.Equal(60, b.RetryIn(55));

        // 封顶 120：继续翻不该超过上限
        Assert.True(b.Allow(120, isWrite: false));
        b.Fail(120, "还是不通");
        Assert.Equal(120, b.RetryIn(120));
    }

    [Fact]
    public void 断开时文案说清已暂停写入_并把最近原因带上()
    {
        var b = Make();
        for (var i = 1; i <= 3; i++) b.Fail(i, "回显不符（缓冲区被抢占）");

        var msg = b.BlockMessage(4);
        Assert.Contains("EC 无响应", msg);
        Assert.Contains("已暂停写入", msg);
        Assert.Contains("14 秒后重试", msg);        // 3 + 15 - 4
        Assert.Contains("回显不符", msg);           // 用户要知道到底哪儿不通
    }

    [Fact]
    public void 状态快照如实反映断开与计数()
    {
        var b = Make();
        var ok = b.State(0);
        Assert.False(ok.Open);
        Assert.Equal(0, ok.RetryInSeconds);

        for (var i = 1; i <= 3; i++) b.Fail(i, "x");
        var open = b.State(5);
        Assert.True(open.Open);
        Assert.Equal(3, open.Fails);
        Assert.Equal(1, open.Opens);
        Assert.Equal(13, open.RetryInSeconds);
    }
}
