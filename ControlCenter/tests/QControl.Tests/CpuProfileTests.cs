using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 每档 CPU 配置（`presets.perf.modes[档].cpu`）的读写规则。
/// 关键约定：**空 = 没配过 = 跟随固件**（不许拿猜出来的值往 MSR 里写）；
/// 字段名必须与 `/api/power/cpu-limit` 的请求体一致（界面直接摊平发出去）。
/// </summary>
public class CpuProfileTests
{
    [Fact]
    public void 往返一次字段一个都不丢()
    {
        var p = new CpuProfile(55, 157, -100, -95, -100, -24, -24, 0);
        var back = CpuProfile.Parse(p.ToJson());

        Assert.NotNull(back);
        Assert.Equal(p, back);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"pl1_w\":null}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"55\"")]
    public void 空配置或不是对象一律当没配过(string json)
    {
        var node = JsonNode.Parse(json);
        Assert.Null(CpuProfile.Parse(node));
    }

    [Fact]
    public void 缺字段的配置只记有的那几项()
    {
        var p = CpuProfile.Parse(JsonNode.Parse("{\"core_mv\":-100}"));

        Assert.NotNull(p);
        Assert.Equal(-100, p!.CoreMv);
        Assert.Null(p.Pl1W);
        Assert.Null(p.SaMv);
        Assert.Equal("Core -100 mV", p.Summary());
    }

    [Fact]
    public void 手改配置越界时按钳制收进来()
    {
        var p = CpuProfile.Parse(JsonNode.Parse(
            "{\"pl1_w\":900,\"pl2_w\":5,\"core_mv\":-500,\"sa_mv\":80}"));

        Assert.NotNull(p);
        // 功耗墙只钳到**硬顶**（HardMax），不套界面默认量程 —— 别的机型原厂 PL2 可能就是
        // 200 W，套 175 会把它静默改小（2026-11-29 可移植性改造）。
        Assert.Equal(CpuPowerLimit.HardMax, p!.Pl1W);
        Assert.Equal(CpuPowerLimit.Pl2Min, p.Pl2W);
        Assert.Equal(CpuVoltageLimit.Min, p.CoreMv);     // 最深 -125
        Assert.Equal(CpuVoltageLimit.Max, p.SaMv);       // 加压一律归 0
    }

    [Fact]
    public void 摘要把墙与各路电压用中点连起来()
    {
        var p = new CpuProfile(110, 157, -125, -125, -125, -24, -24, 0);
        Assert.Equal("功耗墙 110 / 157 W · Core -125 mV · P Cache -125 mV · E Cache -125 mV · GT -24 mV · GT Unslice -24 mV · SA 不偏移",
            p.Summary());
    }

    [Fact]
    public void 只有PL2时摘要不编一个PL1出来()
    {
        var p = new CpuProfile(Pl2W: 120);
        Assert.Equal("PL2 120 W", p.Summary());
    }

    [Fact]
    public void 全空等于没配过()
        => Assert.True(new CpuProfile().IsEmpty);
}
