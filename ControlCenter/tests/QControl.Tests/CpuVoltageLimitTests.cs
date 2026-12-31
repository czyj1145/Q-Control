using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 欠压（MSR 0x150 的 FIVR 偏移）的取值规则。
/// 范围 -125 ~ 0 mV：下限是本机能稳住的最深档（2026-11-28 用户拍定只给到 -125），
/// 加压一律不给。钳制只碰边界，区间内的值原样保留。
/// </summary>
public class CpuVoltageLimitTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(-5, -5)]
    [InlineData(-24, -24)]
    [InlineData(-125, -125)]
    [InlineData(-130, -125)]     // 越界往里收
    [InlineData(-200, -125)]     // 老下限也要收到 -125
    public void 只钳边界且下限收到负一百二十五(int input, int expected)
        => Assert.Equal(expected, CpuVoltageLimit.Clamp(input));

    [Fact]
    public void 加压一律不给()
    {
        Assert.Equal(0, CpuVoltageLimit.Clamp(1));
        Assert.Equal(0, CpuVoltageLimit.Clamp(500));
    }

    [Fact]
    public void 钳制是幂等的()
    {
        foreach (var v in new[] { -300, -125, -125, -60, 0, 40 })
        {
            var once = CpuVoltageLimit.Clamp(v);
            Assert.Equal(once, CpuVoltageLimit.Clamp(once));
        }
    }

    [Fact]
    public void 文案_零说成不偏移_负值是毫伏()
    {
        Assert.Equal("不偏移", CpuVoltageLimit.Label(0));
        Assert.Equal("-125 mV", CpuVoltageLimit.Label(-125));
    }

    // ---- 0 = 「不偏移」= **什么都不写**（2026-12-13 用户定）----
    // 发 0 会把 BIOS / XTU / ThrottleStop 设的偏移抹掉，而 BIOS 里的设置还在 ——
    // 于是每次开机都清一遍。要清偏移只能去 BIOS 里清。

    [Fact]
    public void 不偏移时一个字节都不写()
        => Assert.Null(CpuVoltageLimit.ResolveWrite(0));

    [Fact]
    public void 没给值也是不写()
        => Assert.Null(CpuVoltageLimit.ResolveWrite(null));

    [Fact]
    public void 加压请求被钳成零后同样不写()
        => Assert.Null(CpuVoltageLimit.ResolveWrite(30));

    [Fact]
    public void 明确的欠压照写()
    {
        Assert.Equal(-5, CpuVoltageLimit.ResolveWrite(-5));
        Assert.Equal(-125, CpuVoltageLimit.ResolveWrite(-125));
        Assert.Equal(-125, CpuVoltageLimit.ResolveWrite(-200));      // 越界往里收
    }

    // 显式「复位」是另一种意图：0 要真的写进 MSR，不然界面说已归零、硬件还是旧偏移。

    [Fact]
    public void 显式复位时零要真的写下去()
    {
        Assert.Equal(0, CpuVoltageLimit.ResolveWrite(0, clear: true));
        Assert.Equal(-80, CpuVoltageLimit.ResolveWrite(-80, clear: true));
        Assert.Null(CpuVoltageLimit.ResolveWrite(null, clear: true));   // 没给这一路仍是不动
    }

    [Fact]
    public void 普通应用即使传零也不会清掉固件偏移()
        => Assert.Null(CpuVoltageLimit.ResolveWrite(0));

    // ---- 值已经在位就不再重复写（±1 mV 量化容差）----
    // 读回与目标的差在 1 mV 内视为同一档：功耗墙被锁时自动重试每 30 秒来一趟，
    // 以前会把六路欠压原样重写一遍；读不到当前值一律当"不在位"，宁可多写一次。

    [Theory]
    [InlineData(-125, -125, true)]
    [InlineData(-124, -125, true)]      // 1/1024 V 量化误差
    [InlineData(-126, -125, true)]
    [InlineData(-120, -125, false)]     // 差 5 mV = 滑块一档，必须写
    [InlineData(0, -5, false)]
    [InlineData(null, -125, false)]     // 读不到 ≠ 已经在位
    public void 已在位判据只认一毫伏容差(int? current, int target, bool expected)
        => Assert.Equal(expected, CpuVoltageLimit.AlreadyAt(current, target));

    // ---- 切套清残留：只认领「本程序自己写入」的偏移（当前读回 == 已确认提交值）----
    // BIOS / XTU / ThrottleStop 的设定对不上提交记录 ⇒ false，维持「不写」不抹外部设定；
    // 读不到、没提交过同样 false —— 宁可留着也不能把别人的设定当成自己的残留清掉。

    [Theory]
    [InlineData(-100, -100, true)]
    [InlineData(-99, -100, true)]       // 1 mV 量化容差
    [InlineData(-101, -100, true)]
    [InlineData(-50, -100, false)]      // 是外部设定（BIOS / TS），不是我们写的
    [InlineData(0, -100, false)]        // 硬件已是 0，无残留可清
    [InlineData(null, -100, false)]     // 读不到当前值：不当成自己的
    [InlineData(-100, null, false)]     // 没提交过写入：不是我们的
    [InlineData(null, null, false)]
    public void 残留认领只认与提交记录一致的读回值(int? current, int? committed, bool expected)
        => Assert.Equal(expected, CpuVoltageLimit.OwnedResidue(current, committed));
}
