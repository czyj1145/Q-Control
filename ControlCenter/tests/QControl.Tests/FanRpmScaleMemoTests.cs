using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 转速环满量程备忘（`state\fan-rpm-peak.json`）：默认 5000，观察到更高就用更高，
/// 只升不降，越界值（脏数据）一律不吃。
/// </summary>
public sealed class FanRpmScaleMemoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "qcontrol-rpmscale-" + Guid.NewGuid().ToString("N"));
    private readonly string _path;

    public FanRpmScaleMemoTests()
    {
        Directory.CreateDirectory(_dir);
        _path = Path.Combine(_dir, "fan-rpm-peak.json");
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    private const string Key = "cfl|g16 pro|nl5";

    [Fact]
    public void 没记过就是默认5000()
    {
        var m = new FanRpmScaleMemo(_path);
        Assert.Equal(5000, m.ScaleFor(Key));
        Assert.Null(m.PeakFor(Key));
    }

    [Fact]
    public void 观察到明显更高就跟着涨()
    {
        var m = new FanRpmScaleMemo(_path);
        Assert.True(m.Observe(Key, 6040, 5900));
        Assert.Equal(6040, m.ScaleFor(Key));
    }

    [Fact]
    public void 本机满转附近不换刻度()
    {
        // 5014 / 4856 是 G16 Pro 100% 占空比的实测值：比默认 5000 高 0.3%，
        // 换刻度没有意义（环看起来一样），仍然按 5000 画、不写文件。
        var m = new FanRpmScaleMemo(_path);
        Assert.False(m.Observe(Key, 5014, 4856));
        Assert.Equal(5000, m.ScaleFor(Key));
        Assert.Null(m.PeakFor(Key));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void 低于默认值不动刻度()
    {
        var m = new FanRpmScaleMemo(_path);
        m.Observe(Key, 3000, 2800);
        Assert.Equal(5000, m.ScaleFor(Key));
        Assert.Null(m.PeakFor(Key));
    }

    [Fact]
    public void 只升不降()
    {
        var m = new FanRpmScaleMemo(_path);
        m.Observe(Key, 6040, 5900);
        Assert.Equal(6040, m.ScaleFor(Key));
        m.Observe(Key, 2000, 1900);
        Assert.Equal(6040, m.ScaleFor(Key));
    }

    [Fact]
    public void 两路取大()
    {
        var m = new FanRpmScaleMemo(_path);
        m.Observe(Key, 5200, 6100);
        Assert.Equal(6100, m.ScaleFor(Key));
    }

    [Fact]
    public void 三路取大()
    {
        // 三风扇机型第三个圈与另两个共用刻度：SYS 那路先到 6100 时也得跟上。
        var m = new FanRpmScaleMemo(_path);
        Assert.True(m.Observe(Key, 5014, 4856, 6100));
        Assert.Equal(6100, m.ScaleFor(Key));
    }

    [Fact]
    public void 脏的第三路被忽略()
    {
        var m = new FanRpmScaleMemo(_path);
        Assert.False(m.Observe(Key, 5014, 4856, 99999));
        Assert.Equal(5000, m.ScaleFor(Key));
    }

    [Fact]
    public void 备忘里有非对象条目时不炸()
    {
        // 文件被手工改坏 / 旧版本写过标量：Trim 取 at 时不能把读状态这条路带崩。
        var rows = new JsonObject();
        for (var i = 0; i < 40; i++) rows[$"bad{i}"] = 1;
        File.WriteAllText(_path, new JsonObject { ["machines"] = rows }.ToJsonString());

        var m = new FanRpmScaleMemo(_path);
        Assert.True(m.Observe(Key, 6040, null));
        Assert.Equal(6040, m.ScaleFor(Key));
    }

    [Theory]
    [InlineData(99999)]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(700)]      // 低于 MinPeak，当作怠速噪声
    [InlineData(9500)]     // 高于 MaxPeak，当作串帧脏数据
    public void 越界值不吃(int rpm)
    {
        var m = new FanRpmScaleMemo(_path);
        Assert.False(m.Observe(Key, rpm, null));
        Assert.Equal(5000, m.ScaleFor(Key));
    }

    [Fact]
    public void 抖动不到20转不落盘()
    {
        var m = new FanRpmScaleMemo(_path);
        Assert.True(m.Observe(Key, 6000, null));
        Assert.False(m.Observe(Key, 6010, null));   // +10 < Hysteresis
        Assert.Equal(6000, m.ScaleFor(Key));
        Assert.True(m.Observe(Key, 6030, null));    // +30 够
        Assert.Equal(6030, m.ScaleFor(Key));
    }

    [Fact]
    public void 跨实例记得住()
    {
        new FanRpmScaleMemo(_path).Observe(Key, 6400, null);
        var again = new FanRpmScaleMemo(_path);
        Assert.Equal(6400, again.ScaleFor(Key));
    }

    [Fact]
    public void 没有机器键就不落盘()
    {
        var m = new FanRpmScaleMemo(_path);
        Assert.False(m.Observe(null, 6400, null));
        Assert.Equal(5000, m.ScaleFor(null));
        Assert.False(File.Exists(_path));
    }

    [Fact]
    public void Forget后回到默认()
    {
        var m = new FanRpmScaleMemo(_path);
        m.Observe(Key, 6040, null);
        Assert.True(m.Forget(Key));
        Assert.Equal(5000, m.ScaleFor(Key));
        Assert.Equal(5000, new FanRpmScaleMemo(_path).ScaleFor(Key));
    }

    [Fact]
    public void 两个实例各自记的峰值不会互相覆盖()
    {
        // 绿色版被拷成两份同时跑时，写盘互斥只挡住原子替换，挡不住"各自拿着旧快照写回"。
        // 先写的那台必须还在，否则用户看到的是"换过更大风扇后刻度又回到 5000"。
        var a = new FanRpmScaleMemo(_path);
        var b = new FanRpmScaleMemo(_path);

        Assert.True(a.Observe("machine|A", 6400, null));
        Assert.True(b.Observe("machine|B", 7200, null));

        var reopened = new FanRpmScaleMemo(_path);
        Assert.Equal(6400, reopened.ScaleFor("machine|A"));
        Assert.Equal(7200, reopened.ScaleFor("machine|B"));
    }

    [Fact]
    public void 文件坏了当作没记过()
    {
        File.WriteAllText(_path, "{ not json");
        var m = new FanRpmScaleMemo(_path);
        Assert.Equal(5000, m.ScaleFor(Key));
    }
}
