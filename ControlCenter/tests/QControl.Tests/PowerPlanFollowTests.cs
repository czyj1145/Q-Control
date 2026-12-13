using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 「切系统模式时，Windows 电源计划要不要跟着切」。
///
/// 规则（2026-12-13）：当前计划是原厂那三条（办公 / 游戏 / 高性能，也就是档位映射自己那套）
/// 才跟；系统自带的平衡 / 节能、用户自建的方案一律保留不动。判据看名字，不看
/// `source`（那个标记按注册表 `FriendlyName` 的形态猜，自建方案也会被认成厂商的）。
/// </summary>
public class PowerPlanFollowTests
{
    private const string Balanced = "381b4222-f694-41f0-9685-ff5bb260df2e";
    private const string HighPerfStock = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";
    private const string HighPerfOem = "a9932169-f1fb-4dff-9034-fe1c4ca1886e";
    private const string Office = "11111111-2222-3333-4444-555555555555";
    private const string Custom = "99999999-8888-7777-6666-555555555555";

    private static readonly string[] Modes = ["办公", "游戏", "高性能"];

    private static (string? Guid, string? Name)[] Plans() =>
    [
        (Balanced, "平衡"),
        (HighPerfStock, "高性能"),
        (HighPerfOem, "高性能"),
        (Office, "办公"),
        (Custom, "我的方案"),
    ];

    [Theory]
    [InlineData(Office)]
    [InlineData(HighPerfOem)]
    [InlineData(HighPerfStock)]     // 同名两条：按 GUID 认定当前那条，名字一样，结果一样
    public void 当前是原厂那三条时跟着切(string guid)
        => Assert.True(PowerPlanFollow.ShouldFollow(Plans(), guid, Modes));

    [Theory]
    [InlineData(Balanced)]
    [InlineData(Custom)]
    public void 当前是系统自带或自建方案时保持不动(string guid)
        => Assert.False(PowerPlanFollow.ShouldFollow(Plans(), guid, Modes));

    [Fact]
    public void 读不到当前计划时不跟()
    {
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(), null, Modes));
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(), "", Modes));
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(), "   ", Modes));
    }

    [Fact]
    public void 当前GUID不在列表里时不跟()
        => Assert.False(PowerPlanFollow.ShouldFollow(Plans(), "0f2b1fbe-0000-4000-8000-000000000000", Modes));

    [Fact]
    public void 映射里没有计划名时不跟()
    {
        // 三档都没配 plan（或配了空串）⇒ 没有"原厂那套"可言，不动用户的计划
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(), Office, []));
        Assert.False(PowerPlanFollow.ShouldFollow(Plans(), Office, [null, "", "  "]));
    }

    [Fact]
    public void 名字两端空白与大小写不影响判断()
    {
        Assert.True(PowerPlanFollow.ShouldFollowName(" 办公 ", Modes));
        Assert.True(PowerPlanFollow.ShouldFollowName("OFFICE", ["office"]));
        Assert.False(PowerPlanFollow.ShouldFollowName(null, Modes));
        Assert.False(PowerPlanFollow.ShouldFollowName("  ", Modes));
    }

    [Fact]
    public void 同名两条高性时用当前那条的名字判()
    {
        // 当前 GUID 是原厂那条 ⇒ 名字「高性能」⇒ 跟
        Assert.Equal("高性能", PowerPlanFollow.ActiveName(Plans(), HighPerfOem));
        // 当前 GUID 读不到 ⇒ 名字也读不到，不能拿第一条凑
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

        var names = PowerPlanFollow.ModePlanNames(modes);

        // office → game → beast 的键序；beast 与 office 重名只留一条；`custom` 不是系统档
        Assert.Equal(["办公", "游戏"], names);
    }

    [Fact]
    public void 档位映射缺项或结构不对时给空表()
    {
        Assert.Empty(PowerPlanFollow.ModePlanNames(null));
        Assert.Empty(PowerPlanFollow.ModePlanNames(JsonNode.Parse("[]")));
        Assert.Empty(PowerPlanFollow.ModePlanNames(JsonNode.Parse("""{"office":{"plan":""},"game":{},"beast":null}""")));
    }
}
