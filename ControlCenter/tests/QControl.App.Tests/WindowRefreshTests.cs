using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Ui;
using QControl.Core.FanCurve;

namespace QControl.App.Tests;

public class WindowRefreshTests
{
    [Fact]
    public void 窗口编译配置只补缺省值()
    {
        var env = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        UiProcess.ConfigureRuntime(env);
        Assert.Equal("400", env["DOTNET_TC_CallCountThreshold"]);
        Assert.Equal("1388", env["DOTNET_TC_CallCountingDelayMs"]);
        env["DOTNET_TC_CallCountThreshold"] = "20";
        UiProcess.ConfigureRuntime(env);
        Assert.Equal("20", env["DOTNET_TC_CallCountThreshold"]);
        env.Clear();
        env["COMPlus_TC_CallCountThreshold"] = "30";
        env["COMPlus_TC_CallCountingDelayMs"] = "0";
        UiProcess.ConfigureRuntime(env);
        Assert.False(env.ContainsKey("DOTNET_TC_CallCountThreshold"));
        Assert.False(env.ContainsKey("DOTNET_TC_CallCountingDelayMs"));
    }

    [Fact]
    public void 总览只在当前名称不可用时枚举电源计划()
    {
        Assert.Equal("平衡", LocalApi.ResolvePlanName("平衡", () => throw new InvalidOperationException()));
        Assert.Equal("自定义", LocalApi.ResolvePlanName(null, () => new()
        {
            Active = "b",
            Plans = [new() { Guid = "a", Name = "平衡" }, new() { Guid = "b", Name = "自定义" }]
        }));
        Assert.Null(LocalApi.ResolvePlanName(" ", () => null));
        Assert.Null(LocalApi.ResolvePlanName(null, () => new() { Active = "a", Plans = [] }));
    }

    private static readonly FanReadings Sample = new(true, true, "auto", false,
        53, 48, null, true, 32, 2.5, 92, 4.5);

    private static LocalApi.WindowPacket RoundTrip(LocalApi.OutgoingStatus status, FanReadings? fans)
    {
        var outgoing = new LocalApi.OutgoingWindow(status, null, 150, false, null, "", 12, false, Fans: fans);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(outgoing, UiBridge.Options);
        return JsonSerializer.Deserialize<LocalApi.WindowPacket>(bytes, UiBridge.Options)!;
    }

    [Theory]
    [InlineData("dash")]
    [InlineData("sys")]
    public void 同版采样仍刷新风扇且缺测时不沿用旧值(string page)
    {
        var sender = new LocalApi(null);
        var receiver = new LocalApi(null);
        var node = JsonNode.Parse("""{"device":{"machine_trusted":true,"caps":{"ec_read":true}}}""")!.AsObject();
        var request = new LocalApi.WindowRequest(page == "dash", 0, -1, page == "sys");
        var first = sender.EncodeStatus(node, 0, request.Dash);
        Assert.True(LocalApi.WantsFanReadings(request, first, node));
        var initial = receiver.ApplyWindow(page, RoundTrip(first, Sample));
        Assert.Equal(Sample, initial.Fans);
        Assert.True(initial.DisplayFans() is
        {
            Running: true, Enabled: true, Mode: "auto", EcHurricane: false,
            AppliedDutyCpu: 53, AppliedDutyGpu: 48, AppliedDutySys: null,
            Protecting: true, MinDuty: 32, Hysteresis: 2.5, TempWall: 92, MinInterval: 4.5, Curve: null
        });

        var same = sender.EncodeStatus(node, first.Version, request.Dash);
        Assert.Null(same.Frame);
        Assert.True(LocalApi.WantsFanReadings(request, same, node));
        var next = receiver.ApplyWindow(page, RoundTrip(same, Sample with { EcHurricane = true }));
        Assert.Same(initial.Status, next.Status);
        Assert.True(next.DisplayFans()?.EcHurricane);
        Assert.Null(receiver.ApplyWindow(page, RoundTrip(same, null)).DisplayFans());

        var failed = new LocalApi.OutgoingStatus(0, false, null);
        Assert.False(LocalApi.WantsFanReadings(request, failed, node));
        var missing = receiver.ApplyWindow(page, RoundTrip(failed, Sample));
        Assert.Null(missing.Status);
        Assert.Null(missing.DisplayFans());
    }

    [Theory]
    [InlineData("dash", false, true)]
    [InlineData("sys", true, false)]
    [InlineData("dash", null, true)]
    [InlineData("cool", true, true)]
    [InlineData("set", true, true)]
    public void 非展示页或机型条件不满足时不附带读数(string page, bool? trusted, bool canRead)
    {
        var node = new JsonObject
        {
            ["device"] = new JsonObject
            {
                ["machine_trusted"] = trusted, ["caps"] = new JsonObject { ["ec_read"] = canRead }
            }
        };
        var request = new LocalApi.WindowRequest(page == "dash", 0, -1, page == "sys");
        var status = new LocalApi.OutgoingStatus(1, false, node, request.Dash);
        Assert.False(LocalApi.WantsFanReadings(request, status, node));
        Assert.Null(new LocalApi(null).ApplyWindow(page, RoundTrip(status, Sample)).Fans);
    }
}
