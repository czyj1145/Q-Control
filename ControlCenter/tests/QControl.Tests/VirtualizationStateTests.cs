using QControl.Core.Devices;

namespace QControl.Tests;

public class VirtualizationStateTests
{
    [Fact]
    public void 固件开关被系统虚拟化接管时不显示未启用()
    {
        // Hyper-V / VBS 运行中：HypervisorPresent=true、固件字段反而为 false。
        var text = VirtualizationState.Describe(false, true);
        Assert.NotNull(text);
        Assert.Contains("已启用", text);
        Assert.DoesNotContain("未启用", text);
    }

    [Fact]
    public void 普通开启与关闭()
    {
        Assert.Equal("已启用", VirtualizationState.Describe(true, false));
        Assert.Equal("未启用", VirtualizationState.Describe(false, false));
    }

    [Fact]
    public void 判不了就整行隐藏()
    {
        Assert.Null(VirtualizationState.Describe(null, false));
        Assert.Null(VirtualizationState.Describe(false, null));
        Assert.Null(VirtualizationState.Describe(null, null));
    }
}
