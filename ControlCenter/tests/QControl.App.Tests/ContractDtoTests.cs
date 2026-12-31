using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using QControl.App.Http.Contract;

namespace QControl.App.Tests;

/// <summary>
/// 接口契约夹具与 DTO 的严格对账：每个夹具必须能<b>不丢字段</b>地反序列化进对应 DTO。
///
/// 为什么要 Disallow：DTO 由 <c>spike/_gen_dtos.py</c> 从这些夹具生成，接口又按夹具逐字对齐；
/// 夹具加了字段而 DTO 没重生成时，默认选项会静默丢弃，界面读到 null 还以为是"后端没给"。
/// 这里让多出来的键直接失败，把漂移挡在提交前。
/// </summary>
public class ContractDtoTests
{
    private static string FixturePath(string name)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ControlCenter", "QControl.slnx")))
                return Path.Combine(dir.FullName, "ControlCenter", "tests", "fixtures", name);
            dir = dir.Parent;
        }
        throw new InvalidOperationException("找不到仓库根（ControlCenter/QControl.slnx）：" + AppContext.BaseDirectory);
    }

    private static readonly JsonSerializerOptions Strict = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public static IEnumerable<object[]> FixturePairs() =>
    [
        ["model.json", typeof(ModelViewDto)],
        ["device.json", typeof(DeviceReportDto)],
        ["status.json", typeof(StatusDto)],
        ["hardware.json", typeof(HardwareDto)],
        ["fancurve.json", typeof(FanCurveStateDto)],
        ["gpu_info.json", typeof(GpuInfoDto)],
        ["gpu_oc.json", typeof(GpuOcStateDto)],
        ["history.json", typeof(HistoryDto)],
        ["power_plans.json", typeof(PowerPlansDto)],
        ["app_about.json", typeof(AboutDto)],
        ["app_settings.json", typeof(AppSettingsDto)],
        ["app_update.json", typeof(UpdateDto)],
        ["app_log_usage.json", typeof(LogUsageDto)],
        ["osd.json", typeof(OsdStateDto)],
        ["automation.json", typeof(AutomationDto)],
        ["vendor_state.json", typeof(VendorStateDto)],
    ];

    [Theory]
    [MemberData(nameof(FixturePairs))]
    public void 夹具能严格反序列化进对应DTO(string file, Type dto)
    {
        var json = File.ReadAllText(FixturePath(file));
        var obj = JsonSerializer.Deserialize(json, dto, Strict);
        Assert.NotNull(obj);
    }

    [Fact]
    public void 机型夹具映射到嵌套字段()
    {
        var model = JsonSerializer.Deserialize<ModelViewDto>(
            File.ReadAllText(FixturePath("model.json")), Strict)!;
        Assert.Equal("quanta-nl5", model.Device?.Id);
        Assert.NotNull(model.Presets);
        Assert.NotNull(model.Limits);
        Assert.NotNull(model.FactorySpecs);
        Assert.Null(model.LoadError);

        var report = JsonSerializer.Deserialize<DeviceReportDto>(
            File.ReadAllText(FixturePath("device.json")), Strict)!;
        Assert.Equal("quanta-nl5", report.Device?.Id);
        Assert.Equal(56, report.Ec?.Sku);
        Assert.True(report.Ec?.FwCaps?.UserFan);
        Assert.Equal(5, report.Ec?.FanDefault?.Id);
        Assert.Contains(report.Profiles ?? [], p => p.Id == "quanta-nl5");
    }

    [Fact]
    public void 关于与历史夹具映射到标量字段()
    {
        var about = JsonSerializer.Deserialize<AboutDto>(
            File.ReadAllText(FixturePath("app_about.json")), Strict)!;
        Assert.Equal("1.0.0", about.Version);
        Assert.Equal(8765, about.Port);

        var history = JsonSerializer.Deserialize<HistoryDto>(
            File.ReadAllText(FixturePath("history.json")), Strict)!;
        Assert.Equal(150, history.Points?.Count);
        Assert.Equal(64, history.Points?[0].CpuT);
        Assert.Equal(54, history.Points?[0].GpuT);
        Assert.Equal(3157, history.Points?[0].Fan);
    }
}
