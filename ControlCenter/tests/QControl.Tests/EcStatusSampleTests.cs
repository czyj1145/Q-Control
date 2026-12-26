using System.Text.Json.Nodes;
using QControl.Core.Ec;
using Xunit;

public class EcStatusSampleTests
{
    [Fact]
    public void SampleIsIndependentAndPreservesMissingAndZeroReadings()
    {
        var frame = new JsonObject
        {
            ["cpu_temp"] = 65u, ["fan3_rpm"] = 0u, ["sys_temp"] = null,
            ["raw"] = "AA BB", ["sys_zero_frame"] = true, ["sys_error"] = "timeout"
        };
        var sample = new EcStatusSample(frame, 42);
        Assert.True(JsonNode.DeepEquals(frame, sample.ToJson()));
        frame["cpu_temp"] = 12u;
        sample.ToJson()["cpu_temp"] = 90u;
        Assert.Equal(65u, sample.Reading("cpu_temp"));
        Assert.Equal(65u, sample.ToJson()["cpu_temp"]!.GetValue<uint>());
        Assert.Equal(0u, sample.Reading("fan3_rpm"));
        Assert.Null(sample.Reading("gpu_temp"));
        Assert.Null(sample.Reading("sys_temp"));
        Assert.True(sample.IsFresh(47, TimeSpan.FromSeconds(5)));
        Assert.False(sample.IsFresh(47.001, TimeSpan.FromSeconds(5)));
    }

    /// <summary>
    /// 时钟回拨（NTP 校正 / 用户改时间）时 `now` 可能小于采样时刻。
    /// 旧判据只卡上界，负年龄被当成"新鲜"，风扇曲线会一直拿回拨前的旧温度算占空比。
    /// </summary>
    [Fact]
    public void ClockRollbackMakesSampleStale()
    {
        var sample = new EcStatusSample(new JsonObject { ["cpu_temp"] = 65u }, 42);
        Assert.False(sample.IsFresh(41, TimeSpan.FromSeconds(5)));
        Assert.False(sample.IsFresh(41.999, TimeSpan.FromSeconds(5)));
        Assert.True(sample.IsFresh(42, TimeSpan.FromSeconds(5)));
        Assert.True(sample.IsFresh(43, TimeSpan.FromSeconds(5)));
    }
}
