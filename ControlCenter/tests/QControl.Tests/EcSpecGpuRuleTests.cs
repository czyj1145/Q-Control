using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 按显卡世代定风扇路数时，多条规则重叠的判定：命中第一条就是结论，
/// 不因为它与当前路数相同而继续往下匹配。
/// </summary>
public class EcSpecGpuRuleTests
{
    private static EcSpec Spec(int fans) => new(new JsonObject
    {
        ["fans"] = fans,
        ["fans_by_gpu"] = new JsonObject
        {
            ["RTX 50"] = 3,
            ["RTX 50 SUPER"] = 2,
        },
    });

    [Fact]
    public void 首条规则同值时不让后续重叠规则改掉路数()
    {
        // 显卡名同时命中两条规则；首条已经认定三路，且与当前值相同 ⇒ 没变化。
        var spec = Spec(3);

        Assert.Null(spec.ApplyGpu("NVIDIA GeForce RTX 50 SUPER Laptop GPU"));
        Assert.Equal(3, spec.Fans);
    }

    [Fact]
    public void 首条规则不同值时照旧改路数()
    {
        var spec = Spec(2);

        Assert.Equal(3, spec.ApplyGpu("NVIDIA GeForce RTX 50 SUPER Laptop GPU"));
        Assert.Equal(3, spec.Fans);
        Assert.Equal("gpu", spec.FansSource);
    }
}
