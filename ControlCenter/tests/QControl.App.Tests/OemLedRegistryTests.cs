using QControl.App;

namespace QControl.App.Tests;

public class OemLedRegistryTests
{
    [Theory]
    [InlineData("office", "PowerSaving", 2)]
    [InlineData("game", "Game", 0)]
    [InlineData("beast", "HighPerformance", 1)]
    [InlineData("custom", "Custom", 3)]
    public void 灯光模式映射到原厂键名与策略枚举(string modeKey, string expectedValue, uint expectedModule)
    {
        Assert.Equal(expectedValue, OemLedRegistry.ValueNameOf(modeKey));
        Assert.Equal((uint?)expectedModule, OemLedRegistry.ModuleOf(modeKey));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("turbo")]
    [InlineData("GAME")]      // 大小写敏感：只认小写模式键
    [InlineData(" office ")]  // 不 trim
    [InlineData("auto")]
    public void 未知或空模式返回null(string? modeKey)
    {
        Assert.Null(OemLedRegistry.ValueNameOf(modeKey));
        Assert.Null(OemLedRegistry.ModuleOf(modeKey));
    }

    [Fact]
    public void 四个已知模式彼此不重复()
    {
        var modes = new[] { "office", "game", "beast", "custom" };
        Assert.Equal(modes.Length, modes.Select(m => OemLedRegistry.ValueNameOf(m)).Distinct().Count());
        Assert.Equal(modes.Length, modes.Select(m => OemLedRegistry.ModuleOf(m)).Distinct().Count());
        Assert.Equal(["PowerSaving", "Game", "HighPerformance", "Custom"], modes.Select(m => OemLedRegistry.ValueNameOf(m)));
        Assert.Equal(new uint?[] { 2, 0, 1, 3 }, modes.Select(m => OemLedRegistry.ModuleOf(m)));
    }
}
