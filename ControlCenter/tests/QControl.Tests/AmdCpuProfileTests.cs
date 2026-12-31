using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Tests;

public sealed class AmdCpuProfileTests
{
    [Theory]
    [InlineData(15, 15, 15, true)]
    [InlineData(95, 95, 95, true)]
    [InlineData(75, 90, 108, true)]
    [InlineData(75, 90, 120, true)]
    [InlineData(75, 90, 121, false)]
    [InlineData(96, 96, 110, false)]
    [InlineData(30, 35, 40, true)]
    [InlineData(14, 35, 40, false)]
    [InlineData(30, 36, 35, false)]
    [InlineData(96, 96, 96, false)]
    public void BoundsAndPptOrdering(int spl, int sppt, int fppt, bool expected)
        => Assert.Equal(expected, AmdCpuProfile.Valid(spl, sppt, fppt));

    [Theory]
    [InlineData(108, false)]
    [InlineData(109, true)]
    [InlineData(120, true)]
    public void ValuesAbove108RequireTheExplicitReminder(int fppt, bool expected)
        => Assert.Equal(expected, AmdCpuProfile.AboveNormalFppt(fppt));

    [Fact]
    public void RoundTripsTheThreeFields()
    {
        var p = new AmdCpuProfile(30, 35, 40);
        Assert.Equal(p, AmdCpuProfile.Parse(p.ToJson()));
        Assert.Equal("SPL 30 / sPPT 35 / fPPT 40 W", p.Summary());
    }

    [Fact]
    public void RejectsMissingOrOutOfRangeFields()
    {
        Assert.Null(AmdCpuProfile.Parse(new JsonObject { ["spl_w"] = 30, ["sppt_w"] = 35 }));
        Assert.Null(AmdCpuProfile.Parse(new JsonObject { ["spl_w"] = 30, ["sppt_w"] = 36, ["fppt_w"] = 35 }));
        Assert.Null(AmdCpuProfile.Parse(new JsonObject { ["spl_w"] = 96, ["sppt_w"] = 96, ["fppt_w"] = 96 }));
        Assert.Null(AmdCpuProfile.Parse(new JsonObject()));
        Assert.Null(AmdCpuProfile.Parse(null));
    }

    [Fact]
    public void FirmwareReadbackClampsToWritableRange()
    {
        // 9850HX 狂暴档实测 100/100/108 ⇒ 按上限收成 95/95/108
        Assert.Equal(new AmdCpuProfile(95, 95, 108), AmdCpuProfile.FromFirmware(100, 100, 108));
        // 游戏档 55/65/102 原样保留
        Assert.Equal(new AmdCpuProfile(55, 65, 102), AmdCpuProfile.FromFirmware(55, 65, 102));
        // fPPT 超 108 也收上限；sPPT 不超过 fPPT
        Assert.Equal(new AmdCpuProfile(90, 95, 108), AmdCpuProfile.FromFirmware(90, 95, 120));
        Assert.Equal(new AmdCpuProfile(15, 15, 15), AmdCpuProfile.FromFirmware(10, 10, 10));
        Assert.Null(AmdCpuProfile.FromFirmware(0, 50, 60));
        Assert.Null(AmdCpuProfile.FromFirmware(50, 0, 60));
        Assert.Null(AmdCpuProfile.FromFirmware(50, 70, 60));
        Assert.Null(AmdCpuProfile.FromFirmware(50, 60, 400));
    }
}
