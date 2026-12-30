using System.Text.Json.Nodes;
using QControl.Core.History;

namespace QControl.Tests;

public class HistoryWindowTests
{
    [Theory]
    [InlineData(60)]
    [InlineData(150)]
    public void 两档秒数可保存和回读(int seconds)
    {
        Assert.True(HistoryWindow.IsSupported(seconds));
        Assert.Equal(seconds, HistoryWindow.From(JsonValue.Create(seconds)));
        Assert.Equal(seconds, HistoryWindow.From(JsonNode.Parse(seconds.ToString())));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(30)]
    [InlineData(60.5)]
    [InlineData(90)]
    [InlineData(300)]
    [InlineData(1200)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    public void 旧时长不允许写入且读取回到默认档(double seconds)
    {
        Assert.False(HistoryWindow.IsSupported(seconds));
        Assert.Equal(150, HistoryWindow.From(JsonValue.Create(seconds)));
    }

    [Fact]
    public void 缺少配置时保留默认窗口和回拨保护()
    {
        Assert.False(HistoryWindow.IsSupported(null));
        Assert.Equal(150, HistoryWindow.From(null));
        Assert.Equal(150, HistoryWindow.From(JsonValue.Create("abc")));
        Assert.Equal(600, HistoryWindow.MaxPoints);
    }
}
