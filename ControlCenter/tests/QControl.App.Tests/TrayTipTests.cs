using QControl.App.Tray;

namespace QControl.App.Tests;

/// <summary>
/// 托盘悬停提示文案的拼装判据（纯函数）。
///
/// 重点关注四条性质：
/// ① 告警永远排在最前（悬停大多是因为"刚才那条通知说有事"）；
/// ② 温度取不到就整段不写（与界面"取不到即隐藏"同一口径）；
/// ③ 模式键认不出时原样显示，不猜；
/// ④ 超长时先丢模式，绝不把告警或温度丢掉、也不截半截词。
/// </summary>
public class TrayTipTests
{
    private const string Head = "Q-Control 控制中心";

    [Fact]
    public void 一切正常时只显示温度与模式()
    {
        var tip = TrayTip.Build(76, 63, "game", Array.Empty<string>());
        Assert.Equal($"{Head}\nCPU 76 ℃ · GPU 63 ℃ · 游戏", tip);
    }

    [Fact]
    public void 告警排在最前_模式跟在温度后面()
    {
        var tip = TrayTip.Build(96, 70, "office", new[] { "温度偏高" });
        Assert.Equal($"{Head}\n⚠ 温度偏高 · CPU 96 ℃ · GPU 70 ℃ · 办公", tip);
    }

    [Fact]
    public void 多条告警用顿号连接并保持传入顺序()
    {
        var tip = TrayTip.Build(101, null, "beast", new[] { "温度危险", "风扇卡死" });
        Assert.Equal($"{Head}\n⚠ 温度危险、风扇卡死 · CPU 101 ℃ · 狂暴", tip);
    }

    [Fact]
    public void 温度读不到就整段不写_不显示占位值()
    {
        var tip = TrayTip.Build(null, null, "game", Array.Empty<string>());
        Assert.Equal($"{Head}\n游戏", tip);
    }

    [Fact]
    public void 什么都没有时只显示应用名()
    {
        var tip = TrayTip.Build(null, null, null, Array.Empty<string>());
        Assert.Equal(Head, tip);
    }

    [Theory]
    [InlineData("office", "办公")]
    [InlineData("game", "游戏")]
    [InlineData("beast", "狂暴")]
    public void 三个模式键都有中文标签(string key, string label)
    {
        var tip = TrayTip.Build(null, null, key, Array.Empty<string>());
        Assert.EndsWith(label, tip);
    }

    [Fact]
    public void 认不出的模式键原样显示不猜()
    {
        var tip = TrayTip.Build(null, null, "turbo_max", Array.Empty<string>());
        Assert.EndsWith("turbo_max", tip);
    }

    [Fact]
    public void 超长时先丢模式_告警与温度保留()
    {
        // 一条足够长把整行顶过预算的告警标题 + 正常模式
        var longAlarm = new string('警', 90);
        var tip = TrayTip.Build(96, 70, "game", new[] { longAlarm });

        Assert.DoesNotContain("游戏", tip);              // 模式被丢掉
        Assert.Contains(longAlarm, tip);                 // 告警完整保留（不截半截词）
        Assert.Contains("CPU 96 ℃", tip);                // 温度保留
        Assert.True(tip.Length <= 127);                  // szTip 缓冲上限内
    }

    [Fact]
    public void 超长到极致时硬截断_总长不超过缓冲上限()
    {
        var tip = TrayTip.Build(96, 70, "game", new[] { new string('警', 300) });
        Assert.True(tip.Length <= 127);                  // 无论多离谱的输入都塞得进 szTip
    }

    [Fact]
    public void 温度格式零点五度照常显示()
    {
        var tip = TrayTip.Build(76.5, null, null, Array.Empty<string>());
        Assert.Contains("CPU 76.5 ℃", tip);
    }
}
