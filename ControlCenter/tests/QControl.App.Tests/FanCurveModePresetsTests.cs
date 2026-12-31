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
}
