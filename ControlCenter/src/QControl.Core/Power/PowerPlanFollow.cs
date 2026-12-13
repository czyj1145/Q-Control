using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Core.Power;

/// <summary>
/// 「切系统模式时，Windows 电源计划要不要跟着切」—— 纯判断，不碰系统。
///
/// 为什么要有这一层（2026-12-13）：以前切档**无条件**把电源计划也切成该档映射的那条
/// （`presets.perf.modes[档].plan`）。用户手上若是 Windows 自带的「平衡 / 节能」或自己
/// 在控制面板里建的方案，点一下档位卡、按一次 FN+3、或者拔插适配器，都会把它换掉 ——
/// 那几样是用户自己选的，不该被档位覆盖。
///
/// 现在的规则（系统模式与电源计划解耦）：
///   · 当前计划是**原厂那三条**（办公 / 游戏 / 高性能，也就是档位映射自己的那套）
///     ⇒ 跟着档位切：这三条本来就是按档切换用的，不切反而对不上；
///   · 当前计划是别的（系统自带平衡 / 节能、用户自建）⇒ 电源计划一个字节都不动，
///     只切 EC 的档位。
///
/// 判据为什么是**名字**而不是 `PowerPlans.SourceOf` 的来源标记：那个标记按注册表
/// `FriendlyName` 的形态猜（`@…powrprof.dll,-15,Balanced` = 系统，写死文本 = 厂商），
/// 用户在控制面板里「新建方案」得到的也是写死文本 ⇒ 会被认成厂商的。
/// 用「名字在档位映射里」判断，只认这一套真正按档切换的计划，自建方案不会被误切。
///
/// ⚠️ 读不到当前计划（列表里找不到、名字为空）⇒ 一律**不跟**（保持现状）。
///    与「读不到就按默认态动硬件」那条线相反的方向：拿不准时不动用户的东西。
/// </summary>
public static class PowerPlanFollow
{
    /// <summary>
    /// 档位映射里的计划名（`perf.modes[office|game|beast].plan`）。
    /// 去空白、丢空值、按序去重（模式键的顺序，日志里读起来稳定）。
    ///
    /// <paramref name="modes"/> 传 `presets.perf.modes` 的**快照**（`DeepClone`）：
    /// 这函数不持模型锁，别把活引用递进来。
    /// </summary>
    public static List<string> ModePlanNames(JsonNode? modes)
    {
        var names = new List<string>(ModeBundle.Keys.Length);
        if (modes is not JsonObject all) return names;

        foreach (var key in ModeBundle.Keys)
        {
            if (all[key] is not JsonObject mode) continue;
            if (mode["plan"] is not JsonValue v || !v.TryGetValue<string>(out var raw)) continue;
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var name = raw.Trim();
            if (!names.Contains(name, StringComparer.OrdinalIgnoreCase)) names.Add(name);
        }
        return names;
    }

    /// <summary>
    /// 当前计划是不是「按档切换的那套」。
    ///
    /// <paramref name="plans"/> = `powercfg /list` 出来的 (GUID, 名字) 列表；
    /// <paramref name="activeGuid"/> = 正在用的那条；
    /// <paramref name="modePlanNames"/> = <see cref="ModePlanNames"/> 的结果（或任何非空名字集合）。
    ///
    /// 返回 false 的四种情形都当「保持现状」：映射里没有计划名、当前 GUID 读不到、
    /// 当前 GUID 不在列表里、名字不在映射里（或名字为空）。
    /// </summary>
    public static bool ShouldFollow(IEnumerable<(string? Guid, string? Name)> plans,
                                    string? activeGuid,
                                    IEnumerable<string?> modePlanNames)
    {
        var managed = Normalize(modePlanNames);
        if (managed.Count == 0) return false;

        return IsManaged(ActiveName(plans, activeGuid), managed);
    }

    /// <summary>
    /// 当前计划的名字（列表里 GUID 对得上的那一行）。找不到返回 null —— 调用方据此
    /// 把日志写成「读不到当前计划」，而不是拿第一条凑。
    /// </summary>
    public static string? ActiveName(IEnumerable<(string? Guid, string? Name)> plans, string? activeGuid)
    {
        if (string.IsNullOrWhiteSpace(activeGuid)) return null;

        var want = activeGuid.Trim();
        foreach (var (guid, name) in plans)
        {
            if (string.Equals(guid?.Trim(), want, StringComparison.OrdinalIgnoreCase)) return name?.Trim();
        }
        return null;
    }

    /// <summary>名字是否属于这套受管计划（忽略大小写与两端空白；空名字一律 false）。</summary>
    public static bool IsManaged(string? name, IReadOnlyList<string> managedNames)
        => !string.IsNullOrWhiteSpace(name)
           && managedNames.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);

    /// <summary><see cref="ShouldFollow"/> 的补口：名字直接给，不去列表里找 GUID。</summary>
    public static bool ShouldFollowName(string? activeName, IEnumerable<string?> modePlanNames)
        => IsManaged(activeName, Normalize(modePlanNames));

    private static List<string> Normalize(IEnumerable<string?> names)
    {
        var list = new List<string>();
        foreach (var n in names)
        {
            if (string.IsNullOrWhiteSpace(n)) continue;
            var name = n.Trim();
            if (!list.Contains(name, StringComparer.OrdinalIgnoreCase)) list.Add(name);
        }
        return list;
    }
}
