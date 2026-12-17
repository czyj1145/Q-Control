using System.Text.Json.Nodes;
using QControl.Core.History;

namespace QControl.Tests;

/// <summary>
/// 历史曲线时间窗（presets.ui.history_window_s）的归一与点数安全阀。
/// 界面滑块、后端裁剪、/api/model/preset 校验共用 HistoryWindow，三处行为必须一致。
/// </summary>
public class HistoryWindowTests
{
    [Fact]
    public void 默认时间窗是150秒()
    {
        Assert.Equal(150, HistoryWindow.DefaultSec);
        Assert.Equal(150, HistoryWindow.Normalize(null));
        Assert.Equal(150, HistoryWindow.From(null));
        Assert.Equal(150, HistoryWindow.From(JsonValue.Create("abc")));
    }

    [Fact]
    public void 越界钳到边界()
    {
        Assert.Equal(HistoryWindow.MinSec, HistoryWindow.Normalize(0));
        Assert.Equal(HistoryWindow.MinSec, HistoryWindow.Normalize(-90));
        Assert.Equal(HistoryWindow.MaxSec, HistoryWindow.Normalize(9999));
    }

    [Fact]
    public void 按30秒刻度四舍五入()
    {
        Assert.Equal(150, HistoryWindow.Normalize(150));
        Assert.Equal(600, HistoryWindow.Normalize(600));
        Assert.Equal(1200, HistoryWindow.Normalize(1200));
        Assert.Equal(1140, HistoryWindow.Normalize(1150));
        Assert.Equal(210, HistoryWindow.Normalize(200));
        Assert.Equal(180, HistoryWindow.Normalize(170));
        Assert.Equal(30, HistoryWindow.Normalize(44));
        Assert.Equal(60, HistoryWindow.Normalize(46));
    }

    [Fact]
    public void 非有限值回默认()
    {
        Assert.Equal(150, HistoryWindow.Normalize(double.NaN));
        Assert.Equal(150, HistoryWindow.Normalize(double.PositiveInfinity));
        Assert.Equal(150, HistoryWindow.Normalize(double.NegativeInfinity));
    }

    [Fact]
    public void 配置节点读取支持整数与浮点()
    {
        Assert.Equal(300, HistoryWindow.From(JsonValue.Create(300)));
        Assert.Equal(300, HistoryWindow.From(JsonValue.Create(300.0)));
        Assert.Equal(990, HistoryWindow.From(JsonValue.Create(1000L)));
        Assert.Equal(1200, HistoryWindow.From(JsonValue.Create(5000)));
    }

    [Fact]
    public void 点数安全阀随窗口放大且不低于600()
    {
        Assert.Equal(600, HistoryWindow.MaxPoints(30));
        Assert.Equal(600, HistoryWindow.MaxPoints(150));
        Assert.Equal(1200, HistoryWindow.MaxPoints(300));
        Assert.Equal(2400, HistoryWindow.MaxPoints(600));
        Assert.Equal(4800, HistoryWindow.MaxPoints(1200));
        Assert.Equal(4800, HistoryWindow.MaxPoints(9999));
    }
}
