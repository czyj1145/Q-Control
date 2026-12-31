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

    [Fact]
    public void DeviceGuard的SecurityServicesRunning数组按包含2判定()
    {
        // WMI 返回的是 uint16 数组，含 2 = HVCI（内存完整性）正在运行
        Assert.True(UndervoltBlockProbe.Contains(new ushort[] { 0, 2 }, 2));
        Assert.False(UndervoltBlockProbe.Contains(new ushort[] { 0 }, 2));
        Assert.True(UndervoltBlockProbe.Contains(2, 2));
        Assert.False(UndervoltBlockProbe.Contains(0, 2));
        Assert.True(UndervoltBlockProbe.Contains("2", 2));
        // 解析不出来时返回 null，不谎称"已确认关闭"
        Assert.Null(UndervoltBlockProbe.Contains("System.UInt16[]", 2));
        Assert.Null(UndervoltBlockProbe.Contains(null, 2));
    }

    [Fact]
    public void 拦截来源判定只在证据充分时点名BIOS()
    {
        // 注册表尚未同步、但 WMI 报 HVCI 在跑 ⇒ 点名内存完整性
        Assert.Equal(UndervoltBlockProbe.Source.MemoryIntegrity,
            UndervoltBlockProbe.Classify(false, false, true, 0, false));
        // 内存完整性没开、hypervisor 在跑 ⇒ 点名虚拟化
        Assert.Equal(UndervoltBlockProbe.Source.Virtualization,
            UndervoltBlockProbe.Classify(false, false, false, 2, true));
        // 明确确认 Windows 侧没有任何虚拟化在跑，才点名 BIOS
        Assert.Equal(UndervoltBlockProbe.Source.Bios,
            UndervoltBlockProbe.Classify(false, false, false, 0, false));
        // WMI 读不到（hypervisor 为 null）时不猜
        Assert.Equal(UndervoltBlockProbe.Source.Unknown,
            UndervoltBlockProbe.Classify(false, false, null, null, null));
    }
}
