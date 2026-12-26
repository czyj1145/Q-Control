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
    public void 解锁功耗后的真实高功耗照常放行()
    {
        // 移动端可解锁功耗墙：5080 Laptop 250 W、5070 Ti Laptop 180 W，真负载伴随高频
        Assert.Equal(250, SensorSanity.GpuPowerW(250, 2200, 120));
        Assert.Equal(180, SensorSanity.GpuPowerW(180, 2100, 130));
        Assert.Equal(140, SensorSanity.GpuPowerW(140, 2400, 20));
    }

    [Fact]
    public void 低频下突发的高功耗判为驱动假值()
    {
        // 270 MHz / 空闲基线 10 W 时蹦出 180 / 590 W，是驱动遥测故障
        Assert.Null(SensorSanity.GpuPowerW(180, 270, 10));
        Assert.Null(SensorSanity.GpuPowerW(590.01, 270, 10));
        Assert.Null(SensorSanity.GpuPowerW(752.67, 270, null));
        Assert.Null(SensorSanity.GpuPowerW(5000, 270, 10));
        Assert.Null(SensorSanity.GpuPowerW(double.NaN, 270, 10));

        // 同一低频状态下，贴近基线的正常读数照常保留
        Assert.Equal(10.3, SensorSanity.GpuPowerW(10.3, 270, 10));
        Assert.Equal(86.6, SensorSanity.GpuPowerW(86.6, 270, 10));

        // 频率读不到时不做低频判据，只走绝对上界（不误杀）
        Assert.Equal(180, SensorSanity.GpuPowerW(180, null, 10));
        Assert.Null(SensorSanity.GpuPowerW(5000, null, 10));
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
