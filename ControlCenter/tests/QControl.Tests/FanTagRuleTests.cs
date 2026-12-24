using QControl.Core.FanCurve;

namespace QControl.Tests;

/// <summary>
/// 卡头标签的判定顺序。这里钉的是**三条踩过坑的优先级**，不是文案：
/// 1. 临时满转（`fan_oem_max`）不能显示成"交回失败"；
/// 2. 自定义风扇关着时，开关优先于手动；
/// 3. 手动模式下 `stuck_duty` 是用户自己的选择，不能说成"卡住"。
/// </summary>
public class FanTagRuleTests
{
    private static FanTagKind Decide(
        bool statusLoaded = true,
        bool ecPresent = true,
        bool oemMax = false,
        bool enabled = true,
        bool manual = false,
        bool running = false,
        long? stuckDuty = null,
        bool ecHurricane = false)
        => FanTagRule.Decide(statusLoaded, ecPresent, oemMax, enabled, manual, running, stuckDuty, ecHurricane);

    [Fact]
    public void 快照还没到_读取中()
        => Assert.Equal(FanTagKind.Loading, Decide(statusLoaded: false, ecPresent: false));

    [Fact]
    public void 快照到了但EC读不到_EC读取失败()
        => Assert.Equal(FanTagKind.EcFailed, Decide(ecPresent: false, enabled: false));

    // ---- 顺序 1：临时满转不是"交回失败" ----

    [Fact]
    public void 临时满转_即使EC里钉着100也说最大转速()
        => Assert.Equal(FanTagKind.OemMax, Decide(oemMax: true, enabled: false, stuckDuty: 100));

    [Fact]
    public void 临时满转_曲线开着在跑也是最大转速()
        => Assert.Equal(FanTagKind.OemMax, Decide(oemMax: true, enabled: true, running: true, stuckDuty: 100));

    [Fact]
    public void 读取中与EC失败_都排在临时满转之前()
    {
        Assert.Equal(FanTagKind.Loading, Decide(statusLoaded: false, oemMax: true));
        Assert.Equal(FanTagKind.EcFailed, Decide(ecPresent: false, oemMax: true));
    }

    // ---- 顺序 2：开关优先 ----

    [Fact]
    public void 自定义风扇关着_EC里没留值_固件控制()
        => Assert.Equal(FanTagKind.Firmware, Decide(enabled: false));

    [Fact]
    public void 自定义风扇关着_但EC里还留着值_已停写()
        => Assert.Equal(FanTagKind.StoppedStillStuck, Decide(enabled: false, stuckDuty: 45));

    [Fact]
    public void 自定义风扇关着_即便后端还说手动_也按固件控制说()
        => Assert.Equal(FanTagKind.Firmware, Decide(enabled: false, manual: true));

    // ---- 顺序 3：手动优先于"卡住" ----

    [Fact]
    public void 手动模式_曲线没跑_stuck是用户自己选的_说手动()
        => Assert.Equal(FanTagKind.Manual, Decide(manual: true, running: false, stuckDuty: 60));

    [Fact]
    public void 手动模式_但曲线居然在跑_按自动说()
        => Assert.Equal(FanTagKind.AutoRunning, Decide(manual: true, running: true, stuckDuty: 60));

    // ---- 自动档的四条 ----

    [Fact]
    public void 曲线在跑_带stuck也不显示卡住()
        => Assert.Equal(FanTagKind.AutoRunning, Decide(running: true, stuckDuty: 60));

    [Fact]
    public void 曲线没跑_EC里还钉着旧值_卡住()
        => Assert.Equal(FanTagKind.Stuck, Decide(running: false, stuckDuty: 45));

    [Fact]
    public void 曲线没跑_EC里也没有值_自动未运行()
        => Assert.Equal(FanTagKind.AutoIdle, Decide(running: false));

    [Fact]
    public void 典型现场_曲线关着交回成功_显示固件控制()
        => Assert.Equal(FanTagKind.Firmware, Decide(enabled: false, running: false, stuckDuty: null));

    // ---- 守护接管：开关关着但引擎在跑（只有 Start(force:true) 会出现）----

    [Fact]
    public void 开关关着但引擎在跑_说守护接管()
        => Assert.Equal(FanTagKind.GuardForced, Decide(enabled: false, running: true));

    [Fact]
    public void 守护接管时即使EC里钉着值也不是固件控制()
        => Assert.Equal(FanTagKind.GuardForced, Decide(enabled: false, running: true, stuckDuty: 45));

    [Fact]
    public void 守护接管压过临时满转标记()
        => Assert.Equal(FanTagKind.GuardForced, Decide(enabled: false, running: true, oemMax: true, stuckDuty: 100));

    [Fact]
    public void 开关开着且曲线在跑仍是自动()
        => Assert.Equal(FanTagKind.AutoRunning, Decide(enabled: true, running: true, stuckDuty: 60));

    [Fact]
    public void 守护接管也要让位于读取中与EC失败()
    {
        Assert.Equal(FanTagKind.Loading, Decide(statusLoaded: false, enabled: false, running: true));
        Assert.Equal(FanTagKind.EcFailed, Decide(ecPresent: false, enabled: false, running: true));
    }

    [Fact]
    public void FN1已交回EC强冷_压过自动运行()
        => Assert.Equal(FanTagKind.EcHurricane, Decide(enabled: true, running: true, ecHurricane: true));

    [Fact]
    public void FN1已交回EC强冷_也要让位于读取中与EC失败()
    {
        Assert.Equal(FanTagKind.Loading, Decide(statusLoaded: false, ecHurricane: true));
        Assert.Equal(FanTagKind.EcFailed, Decide(ecPresent: false, ecHurricane: true));
    }

    // ---- 「飓风」标签：判据是强冷真的生效，不是 FMAX 镜像 ----

    [Fact]
    public void 点了最大转速_写了满转_显示飓风()
        => Assert.True(FanTagRule.HurricaneApplied(oemMax: true, yielded: false, lastDuty: 100, maxDuty: 100));

    [Fact]
    public void FN1已交回EC由固件强冷_即使duty已清空也显示飓风()
        => Assert.True(FanTagRule.HurricaneApplied(oemMax: false, yielded: true, lastDuty: null,
                                                   maxDuty: 100, ecHurricane: true));

    [Fact]
    public void FN1飓风且最后一笔写到上限_显示飓风()
        => Assert.True(FanTagRule.HurricaneApplied(oemMax: false, yielded: true, lastDuty: 100, maxDuty: 100));

    [Fact]
    public void FN1镜像为真但引擎没写满转_不显示飓风()
    {
        // 现场：镜像=1 时转速仍可能只有 3200 —— 挂"飓风"就是假话
        Assert.False(FanTagRule.HurricaneApplied(oemMax: false, yielded: true, lastDuty: 59, maxDuty: 100));
        Assert.False(FanTagRule.HurricaneApplied(oemMax: false, yielded: true, lastDuty: null, maxDuty: 100));
    }

    [Fact]
    public void 没按FN1但温度保护把转速顶到上限_不显示飓风()
        => Assert.False(FanTagRule.HurricaneApplied(oemMax: false, yielded: false, lastDuty: 100, maxDuty: 100));

    [Fact]
    public void 满转判据缺上限配置时保守不显示()
        => Assert.False(FanTagRule.HurricaneApplied(oemMax: false, yielded: true, lastDuty: 100, maxDuty: null));
}
