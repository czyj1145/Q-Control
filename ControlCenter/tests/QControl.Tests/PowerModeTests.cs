using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 插拔电源自动切档的判断规则（<see cref="PowerModePolicy"/>）。
///
/// 这些结论每一条都对应一个真机上会出问题的场景，不是"为了凑覆盖率":
///   · 已经在办公档还写一次 = 平白多一次高危 EC 写；
///   · 认不出当前档还硬切 = 把未知状态当成 game/beast 处理，风扇曲线会跟着换一张；
///   · 插回电把 office 当"原档"恢复 = 用户永远回不到自己那一档；
///   · 用户在电池上自己换了档，插回电还被改回去 = 替他做决定。
/// </summary>
public class PowerModePolicyTests
{
    [Theory]
    [InlineData("game")]
    [InlineData("beast")]
    public void 拔电时切到办公档(string current)
        => Assert.Equal(PowerModePolicy.Office, PowerModePolicy.TargetOnBattery(current));

    [Fact]
    public void 本来就在办公档就不再写()
        => Assert.Null(PowerModePolicy.TargetOnBattery("office"));

    [Fact]
    public void 认不出当前档就不动()
        => Assert.Null(PowerModePolicy.TargetOnBattery(null));

    [Theory]
    [InlineData("game")]
    [InlineData("beast")]
    public void 插回电恢复拔电前那一档(string remembered)
        => Assert.Equal(remembered, PowerModePolicy.TargetOnAc(remembered, "office"));

    [Fact]
    public void 没记过原档就不恢复()
        => Assert.Null(PowerModePolicy.TargetOnAc(null, "office"));

    [Fact]
    public void 原档就是办公档不算恢复()
        => Assert.Null(PowerModePolicy.TargetOnAc("office", "office"));

    [Fact]
    public void 已经在原档就不重复写()
        => Assert.Null(PowerModePolicy.TargetOnAc("game", "game"));

    [Fact]
    public void 电池上用户换了档则作废旧的原档()
        => Assert.True(PowerModePolicy.UserTookOver("beast", "game"));

    [Fact]
    public void 还在办公档时不算用户接管()
        => Assert.False(PowerModePolicy.UserTookOver("office", "game"));

    [Fact]
    public void 没记过原档时谈不上接管()
        => Assert.False(PowerModePolicy.UserTookOver("beast", null));

    [Fact]
    public void 读不到当前档时不敢判成接管()
        => Assert.False(PowerModePolicy.UserTookOver(null, "game"));

    [Fact]
    public void 拔电切换没写成时不算用户接管()
        => Assert.False(PowerModePolicy.UserTookOver("game", "game"));

    // ================================================================ 开机恢复上次档位
    // 固件按档位给 GPU 的 TGP 墙：开机不重放一次 0x0300，显卡就按默认档限
    // （G16 Pro 上是开机 100 W、点一次狂暴才 145 W）。热重启时 EC 的 APMD 会保留
    // 上一档（曙光16 上读回已是狂暴、界面也显示狂暴），但功耗墙仍是默认约 90 W，
    // 所以判据不能按"EC 读回已在那一档"跳过。

    [Theory]
    [InlineData("office", "game")]
    [InlineData("game", "office")]
    [InlineData("beast", "office")]
    [InlineData("beast", "game")]
    public void 开机恢复成上次选的那一档(string last, string current)
        => Assert.Equal(last, PowerModePolicy.BootRestoreTarget(last, current));

    [Fact]
    public void 从没选过档位就什么都不写()
        => Assert.Null(PowerModePolicy.BootRestoreTarget(null, "office"));

    [Theory]
    [InlineData("beast")]
    [InlineData("game")]
    public void 档位记忆丢失但当前停在非默认档时按当前档重放(string current)
    {
        // 恢复出厂 / 手改配置会抹掉 last_mode，而 EC 的 APMD 还在狂暴 / 游戏档：
        // 不重写同一帧 0x0300，固件按档给的显卡功耗墙就停在默认约 90 W。
        Assert.Equal(current, PowerModePolicy.BootRestoreTarget(null, current));
    }

    [Fact]
    public void 上次档位认不出就什么都不写()
        => Assert.Null(PowerModePolicy.BootRestoreTarget("custom", "office"));

    [Fact]
    public void 上次档位认不出但当前停在非默认档时按当前档重放()
        => Assert.Equal("beast", PowerModePolicy.BootRestoreTarget("custom", "beast"));

    [Theory]
    [InlineData("beast")]
    [InlineData("game")]
    public void 没有本程序记忆时沿用原厂记录的档位(string oem)
    {
        // 原厂控制中心把最后选的档记在注册表 ModeBeforeDC，重启后按它重放 0x0300；
        // 换用本控制中心或恢复出厂清掉 last_mode 后，应沿用原厂这份记忆。
        Assert.Equal(oem, PowerModePolicy.BootRestoreTarget(null, "office", oem));
        Assert.Equal(oem, PowerModePolicy.BootRestoreTarget("custom", "office", oem));
    }

    [Fact]
    public void 原厂记录办公档时按办公档重放()
        => Assert.Equal("office", PowerModePolicy.BootRestoreTarget(null, "office", "office"));

    [Fact]
    public void 原厂记录认不出时退回当前非默认档()
    {
        Assert.Equal("beast", PowerModePolicy.BootRestoreTarget(null, "beast", "custom"));
        Assert.Null(PowerModePolicy.BootRestoreTarget(null, "office", "custom"));
    }

    [Fact]
    public void 本程序记忆优先于原厂记录()
        => Assert.Equal("game", PowerModePolicy.BootRestoreTarget("game", "office", "beast"));

    [Fact]
    public void 原厂记录认不出时退回本程序记忆()
        => Assert.Equal("game", PowerModePolicy.BootRestoreTarget("game", "office", "custom"));

    [Fact]
    public void 两边记忆不一致且EC读回等于原厂那份时跟原厂()
    {
        // 本程序选过 game，之后原厂切到 beast 只更新 ModeBeforeDC（不更新 last_mode）：
        // 热重启 EC 保留 beast，读回正好等于原厂那份 ⇒ 原厂后来切过档，跟原厂。
        Assert.Equal("beast", PowerModePolicy.BootRestoreTarget("game", "beast", "beast"));
    }

    [Fact]
    public void 两边记忆不一致且EC读回不是原厂那份时仍按本程序记忆()
        => Assert.Equal("game", PowerModePolicy.BootRestoreTarget("game", "office", "beast"));

    [Theory]
    [InlineData("office")]
    [InlineData("game")]
    [InlineData("beast")]
    public void 开机读回已在那一档仍要重放一次(string mode)
    {
        // 热重启 APMD 保留上一档，但显卡功耗墙被固件重置成默认：
        // 再点一次同一档（重写 0x0300）能恢复，证明缺的就是这次重放。
        Assert.Equal(mode, PowerModePolicy.BootRestoreTarget(mode, mode));
    }

    [Fact]
    public void 读不到当前档时不替用户判定()
    {
        // null 表示"这一拍没读到"，不是"当前是别的档" —— 判定留给上层：等下一拍，
        // 等不到就这次开机不动硬件。
        Assert.Null(PowerModePolicy.BootRestoreTarget("beast", null));
    }

    [Fact]
    public void 开机重放不弹OSD_运行中自动切档仍提示()
    {
        // 开机恢复是程序内部重放，用户没做任何操作；弹「性能模式」OSD 会让人以为是 bug。
        Assert.False(PowerModePolicy.AutoSwitchShowsOsd(bootReplay: true));
        Assert.True(PowerModePolicy.AutoSwitchShowsOsd(bootReplay: false));
    }

    [Fact]
    public void 供电形态未确认时等待下一拍而不是按电池跳过()
    {
        // 刚开机电池驱动还没就绪（plugged 缺席），或插电读数偶发抖动 1~2 秒：
        // 只有已确认的读数才能下结论，null 必须继续等（否则本次开机永久放弃恢复档位）。
        Assert.Equal(PowerModePolicy.BootPowerVerdict.Wait, PowerModePolicy.BootPower(null));
        Assert.Equal(PowerModePolicy.BootPowerVerdict.Apply, PowerModePolicy.BootPower(true));
        Assert.Equal(PowerModePolicy.BootPowerVerdict.SkipBattery,
                     PowerModePolicy.BootPower(false));
    }

    // ================================================================ 翻转确认门
    // 2026-11-17：本机 ACLineStatus 偶发报 0 一秒多（实测 0.92 / 1.40 / 1.69 / 1.72 秒），
    // 每次都让程序"自己切到了办公模式"。判据要求新读数连续保持够久才算一次插拔。

    [Fact]
    public void 刚翻过来的读数不算数()
        => Assert.False(PowerModePolicy.FlipConfirmed(confirmed: true, plugged: false,
                                                      nowMs: 1_000, sinceMs: 900, confirmMs: 2500));

    [Fact]
    public void 保持够时长才认这次翻转()
        => Assert.True(PowerModePolicy.FlipConfirmed(confirmed: true, plugged: false,
                                                     nowMs: 3_500, sinceMs: 900, confirmMs: 2500));

    [Fact]
    public void 与已确认值一致的读数立刻可信()
        => Assert.True(PowerModePolicy.FlipConfirmed(confirmed: true, plugged: true,
                                                     nowMs: 1_000, sinceMs: 999_999, confirmMs: 2500));

    [Fact]
    public void 还没确认过任何值时要先观察()
        => Assert.False(PowerModePolicy.FlipConfirmed(confirmed: null, plugged: true,
                                                      nowMs: 10_000, sinceMs: 9_900, confirmMs: 2500));
}

/// <summary>
/// 250 ms 插电探测的锁存：连续两次才叫醒，叫醒过一次就不再重复 Set 唤醒事件。
/// 采样线程可能还在读 EC、或者那一拍恰好读不到档位，叫醒之后电池态不会立刻翻转 ——
/// 那段时间里重复唤醒会把电池档 2 秒一拍的节奏打乱（原写法每次读都用 Exchange 写成 1，
/// 于是第 3 拍又变成"只看到一次"，第 4 拍再叫一次）。
/// </summary>
public class AcProbeLatchTests
{
    [Fact]
    public void 连续两次插电只叫醒一次()
    {
        var latch = new AcProbeLatch();
        Assert.False(latch.Observe(true));      // 第一次：再等一拍确认不是抖动
        Assert.True(latch.Observe(true));       // 第二次：叫醒
        for (var i = 0; i < 20; i++)
            Assert.False(latch.Observe(true));  // 采样线程还没翻转电池态，不能重复叫
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    public void 读到电池或未知就清零重来(bool? plugged)
    {
        var latch = new AcProbeLatch();
        Assert.False(latch.Observe(true));
        Assert.False(latch.Observe(plugged));
        Assert.False(latch.Observe(true));
        Assert.True(latch.Observe(true));
    }

    [Fact]
    public void 叫醒后读到电池再回插仍只叫一次()
    {
        var latch = new AcProbeLatch();
        Assert.False(latch.Observe(true));
        Assert.True(latch.Observe(true));
        Assert.False(latch.Observe(false));
        Assert.False(latch.Observe(true));
        Assert.True(latch.Observe(true));
    }

    [Fact]
    public void 离开电池态后归零_下次回插重新确认两次()
    {
        var latch = new AcProbeLatch();
        Assert.False(latch.Observe(true));
        Assert.True(latch.Observe(true));
        latch.Reset();
        Assert.False(latch.Observe(true));
        Assert.True(latch.Observe(true));
    }
}
