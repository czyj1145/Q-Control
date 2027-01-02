using System.IO;
using System.Text.Json.Nodes;
using QControl.Core.FanCurve;
using QControl.Core.Model;

namespace QControl.App.Tests;

public sealed class FanCurveModePresetsTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("qc-oem-fan-");

    public void Dispose()
    {
        try { _dir.Delete(recursive: true); } catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    [Fact]
    public void 新档案的曲线仍算内置默认值()
    {
        var model = new ModelStore(Path.Combine(_dir.FullName, "model.json"));
        Assert.True(FanCurveModePresets.IsUsingFactoryCurves(model));
    }

    [Fact]
    public void 改过全局曲线后不再算内置默认值()
    {
        var model = new ModelStore(Path.Combine(_dir.FullName, "model.json"));
        lock (model.SyncRoot)
        {
            if (model.Presets["fan"] is JsonObject fan)
            {
                fan["curve_cpu"] = new JsonArray
                {
                    new JsonObject { ["t"] = 50, ["d"] = 60 },
                    new JsonObject { ["t"] = 90, ["d"] = 100 },
                };
            }
            model.Save();
        }
        Assert.False(FanCurveModePresets.IsUsingFactoryCurves(model));
    }

    [Fact]
    public void 改过档位曲线后不再算内置默认值()
    {
        var model = new ModelStore(Path.Combine(_dir.FullName, "model.json"));
        lock (model.SyncRoot)
        {
            var fan = model.Presets["perf"]?["modes"]?["beast"]?["fan"] as JsonObject;
            Assert.NotNull(fan);
            fan!["cpu"] = new JsonArray { new JsonObject { ["t"] = 60, ["d"] = 70 } };
            model.Save();
        }
        Assert.False(FanCurveModePresets.IsUsingFactoryCurves(model));
    }

    // ============================================================ 档案兜底
    // 现场：卸载原厂控制中心会清掉注册表键，UserFan1/2/3 没了 ⇒「恢复风扇出厂」没有来源。
    // 兜底 = 机型档案 `fan.oem_userfan` 里作者实测的原厂默认曲线（UserFan 同格式串，键按档位名）。

    private static JsonObject Nl5ProfileFan() => new()
    {
        ["office"] = "30,30,30,30,50,60,70,100;30,30,30,30,50,60,70,100",
        ["game"] = "30,30,30,30,50,60,70,100;30,30,30,30,50,60,70,100",
        ["beast"] = "40,40,40,55,75,92,100,100;40,40,40,55,75,92,100,100",
        ["office_sys"] = "30,30,30,30,50,60,70,100",
        ["game_sys"] = "30,30,30,30,50,60,70,100",
        ["beast_sys"] = "40,40,40,55,75,92,100,100",
    };

    [Fact]
    public void 档案兜底能按档位名解析出三档()
    {
        var r = FanCurveModePresets.PreviewFromProfile(Nl5ProfileFan());
        Assert.NotNull(r);
        Assert.True(r!["ok"]?.GetValue<bool>());
        Assert.Equal("profile", r["source"]?.GetValue<string>());
        Assert.Equal(3, r["available_modes"]?.GetValue<int>());
        var modes = r["modes"]!.AsObject();
        foreach (var mode in FanCurveEngine.ModeKeys)
        {
            var one = modes[mode]!.AsObject();
            Assert.True(one["ok"]?.GetValue<bool>());
            Assert.Equal(8, one["cpu"]!.AsArray().Count);
            Assert.Equal(8, one["gpu"]!.AsArray().Count);
            Assert.NotNull(one["sys"]);     // SYS 串非全 0 ⇒ 也解析出来了
        }
    }

    [Fact]
    public void 档案里全0的档跳过不影响其它档()
    {
        var fan = Nl5ProfileFan();
        fan["beast"] = "0,0,0,0,0,0,0,0;0,0,0,0,0,0,0,0";
        var r = FanCurveModePresets.PreviewFromProfile(fan);
        Assert.NotNull(r);
        Assert.Equal(2, r!["available_modes"]?.GetValue<int>());
        Assert.False(r["modes"]!["beast"]!.AsObject()["ok"]?.GetValue<bool>());
    }

    [Fact]
    public void 档案里没有任何可用档时兜底失败()
    {
        Assert.Null(FanCurveModePresets.PreviewFromProfile(new JsonObject()));
        Assert.Null(FanCurveModePresets.PreviewFromProfile(
            new JsonObject { ["office"] = "1,2;3", ["game"] = "x", ["beast_sys"] = "9,9" }));
    }
}
