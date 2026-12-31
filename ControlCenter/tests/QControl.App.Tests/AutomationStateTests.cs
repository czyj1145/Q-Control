using System.Text.Json.Nodes;

namespace QControl.App.Tests;

/// <summary>自动化应用层的纯逻辑辅助：温度回落与风扇基线还原。</summary>
public class AutomationStateTests
{
    [Fact]
    public void 显卡温度在EC越界时回落到原生读数()
    {
        var snap = new JsonObject
        {
            ["ec"] = new JsonObject { ["gpu_temp"] = 255 },
            ["gpu"] = new JsonObject { ["temp"] = 70.5 },
        };
        Assert.Equal(70.5, AppState.GpuTempForAutomation(snap));
    }

    [Fact]
    public void 显卡温度优先使用有效的EC读数()
    {
        var snap = new JsonObject
        {
            ["ec"] = new JsonObject { ["gpu_temp"] = 80 },
            ["gpu"] = new JsonObject { ["temp"] = 70.5 },
        };
        Assert.Equal(80, AppState.GpuTempForAutomation(snap));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData(0.0, null)]
    [InlineData(120.0, 130.0)]
    [InlineData(115.0, 115.0)]
    public void 显卡温度越界或缺失时为空(double? ec, double? native)
    {
        var snap = new JsonObject
        {
            ["ec"] = new JsonObject { ["gpu_temp"] = ec },
            ["gpu"] = new JsonObject { ["temp"] = native },
        };
        Assert.Null(AppState.GpuTempForAutomation(snap));
        Assert.Null(AppState.GpuTempForAutomation(null));
    }

    [Fact]
    public void 显卡温度上界内保留有效值()
    {
        var snap = new JsonObject { ["ec"] = new JsonObject { ["gpu_temp"] = 110 } };
        Assert.Equal(110, AppState.GpuTempForAutomation(snap));
    }

    private static JsonArray Curve(int duty) => [new JsonObject { ["t"] = 50, ["d"] = duty }];

    [Fact]
    public void 风扇基线还原关闭状态的字段并移除基线没有的键()
    {
        var baseline = new AppState.FanAutomationBaseline(
            CurveEnabled: false,
            BindMode: false,
            FixedMode: null,
            FanMode: "auto",
            CurveCpu: Curve(40),
            CurveGpu: Curve(45),
            CurveSys: null);
        var fan = new JsonObject
        {
            ["curve_enabled"] = true,
            ["enabled"] = true,
            ["bind_mode"] = false,
            ["fixed_mode"] = "game",
            ["mode"] = "auto",
            ["curve_cpu"] = Curve(80),
            ["curve_gpu"] = Curve(85),
            ["curve_sys"] = Curve(60),
            ["curve"] = Curve(80),
        };

        AppState.ApplyFanBaseline(fan, baseline);

        Assert.False((bool)fan["curve_enabled"]!);
        Assert.False((bool)fan["enabled"]!);
        Assert.False((bool)fan["bind_mode"]!);
        Assert.Null(fan["fixed_mode"]);
        Assert.Null(fan["curve_sys"]);
        Assert.Equal("auto", (string?)fan["mode"]);
        Assert.Equal(40, (int)fan["curve_cpu"]![0]!["d"]!);
        Assert.Equal(45, (int)fan["curve_gpu"]![0]!["d"]!);
        Assert.Equal(40, (int)fan["curve"]![0]!["d"]!);
    }

    [Fact]
    public void 风扇基线还原开启状态的绑定固定档与三条曲线()
    {
        var baseline = new AppState.FanAutomationBaseline(
            CurveEnabled: true,
            BindMode: true,
            FixedMode: "office",
            FanMode: "auto",
            CurveCpu: Curve(35),
            CurveGpu: Curve(38),
            CurveSys: Curve(42));
        var fan = new JsonObject
        {
            ["curve_enabled"] = false,
            ["enabled"] = false,
            ["bind_mode"] = false,
            ["mode"] = "auto",
            ["curve_cpu"] = Curve(95),
        };

        AppState.ApplyFanBaseline(fan, baseline);

        Assert.True((bool)fan["curve_enabled"]!);
        Assert.True((bool)fan["enabled"]!);
        Assert.True((bool)fan["bind_mode"]!);
        Assert.Equal("office", (string?)fan["fixed_mode"]);
        Assert.Equal(35, (int)fan["curve_cpu"]![0]!["d"]!);
        Assert.Equal(38, (int)fan["curve_gpu"]![0]!["d"]!);
        Assert.Equal(42, (int)fan["curve_sys"]![0]!["d"]!);
        Assert.Equal(35, (int)fan["curve"]![0]!["d"]!);
    }
}
