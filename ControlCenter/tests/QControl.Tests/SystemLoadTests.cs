using QControl.Core.Sensors;

namespace QControl.Tests;

public sealed class SystemLoadTests
{
    [Theory]
    [InlineData(85.0, null, true)]
    [InlineData(null, 90.0, true)]
    [InlineData(100.0, 100.0, true)]
    [InlineData(84.9, 89.9, false)]
    [InlineData(null, null, false)]
    [InlineData(0.0, 0.0, false)]
    public void 高负载按CPU或GPU任一超过水位判定(double? cpu, double? gpu, bool want)
        => Assert.Equal(want, SystemLoad.IsHigh(cpu, gpu));

    [Theory]
    [InlineData(69.9, 79.9, true)]
    [InlineData(70.0, null, false)]
    [InlineData(null, 80.0, false)]
    [InlineData(null, null, true)]
    public void 平静水位低于进入水位形成迟滞(double? cpu, double? gpu, bool want)
        => Assert.Equal(want, SystemLoad.IsCalm(cpu, gpu));

    [Fact]
    public void 持续三拍高占用才进入且只翻转一次()
    {
        var p = new LoadCadencePolicy();
        Assert.False(p.Observe(90, null));
        Assert.False(p.HighLoad);
        Assert.False(p.Observe(90, null));
        Assert.False(p.HighLoad);
        Assert.True(p.Observe(90, null));
        Assert.True(p.HighLoad);
        Assert.False(p.Observe(90, null));
        Assert.True(p.HighLoad);
    }

    [Fact]
    public void 单拍尖峰不触发高负载档()
    {
        var p = new LoadCadencePolicy();
        Assert.False(p.Observe(99, 99));
        Assert.False(p.Observe(30, 20));
        Assert.False(p.Observe(99, 99));
        Assert.False(p.Observe(30, 20));
        Assert.False(p.Observe(99, 99));
        Assert.False(p.HighLoad);
    }

    [Fact]
    public void 进入后需连续四拍平静才退出且中途回高会清零()
    {
        var p = new LoadCadencePolicy();
        for (var i = 0; i < LoadCadencePolicy.EnterTicks; i++) p.Observe(95, null);
        Assert.True(p.HighLoad);

        // 三拍平静 + 一拍又高：退出计数清零
        Assert.False(p.Observe(50, null));
        Assert.False(p.Observe(50, null));
        Assert.False(p.Observe(50, null));
        Assert.False(p.Observe(95, null));
        Assert.False(p.Observe(50, null));
        Assert.False(p.Observe(50, null));
        Assert.False(p.Observe(50, null));
        Assert.True(p.HighLoad);

        Assert.True(p.Observe(50, null));
        Assert.False(p.HighLoad);
        Assert.False(p.Observe(50, null));
        Assert.False(p.HighLoad);
    }

    [Fact]
    public void 读不到读数按平静处理不会卡在高负载档()
    {
        var p = new LoadCadencePolicy();
        for (var i = 0; i < LoadCadencePolicy.EnterTicks; i++) p.Observe(null, 95);
        Assert.True(p.HighLoad);
        for (var i = 0; i < LoadCadencePolicy.ExitTicks; i++) p.Observe(null, null);
        Assert.False(p.HighLoad);
    }

    [Fact]
    public void Reset回到初始状态()
    {
        var p = new LoadCadencePolicy();
        for (var i = 0; i < LoadCadencePolicy.EnterTicks; i++) p.Observe(95, null);
        Assert.True(p.HighLoad);
        p.Reset();
        Assert.False(p.HighLoad);
        Assert.False(p.Observe(95, null));
    }
}
