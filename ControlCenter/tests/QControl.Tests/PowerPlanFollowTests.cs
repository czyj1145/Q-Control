using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 「切系统模式时，Windows 电源计划要不要跟着切」。
///
/// 规则（2026-12-13）：只有**原厂那几条方案本身**才跟；系统自带（平衡 / 节能 / 自带高性能）、
/// 用户自建的方案一律保留不动 —— 自建方案哪怕名字起得跟原厂一模一样，也不认。
///
/// 先身份（机型档案 `power.oem_plans` 的 GUID 白名单），白名单一条都轮不上才落到兜底
/// （名字在档位映射里 + 来源是厂商 + 同名只有一条厂商方案）。
/// </summary>
public class PowerPlanFollowTests
{
    private const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string HighPerfStock = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string HighPerfOem = "a9932169-f1fb-4dff-9034-fe1c4ca1886e";
    private const string OfficeOem = "5da85d85-eb0c-4710-a805-6da8bbcf1f02";
    private const string GameOem = "653fbb7f-248b-41d0-aa49-03fabbfd5e8e";

    /// <summary>用户自建、起名叫「高性能」的那条（GUID 不是原厂的）。</summary>
    private const string HighPerfMine = "1a2b3c4d-0000-4000-8000-000000000001";

    private static readonly string[] Modes = ["办公", "游戏", "高性能"];

    private static readonly Guid[] OemGuids =
        [Guid.Parse(OfficeOem), Guid.Parse(GameOem), Guid.Parse(HighPerfOem)];

    private static List<PlanRow> Plans(bool withMySameNamePlan = false)
    {
        var list = new List<PlanRow>
        {
            new(Balanced, "平衡", "system"),
            new(HighPerfStock, "高性能", "system"),
            new(HighPerfOem, "高性能", "vendor"),
            new(OfficeOem, "办公", "vendor"),
            new(GameOem, "游戏", "vendor"),
        };
        if (withMySameNamePlan) list.Add(new(HighPerfMine, "高性能", "vendor"));
        return list;
    }

    // ================================================================ ① 身份（GUID 白名单）

    [Theory]
    [InlineData(OfficeOem)]
    [InlineData(GameOem)]
    [InlineData(HighPerfOem)]
    public void 当前是原厂那条时跟着切(string guid)
        => Assert.True(PowerPlanFollow.ShouldFollow(Plans(), guid, Modes, OemGuids));

    [Fact]
    public void 自建的同名方案不跟_名字一样也没用()
    {
        // 关键场景：复制一份原厂方案、名字也起成「高性能」—— GUID 不同 ⇒ 不跟
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(true), HighPerfMine, Modes, OemGuids));
    }

    [Theory]
    [InlineData(Balanced)]
    [InlineData(HighPerfStock)]
    public void 系统自带的方案不跟_哪怕名字在映射里(string guid)
        => Assert.False(PowerPlanFollow.ShouldFollow(Plans(), guid, Modes, OemGuids));

    [Fact]
    public void 白名单里的GUID一条都不在列表里时落到兜底()
    {
        // 系统重装 / 换了厂商构建：白名单过期，改成按「唯一厂商同名方案」判
        Guid[] stale = [Guid.Parse("0f2b1fbe-0000-4000-8000-000000000000")];

        Assert.True(PowerPlanFollow.ShouldFollow(Plans(), OfficeOem, Modes, stale));
        // 有用户自建的同名方案 ⇒ 兜底分不清哪条是原厂的 ⇒ 不跟
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(true), HighPerfOem, Modes, stale));
    }

    // ================================================================ ② 兜底（档案没记 GUID）

    [Fact]
    public void 兜底_唯一厂商同名方案时跟()
    {
        Assert.True(PowerPlanFollow.ShouldFollow(Plans(), OfficeOem, Modes));
        // 系统自带的高性能不算「厂商同名」，所以高性能这一档仍然唯一
        Assert.True(PowerPlanFollow.ShouldFollow(Plans(), HighPerfOem, Modes));
    }

    [Fact]
    public void 兜底_同名有两条厂商方案时不跟()
    {
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(true), HighPerfOem, Modes));
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(true), HighPerfMine, Modes));
    }

    [Fact]
    public void 兜底_当前是系统方案时不跟()
    {
        // 映射里有个同名的高性能，但当前这条来源是系统 ⇒ 不是原厂那条
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(), HighPerfStock, Modes));
    }

    [Fact]
    public void 兜底_名字不在映射里时不跟()
    {
        List<PlanRow> rows = [new("11111111-1111-4111-8111-111111111111", "我的方案", "vendor")];
        Assert.False(PowerPlanFollow.ShouldFollow(rows, "11111111-1111-4111-8111-111111111111", Modes));
    }

    // ================================================================ 读不到就不动

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("0f2b1fbe-0000-4000-8000-000000000000")]   // 不在列表里
    public void 读不到当前方案时不跟(string? guid)
        => Assert.False(PowerPlanFollow.ShouldFollow(Plans(), guid, Modes, OemGuids));

    [Fact]
    public void 映射里没有计划名时不跟()
    {
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(), OfficeOem, [], []));
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(), OfficeOem, [null, "", "  "], []));
    }

    [Fact]
    public void 当前方案的名字能读出来()
    {
        Assert.Equal("高性能", PowerPlanFollow.ActiveName(Plans(), HighPerfOem));
        Assert.Null(PowerPlanFollow.ActiveName(Plans(), null));
        Assert.Null(PowerPlanFollow.ActiveName(Plans(), "0f2b1fbe-0000-4000-8000-000000000000"));
    }

    // ================================================================ 配置侧的名字集合

    [Fact]
    public void 档位映射按固定键序取名字_去空去重()
    {
        var modes = JsonNode.Parse("""
        {
          "office": { "plan": "办公" },
          "game":   { "plan": " 游戏 " },
          "beast":  { "plan": "办公" },
          "custom": { "plan": "不认它" }
        }
        """);

        // office → game → beast 的键序；beast 与 office 重名只留一条；custom 不是系统档
        Assert.Equal(["办公", "游戏"], PowerPlanFollow.ModePlanNames(modes));
    }

    [Fact]
    public void 档位映射缺项或结构不对时给空表()
    {
        Assert.Empty(PowerPlanFollow.ModePlanNames(null));
        Assert.Empty(PowerPlanFollow.ModePlanNames(JsonNode.Parse("[]")));
        Assert.Empty(PowerPlanFollow.ModePlanNames(JsonNode.Parse("""{"office":{"plan":""},"game":{},"beast":null}""")));
    }

    // ================================================================ 档案侧的白名单

    [Fact]
    public void 白名单按GUID解析_坏值与重复丢掉()
    {
        var power = JsonNode.Parse("""
        {
          "dptf_pl1_by_mode": { "office": 35 },
          "oem_plans": ["5da85d85-eb0c-4710-a805-6da8bbcf1f02", "不是GUID",
                        "5DA85D85-EB0C-4710-A805-6DA8BBCF1F02", 12]
        }
        """);

        var guids = PowerPlanFollow.OemGuids(power);

        Assert.Single(guids);
        Assert.Equal(Guid.Parse(OfficeOem), guids[0]);
    }

    [Fact]
    public void 档案没记白名单时给空表()
    {
        Assert.Empty(PowerPlanFollow.OemGuids(null));
        Assert.Empty(PowerPlanFollow.OemGuids(JsonNode.Parse("""{"dptf_pl1_by_mode":{"office":35}}""")));
        Assert.Empty(PowerPlanFollow.OemGuids(JsonNode.Parse("""{"oem_plans":"5da85d85"}""")));
    }

    // ================================================================ 真档案

    /// <summary>
    /// NL5 档案必须记着原厂那三条的作用（办公 / 游戏 / 高性能）。
    /// 缺了不报错，但切档就只剩兜底判据 —— 这边钉住，免得以后改档案时把这段悄悄删掉。
    /// </summary>
    [Fact]
    public void NL5档案声明了原厂三条电源方案()
    {
        var profile = QControl.Core.Devices.DeviceResolver.AllProfiles.First(p => p.Id == "quanta-nl5");
        var guids = PowerPlanFollow.OemGuids(profile.Raw["power"]);

        Assert.Equal(3, guids.Count);
        Assert.Contains(Guid.Parse(OfficeOem), guids);
        Assert.Contains(Guid.Parse(GameOem), guids);
        Assert.Contains(Guid.Parse(HighPerfOem), guids);
    }
}
