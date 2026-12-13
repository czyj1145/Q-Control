using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 每档 CPU 配置（`presets.perf.modes[档].cpu`）的读写规则。
/// 关键约定：**空 = 没配过 = 跟随固件**（不许拿猜出来的值往 MSR 里写）；
/// 字段名必须与 `/api/power/cpu-limit` 的请求体一致（界面直接摊平发出去）。
/// </summary>
public class CpuProfileTests
{
    [Fact]
    public void 往返一次字段一个都不丢()
    {
        var p = new CpuProfile(55, 157, -100, -95, -100, -24, -24, 0);
        var back = CpuProfile.Parse(p.ToJson());

        Assert.NotNull(back);
        Assert.Equal(p, back);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"pl1_w\":null}")]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("\"55\"")]
    public void 空配置或不是对象一律当没配过(string json)
    {
        var node = JsonNode.Parse(json);
        Assert.Null(CpuProfile.Parse(node));
    }

    [Fact]
    public void 缺字段的配置只记有的那几项()
    {
        var p = CpuProfile.Parse(JsonNode.Parse("{\"core_mv\":-100}"));

        Assert.NotNull(p);
        Assert.Equal(-100, p!.CoreMv);
        Assert.Null(p.Pl1W);
        Assert.Null(p.SaMv);
        Assert.Equal("Core -100 mV", p.Summary());
    }

    [Fact]
    public void 手改配置越界时按钳制收进来()
    {
        var p = CpuProfile.Parse(JsonNode.Parse(
            "{\"pl1_w\":900,\"pl2_w\":5,\"core_mv\":-500,\"sa_mv\":80}"));

        Assert.NotNull(p);
        // 功耗墙只钳到**硬顶**（HardMax），不套界面默认量程 —— 别的机型原厂 PL2 可能就是
        // 200 W，套 175 会把它静默改小（2026-11-29 可移植性改造）。
        Assert.Equal(CpuPowerLimit.HardMax, p!.Pl1W);
        Assert.Equal(CpuPowerLimit.Pl2Min, p.Pl2W);
        Assert.Equal(CpuVoltageLimit.Min, p.CoreMv);     // 最深 -125
        Assert.Equal(CpuVoltageLimit.Max, p.SaMv);       // 加压一律归 0
    }

    [Fact]
    public void 摘要把墙与各路电压用中点连起来()
    {
        var p = new CpuProfile(110, 157, -125, -125, -125, -24, -24, 0);
        Assert.Equal("功耗墙 110 / 157 W · Core -125 mV · P Cache -125 mV · E Cache -125 mV · GT -24 mV · GT Unslice -24 mV · SA 不偏移",
            p.Summary());
    }

    [Fact]
    public void 只有PL2时摘要不编一个PL1出来()
    {
        var p = new CpuProfile(Pl2W: 120);
        Assert.Equal("PL2 120 W", p.Summary());
    }

    [Fact]
    public void 全空等于没配过()
        => Assert.True(new CpuProfile().IsEmpty);

    // ---- 部分保存：只提交偏离基线的字段，不许把 MSR 里的别人的值抄进配置 ----

    [Fact]
    public void 只改PL1时其余字段沿用已存配置()
    {
        var saved = new CpuProfile(55, 157, -50, -40, -30, -20, -10, 0);
        // 回包是当前 MSR 全量值：PL2 / 六路欠压都是 ThrottleStop 留下的
        var readback = new CpuProfile(80, 80, -125, -125, -125, -24, -24, 0);

        var merged = CpuProfile.MergeSaved(saved, readback, new CpuProfile(Pl1W: 80));

        Assert.Equal(80, merged.Pl1W);          // 提交了的字段取读回真值
        Assert.Equal(157, merged.Pl2W);         // 没提交的字段保留旧值
        Assert.Equal(-50, merged.CoreMv);
        Assert.Equal(-40, merged.CacheMv);
        Assert.Equal(-30, merged.ECacheMv);
        Assert.Equal(-20, merged.GtMv);
        Assert.Equal(-10, merged.GtUnsliceMv);
        Assert.Equal(0, merged.SaMv);
    }

    [Fact]
    public void 只改一路欠压时墙与其它五路不动()
    {
        var saved = new CpuProfile(110, 157, -50, -40, -30, -20, -10, 0);
        // Core 刚写入 -60 ⇒ 读回就是 -60；其余字段没提交，读回仍是 TS 留在 MSR 里的值
        var readback = new CpuProfile(110, 80, -60, -125, -125, -24, -24, 0);

        var merged = CpuProfile.MergeSaved(saved, readback, new CpuProfile(CoreMv: -60));

        Assert.Equal(110, merged.Pl1W);
        Assert.Equal(157, merged.Pl2W);
        Assert.Equal(-60, merged.CoreMv);       // 提交了的取读回真值
        Assert.Equal(-40, merged.CacheMv);      // 其余保留已存值，不是读回的 -125
        Assert.Equal(-30, merged.ECacheMv);
        Assert.Equal(-20, merged.GtMv);
        Assert.Equal(-10, merged.GtUnsliceMv);
        Assert.Equal(0, merged.SaMv);
    }

    [Fact]
    public void 显式归零不会被当成没提交()
    {
        var saved = new CpuProfile(55, 157, -50);
        var readback = new CpuProfile(55, 157, 0);

        var merged = CpuProfile.MergeSaved(saved, readback, new CpuProfile(CoreMv: 0));

        Assert.Equal(0, merged.CoreMv);
    }

    [Fact]
    public void 提交不偏移时存0而不是读回的固件基线()
    {
        // BIOS 里是 -50：写「不偏移」落成 -50，读回也是 -50。
        // 但配置要存 0（= 跟随固件），否则以后 BIOS 改成 -80，重放还会压回 -50。
        var saved = new CpuProfile(110, 157, -100);
        var readback = new CpuProfile(110, 157, -50);

        var merged = CpuProfile.MergeSaved(saved, readback, new CpuProfile(CoreMv: 0));

        Assert.Equal(0, merged.CoreMv);
        Assert.Equal(157, merged.Pl2W);        // 没提交的那几路照旧
        Assert.Null(merged.CacheMv);
    }

    [Fact]
    public void 读回失败时保留旧值不许拿null抹掉配置()
    {
        var saved = new CpuProfile(55, 157, -50);
        var readback = new CpuProfile();   // 一个真值都没读到

        var merged = CpuProfile.MergeSaved(saved, readback, new CpuProfile(Pl1W: 60));

        Assert.Equal(60, merged.Pl1W);
        Assert.Equal(157, merged.Pl2W);
        Assert.Equal(-50, merged.CoreMv);
    }

    [Fact]
    public void 没存过的套用初始值兜住未提交字段()
    {
        var initial = new CpuProfile(110, 157, 0, 0, 0, 0, 0, 0);
        // PL1 刚写入 70 ⇒ 读回 70；其余没提交，读回是 TS 的值
        var readback = new CpuProfile(70, 80, -125, -125, -125, -24, -24, 0);

        var merged = CpuProfile.MergeSaved(initial, readback, new CpuProfile(Pl1W: 70));

        Assert.Equal(70, merged.Pl1W);
        Assert.Equal(157, merged.Pl2W);
        Assert.Equal(0, merged.CoreMv);
        Assert.Equal(0, merged.GtMv);
    }
}
