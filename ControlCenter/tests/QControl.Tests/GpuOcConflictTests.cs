using QControl.Core.Display;

namespace QControl.Tests;

/// <summary>第三方超频工具单主人判定：拦写范围、真实大小写、无命中不误报。</summary>
public class GpuOcConflictTests
{
    [Fact]
    public void 命中微星小飞机并保留真实大小写()
    {
        var hit = GpuOcConflict.Join(["explorer.exe", "MSIAfterburner.exe", "RTSS.exe"]);
        Assert.Equal("MSIAfterburner.exe", hit);
        Assert.Contains("MSIAfterburner.exe", GpuOcConflict.Message(hit!));
    }

    [Fact]
    public void 多个工具去重且不重复()
    {
        var hit = GpuOcConflict.Join(["MSIAfterburner.exe", "msiafterburner.exe", "PrecisionX1.exe"]);
        Assert.Equal("MSIAfterburner.exe, PrecisionX1.exe", hit);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("RTSS.exe")]
    [InlineData("QControl.exe")]
    public void 仅监控或无关进程不拦写(string? names)
    {
        Assert.Null(GpuOcConflict.Join(names is null ? null : [names]));
    }
}
