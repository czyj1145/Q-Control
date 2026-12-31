using QControl.App;

namespace QControl.App.Tests;

/// <summary>
/// EC RAM 扩展读数的合理性判定：温度 1–115 ℃、占空 0–100，
/// 不认识的键名一律拒收 —— 越界只可能是偏移不对或读数无效，宁可缺一个键也不显示错的。
/// </summary>
public class EcramSensorTests
{
    [Theory]
    [InlineData(1, true)]
    [InlineData(58, true)]
    [InlineData(115, true)]
    [InlineData(0, false)]
    [InlineData(116, false)]
    [InlineData(255, false)]
    public void 温度按1到115判定(long value, bool want)
        => Assert.Equal(want, AppState.EcramPlausible("heatsink_temp", value));

    [Theory]
    [InlineData(0, true)]
    [InlineData(41, true)]
    [InlineData(100, true)]
    [InlineData(101, false)]
    [InlineData(255, false)]
    public void 占空按0到100判定(long value, bool want)
        => Assert.Equal(want, AppState.EcramPlausible("fan1_duty", value));

    [Theory]
    [InlineData("gpu_temp2", 52)]
    [InlineData("ambient_temp", 50)]
    public void 其它温度与占空键名同样判定(string key, long value)
        => Assert.True(AppState.EcramPlausible(key, value));

    [Fact]
    public void 不认识的键名一律拒收()
    {
        Assert.False(AppState.EcramPlausible("fan1_rpm", 2855));
        Assert.False(AppState.EcramPlausible("voltage", 16934));
        Assert.False(AppState.EcramPlausible("", 58));
    }
}
