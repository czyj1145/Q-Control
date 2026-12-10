using QControl.Core.Sensors;

namespace QControl.Tests;

public class SensorSanityTests
{
    [Fact]
    public void 显卡功耗越界时整行隐藏()
    {
        Assert.Null(SensorSanity.GpuPowerW(null));
        Assert.Null(SensorSanity.GpuPowerW(-1));
        Assert.Null(SensorSanity.GpuPowerW(5000));
        Assert.Null(SensorSanity.GpuPowerW(double.NaN));
        Assert.Null(SensorSanity.GpuPowerW(double.PositiveInfinity));
    }

    [Fact]
    public void 显卡功耗正常范围原样保留()
    {
        Assert.Equal(0, SensorSanity.GpuPowerW(0));
        Assert.Equal(60.83, SensorSanity.GpuPowerW(60.83));
        Assert.Equal(1000, SensorSanity.GpuPowerW(1000));
    }

    [Fact]
    public void 温度占用率与频率同样过滤越界值()
    {
        Assert.Equal(52, SensorSanity.TemperatureC(52));
        Assert.Null(SensorSanity.TemperatureC(-1));
        Assert.Null(SensorSanity.TemperatureC(500));

        Assert.Equal(100, SensorSanity.Percent(100));
        Assert.Null(SensorSanity.Percent(-1));
        Assert.Null(SensorSanity.Percent(5000));

        Assert.Equal(2010, SensorSanity.ClockMhz(2010));
        Assert.Null(SensorSanity.ClockMhz(-1));
        Assert.Null(SensorSanity.ClockMhz(50000));
    }
}
