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
}
