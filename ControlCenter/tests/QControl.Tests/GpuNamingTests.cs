using QControl.Core.Display;

namespace QControl.Tests;

/// <summary>
/// 显卡型号标签的裁剪规则（性能页右卡头部）。
///
/// 为什么要单独测：这一条逻辑要面对**所有** NVIDIA 命名（笔记本 / 台式 / 工作站 / 老卡），
/// 将来接别的模具还会遇到更多。一刀按位数截会截出「RTX 5070 Ti Lap」这种东西，
/// 所以只削三处固定词；这几条用例就是把"换成别的卡也不会显示错"钉住。
/// </summary>
public class GpuNamingTests
{
    [Theory]
    [InlineData("NVIDIA GeForce RTX 5070 Ti Laptop GPU", "RTX 5070 Ti Laptop")]   // 本机 / 笔记本卡
    [InlineData("NVIDIA GeForce RTX 4070", "RTX 4070")]                          // 台式卡：本来就没有 GPU 后缀
    [InlineData("NVIDIA RTX A4000 Laptop GPU", "RTX A4000 Laptop")]              // 工作站卡：没有 GeForce 这个词
    [InlineData("NVIDIA GeForce GTX 1660 Ti", "GTX 1660 Ti")]                    // 老卡：型号里带 Ti，不碰
    [InlineData("nvidia geforce rtx 3060 laptop gpu", "rtx 3060 laptop")]        // 全小写：大小写不敏感
    [InlineData("  NVIDIA  GeForce  RTX 4060 Laptop GPU  ", "RTX 4060 Laptop")]  // 连续空格 / 首尾空格
    [InlineData("AMD Radeon RX 7900 XTX", "AMD Radeon RX 7900 XTX")]             // 非 NVIDIA 命名：原样
    [InlineData("Intel(R) Iris(R) Xe Graphics", "Intel(R) Iris(R) Xe Graphics")] // 核显名：原样
    [InlineData("NVIDIA A100-SXM4-80GB", "A100-SXM4-80GB")]                      // 不以 GPU 结尾：不动
    public void 只削固定厂商词与机型后缀(string raw, string want)
        => Assert.Equal(want, GpuNaming.Short(raw));

    [Fact]
    public void 结尾的GPU必须带空格才削_GP104不能变成GP()
    {
        Assert.Equal("GP104", GpuNaming.Short("NVIDIA GeForce GP104"));
    }

    [Fact]
    public void 名字本身就叫GPU时不被削成空()
    {
        Assert.Equal("GPU", GpuNaming.Short("GPU"));
    }

    [Fact]
    public void 空名字不抛也不编()
    {
        Assert.Equal("", GpuNaming.Short(null));
        Assert.Equal("", GpuNaming.Short("   "));
    }
}
