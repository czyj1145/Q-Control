using System.Text.Json.Nodes;
using QControl.Hal.Msr;
using QControl.Hal.Sensors;

namespace QControl.App.Tests;

/// <summary>
/// 清零请求（复位 / 恢复出厂 / 关总开关补交）里固件拒收电压写入时，
/// 功耗墙必须照常交回；普通「应用」失败仍整笔止步不动墙。
/// 只验证回包收尾规则，不碰任何 MSR / 硬件。
/// </summary>
public class CpuLimitVoltFailureTests
{
    [Fact]
    public void 普通应用电压失败不继续写功耗墙()
        => Assert.False(PowerPlans.ContinueWallAfterVoltFailure(clearVoltages: false));

    [Fact]
    public void 显式清零电压失败仍继续交回功耗墙()
        => Assert.True(PowerPlans.ContinueWallAfterVoltFailure(clearVoltages: true));

    [Fact]
    public void 清零失败但功耗墙写成时按部分完成回报()
    {
        var r = new JsonObject { ["ok"] = true, ["error"] = "旧错误" };
        PowerPlans.ApplyVoltFailureOutcome(r,
            wallRequested: true, wallApplied: true, wallError: null,
            voltError: "写后读回不一致", undervoltBlocked: true, voltApplied: null);

        Assert.True(r["ok"]!.GetValue<bool>());
        Assert.True(r["wall_written"]!.GetValue<bool>());
        Assert.True(r["volt_failed"]!.GetValue<bool>());
        Assert.True(r["undervolt_blocked"]!.GetValue<bool>());
        Assert.Equal("写后读回不一致", r["volt_error"]!.GetValue<string>());
        Assert.False(r.ContainsKey("error"));
    }

    [Fact]
    public void 清零失败且功耗墙也失败时带出两头原因()
    {
        var r = new JsonObject { ["ok"] = true };
        PowerPlans.ApplyVoltFailureOutcome(r,
            wallRequested: true, wallApplied: false, wallError: "MSR 0x610 被固件锁定",
            voltError: "写后读回不一致", undervoltBlocked: true, voltApplied: "core 0");

        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.False(r["wall_written"]!.GetValue<bool>());
        Assert.Equal("写后读回不一致；MSR 0x610 被固件锁定", r["error"]!.GetValue<string>());
        Assert.Equal("core 0", r["volt_applied"]!.GetValue<string>());
    }

    [Fact]
    public void 只清零电压时失败一律不报成功()
    {
        var r = new JsonObject { ["ok"] = true };
        PowerPlans.ApplyVoltFailureOutcome(r,
            wallRequested: false, wallApplied: false, wallError: null,
            voltError: "写后读回不一致", undervoltBlocked: true, voltApplied: null);

        Assert.False(r["ok"]!.GetValue<bool>());
        Assert.False(r["wall_written"]!.GetValue<bool>());
        Assert.Equal("写后读回不一致", r["error"]!.GetValue<string>());
    }

    [Fact]
    public void 欠压被拒时回包带出失败平面与写后读回数值()
    {
        var r = new JsonObject();
        PowerPlans.AttachUndervoltFailureDetail(r, FivrPlane.Core, -50, 0, "bios");

        Assert.Equal("Core", r["undervolt_failed_plane"]!.GetValue<string>());
        Assert.Equal(-50, r["undervolt_wanted_mv"]!.GetValue<int>());
        Assert.Equal(0, r["undervolt_readback_mv"]!.GetValue<int>());
        Assert.Equal("bios", r["undervolt_block_source"]!.GetValue<string>());

        // 没有失败平面时不带半截字段
        var none = new JsonObject();
        PowerPlans.AttachUndervoltFailureDetail(none, null, -50, 0, "bios");
        Assert.Empty(none);
    }

    [Fact]
    public void 拦截来源映射到界面可识别的标记()
    {
        Assert.Equal("memory_integrity", UndervoltBlockProbe.Wire(UndervoltBlockProbe.Source.MemoryIntegrity));
        Assert.Equal("virtualization", UndervoltBlockProbe.Wire(UndervoltBlockProbe.Source.Virtualization));
        Assert.Equal("bios", UndervoltBlockProbe.Wire(UndervoltBlockProbe.Source.Bios));
        Assert.Equal("unknown", UndervoltBlockProbe.Wire(UndervoltBlockProbe.Source.Unknown));
    }
}
