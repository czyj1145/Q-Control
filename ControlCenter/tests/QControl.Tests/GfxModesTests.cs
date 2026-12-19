using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 显卡模式白名单（`ec.gfx_modes`）的语义闸。
///
/// 为什么值得单独钉：往 EC 写一个这台机器不存在的模式，重启后可能黑屏开机不了、
/// 只能刷 BIOS 才能救（同模具 open-revo 在 0.8.8「重要事项」里点名过）。
/// 所以 `caps.gfx_modes` 严格等于"档案作者确认过几档"，默认**一档都不声明**；
/// 未适配机型"三档都摆出来试"是界面/后端策略，见 <see cref="GfxModePolicyTests"/>。
/// </summary>
public class GfxModesTests
{
    private static Device Dev(string id)
        => new(DeviceResolver.AllProfiles.First(p => p.Id == id).Raw);

    [Fact]
    public void 本机NL5三档齐全()
    {
        var caps = Dev("quanta-nl5").Caps();
        Assert.Equal([1, 2, 3], caps["gfx_modes"]!.AsArray().Select(x => x!.GetValue<int>()).ToArray());
        Assert.True(Device.Truthy(caps["gfx_switch"]));
    }

    [Fact]
    public void 猎刃16显卡三档齐全_与NL5同口径()
    {
        // 2026-11-30 曾因没有实机确认过集显输出只列 [1,2]；2026-12-19 确认 40 系原厂控制台
        // 三档齐全（采集包 adopt-R16-20261219-122832：R16 / 板号 NLY / BIOS TP125T10 /
        // RTX 4060 / SKU 52 / a0=512）⇒ 补回 3，与同模具 NL5 同口径。
        var modes = Dev("thunderobot-leiren16").Caps()["gfx_modes"]!.AsArray()
            .Select(x => x!.GetValue<int>()).ToArray();
        Assert.Equal([1, 2, 3], modes);
    }

    [Fact]
    public void 通用档案不给任何显卡模式_哪怕它确实有这条命令()
    {
        // 档案层面仍然是"没有证据就不声明"：`caps.gfx_modes` 是**作者确认过的档位**，
        // 不是"能不能试"。未适配机型的"三档都摆出来试"是界面层的策略
        // （见 GfxModePolicyTests：`Drawable(..., verified: false)` = 1/2/3）。
        var caps = new Device(DeviceResolver.AllProfiles.First(p => p.Id == "quanta-gmwmi-generic").Raw,
                              null, true).Caps();
        Assert.True(Device.Truthy(caps["gfx_switch"]));       // "有 0x0203 这条命令"
        Assert.Empty(caps["gfx_modes"]!.AsArray());           // 但档案不替它作证
    }

    [Fact]
    public void 写总闸关掉时白名单一起清空()
    {
        var off = new Device(DeviceResolver.AllProfiles.First(p => p.Id == "quanta-nl5").Raw, null, false);
        Assert.Empty(off.Caps()["gfx_modes"]!.AsArray());
    }

    [Fact]
    public void 档案里的白名单只认一到三_升序且去重()
    {
        var spec = new EcSpec(new JsonObject
        {
            ["cmd"] = new JsonObject { ["gfx"] = "0x0203" },
            ["gfx_modes"] = new JsonArray(3, 1, 9, "2", 0, 1),
        });

        Assert.Equal([1, 2, 3], spec.GfxModes.ToArray());
    }

    [Fact]
    public void 没写白名单就是空_绝不退回三档()
    {
        var spec = new EcSpec(new JsonObject { ["cmd"] = new JsonObject { ["gfx"] = "0x0203" } });
        Assert.Empty(spec.GfxModes);
    }

    [Fact]
    public void 重新采集时不要丢掉旧档案里确认过的档位()
    {
        // 本次只观察到 1；旧档案里作者照着原厂控制台写了 1/2 ⇒ 并集保留 2。
        var profile = new JsonObject
        {
            ["caps"] = new JsonObject { ["gfx_modes"] = new JsonArray(1) },
        };
        var old = new JsonObject
        {
            ["caps"] = new JsonObject { ["gfx_modes"] = new JsonArray(1, 2) },
        };

        var kept = GuidedCaps.Merge(profile, old);

        Assert.Equal([1, 2], profile["caps"]!["gfx_modes"]!.AsArray()
                                     .Select(x => x!.GetValue<int>()).ToArray());
        Assert.Contains(kept, k => k.Contains("显卡模式 2"));
    }

    [Fact]
    public void 并集也不会凭空多出没见过的档位()
    {
        var profile = new JsonObject
        {
            ["caps"] = new JsonObject { ["gfx_modes"] = new JsonArray(1) },
        };
        var old = new JsonObject { ["caps"] = new JsonObject() };

        GuidedCaps.Merge(profile, old);

        Assert.Equal([1], profile["caps"]!["gfx_modes"]!.AsArray()
                                   .Select(x => x!.GetValue<int>()).ToArray());
    }
}
