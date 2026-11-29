using QControl.Core.Display;

namespace QControl.Tests;

/// <summary>
/// PCIe 链路文案（总览页显卡卡最后一行）。
///
/// 为什么单独测：这一行要同时说清「几代 / 几 lane / 多少带宽」，而带宽是按每 lane
/// 有效速率乘出来的 —— 算错一个系数就会把 Gen5 ×16 写成 32 GB/s（那是双向、或者忘了
/// 128b/130b）。另外它必须**认不出就不给**：省电时链路读数会失败，绝不能编一个
/// 「Gen0 ×0」出去。
/// </summary>
public class PcieLinkTests
{
    [Theory]
    [InlineData(5.0, 16.0, "Gen5 ×16 · 63.0 GB/s")]   // 本机 5070 Ti（Gen5 ×16）
    [InlineData(5.0, 8.0, "Gen5 ×8 · 31.5 GB/s")]     // 掉到半宽：带宽正好一半
    [InlineData(4.0, 16.0, "Gen4 ×16 · 31.5 GB/s")]   // 上一代满宽，与 Gen5 ×8 同速
    [InlineData(3.0, 16.0, "Gen3 ×16 · 15.8 GB/s")]   // 老平台/矿卡常见
    [InlineData(2.0, 4.0, "Gen2 ×4 · 2.0 GB/s")]
    [InlineData(1.0, 4.0, "Gen1 ×4 · 1.0 GB/s")]     // 省电掉到最低档
    // Gen1 ×1 正好 0.25 GB/s：.NET 的 "F1" 是 round-half-to-even ⇒ 0.2（不是 0.3）。
    // 这条钉住的是"别手写 Math.Round(…, 1)"——那会给出 0.3，与界面之外的任何换算对不上。
    [InlineData(1.0, 1.0, "Gen1 ×1 · 0.2 GB/s")]
    public void 按每lane有效速率算带宽(double gen, double width, string want)
        => Assert.Equal(want, PcieLink.Describe(gen, width));

    [Theory]
    [InlineData(null, 16.0)]      // 没读到代数
    [InlineData(5.0, null)]       // 没读到宽度
    [InlineData(0.0, 16.0)]       // 0 = 驱动没给值，不是"Gen0"
    [InlineData(7.0, 16.0)]       // 未收录的代数：不猜
    [InlineData(5.0, 0.0)]
    [InlineData(5.5, 16.0)]       // 半个 lane / 半个世代都不存在
    public void 认不出就给null_让界面整行隐藏(double? gen, double? width)
        => Assert.Null(PcieLink.Describe(gen, width));
}

/// <summary>
/// nvidia-smi 的「字段不认得」回执识别（2026-11-29）：老驱动不认 PCIe 两个查询字段时
/// 整条查询失败，错误写在 stdout。必须和"没有显卡"区分开——那六项核心读数还读得到。
/// </summary>
public class SmiQuerySupportTests
{
    [Fact]
    public void 认出本机实测的字段错误文本()
        => Assert.True(SmiQuerySupport.IsUnsupportedField(
            "Field \"pcie.link.gen.current\" is not a valid field to query.\n"));

    [Fact]
    public void 认出另一种常见写法()
        => Assert.True(SmiQuerySupport.IsUnsupportedField("Unknown query field pcie.link.width.current"));

    [Fact]
    public void 大小写不敏感()
        => Assert.True(SmiQuerySupport.IsUnsupportedField("field \"x\" IS NOT A VALID FIELD TO QUERY"));

    [Theory]
    [InlineData("")]
    [InlineData("NVIDIA-SMI has failed because it couldn't communicate with the NVIDIA driver")]
    [InlineData("No devices were found")]
    [InlineData("NVIDIA GeForce RTX 5070 Ti, 45, 12, 25.84, 1005, 2582, 12227")]
    public void 真正的显卡故障与正常数据都不误判(string text)
        => Assert.False(SmiQuerySupport.IsUnsupportedField(text));
}
