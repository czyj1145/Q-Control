using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http.Contract;
using QControl.App.Ui;
using QControl.Core.FanCurve;
using QControl.Core.Model;

namespace QControl.App.Tests;

public class FanSnapshotTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory();
    public void Dispose() => _dir.Delete(recursive: true);

    private sealed class NoHardware : IFanHardware
    {
        public bool WritesEnabled => false;
        public bool WritesAllowed => false;
        public bool AdminOk => false;
        public string? AdminHint => null;
        public int? DutyApplied => 53;
        public int? AppliedDutyAt(int slot) => slot == 0 ? 53 : null;
        public void SetFans(int? cpu, int? gpu, int? sys = null) => throw new InvalidOperationException();
        public (double? Cpu, double? Gpu) Temps(TimeSpan age) => throw new InvalidOperationException();
    }

    [Fact]
    public void 窗口传输与完整状态一致且不持有可变配置()
    {
        var model = new ModelStore(Path.Combine(_dir.FullName, "model.json"), probeFactorySpecs: () => new());
        using var engine = new FanCurveEngine(new NoHardware(), model);
        _ = engine.CaptureState();
        var config = model.Presets["fan"]!.AsObject();
        config["curve_cpu"] = JsonNode.Parse("""[{"t":82,"d":95},{"t":41.5,"d":33}]""");
        config["curve_gpu"] = JsonNode.Parse("""[{"t":60,"d":52}]""");
        config["curve_sys"] = new JsonArray();
        config["mode"] = "manual";
        config["debug_sys_curve"] = true;
        var snapshot = engine.CaptureState();
        var state = engine.State();
        config["curve_cpu"]![0]!["d"] = 31;
        config["mode"] = "auto";
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snapshot, UiBridge.Options);
        Assert.True(JsonNode.DeepEquals(state, JsonNode.Parse(bytes)));
        var dto = JsonSerializer.Deserialize<FanCurveStateDto>(bytes, UiBridge.Options)!;
        Assert.Equal("manual", dto.Mode);
        Assert.True(dto.DebugSysCurve);
        Assert.Equal(41.5, dto.CurveCpu![0].T);
        Assert.Equal(95, dto.Curve![1].D);
        Assert.Equal(52, dto.CurveGpu![0].D);
        Assert.Empty(dto.CurveSys!);
        Assert.Equal(53, dto.AppliedDutyCpu);
        Assert.Null(dto.AppliedDutySys);
        state["curve"]![0]!["d"] = 99;
        Assert.Equal(33, state["curve_cpu"]![0]!["d"]!.GetValue<int>());
        Assert.Equal("auto", engine.CaptureState().Fields["mode"]!.GetValue<string>());
    }
}
