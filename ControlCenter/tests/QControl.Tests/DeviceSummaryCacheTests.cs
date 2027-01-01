using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// Device 的 Caps / Summary 缓存后，对外仍必须是独立 JsonNode 树：
/// 采样线程会把 Summary 挂进快照，GUI 侧还会按运行期固件拒绝改 caps 的字段，
/// 一旦缓存被就地改动，就会污染后续所有帧。
/// </summary>
public class DeviceSummaryCacheTests
{
    private static Device Nl5() => new(DeviceResolver.AllProfiles.Single(p => p.Id == "quanta-nl5").Raw);

    [Fact]
    public void Caps_与_Summary_每次返回独立副本()
    {
        var dev = Nl5();
        var baseline = dev.Caps().ToJsonString();
        var baselineSummary = dev.Summary().ToJsonString();

        var caps = dev.Caps();
        caps["fan_manual"] = false;
        caps["injected"] = 1;
        caps["perf_modes"]!.AsArray().Clear();

        var summary = dev.Summary();
        summary["id"] = "mutated";
        summary["caps"]!["fan_curve"] = false;

        Assert.Equal(baseline, dev.Caps().ToJsonString());
        Assert.Equal(baselineSummary, dev.Summary().ToJsonString());
        Assert.Equal("quanta-nl5", dev.Summary()["id"]!.GetValue<string>());
    }

    [Fact]
    public void WithEcOverride_各自缓存互不污染()
    {
        var dev = Nl5();
        var on = dev.WithEcOverride(true);
        var off = dev.WithEcOverride(false);

        Assert.True(on.Caps()["writes"]!.GetValue<bool>());
        Assert.False(off.Caps()["writes"]!.GetValue<bool>());
        Assert.True(on.Summary()["writes_allowed"]!.GetValue<bool>());
        Assert.False(off.Summary()["writes_allowed"]!.GetValue<bool>());
        Assert.True(dev.Caps()["writes"]!.GetValue<bool>());
    }

    [Fact]
    public void ApplySku_后_Caps_与_Summary_一起刷新风扇路数()
    {
        var dev = new Device(new JsonObject
        {
            ["ec"] = new JsonObject
            {
                ["fans"] = 2,
                ["fans_by_sku"] = new JsonObject { ["0x33"] = 3 },
            },
        });
        Assert.Equal(2, dev.Caps()["fan_count"]!.GetValue<int>());
        Assert.Equal(2, dev.Summary()["caps"]!["fan_count"]!.GetValue<int>());

        Assert.True(dev.Ec.ApplySku(0x33));
        Assert.Equal(3, dev.Caps()["fan_count"]!.GetValue<int>());
        Assert.Equal(3, dev.Summary()["caps"]!["fan_count"]!.GetValue<int>());
    }

    [Fact]
    public void 并发读取与修改不会破坏缓存基线()
    {
        var dev = Nl5();
        var capsBaseline = dev.Caps().ToJsonString();
        var summaryBaseline = dev.Summary().ToJsonString();

        Parallel.For(0, 64, i =>
        {
            var caps = dev.Caps();
            caps["tag"] = i;
            var summary = dev.Summary();
            summary["caps"]!["tag"] = i;
        });

        Assert.Equal(capsBaseline, dev.Caps().ToJsonString());
        Assert.Equal(summaryBaseline, dev.Summary().ToJsonString());
        Assert.DoesNotContain("\"tag\"", capsBaseline);
        Assert.DoesNotContain("\"tag\"", summaryBaseline);
    }
}
