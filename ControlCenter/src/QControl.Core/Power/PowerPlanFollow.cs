using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Core.Power;

/// <summary>电源计划列表里的一行（`powercfg /list` 的一份：GUID / 名字 / 来源）。</summary>
/// <param name="Source">`system` = Windows 自带（名字是 MUI 资源引用），`vendor` = 写死的文本（厂商或别的程序建的）。</param>
public readonly record struct PlanRow(string? Guid, string? Name, string? Source);

/// <summary>
/// 「切系统模式时，Windows 电源计划要不要跟着切」—— 纯判断，不碰系统。
///
/// 规则（2026-12-13）：只有**原厂那几条方案本身**才跟着档位切；别的（Windows 自带平衡 / 节能、
/// 用户自己新建的方案 —— 即使名字起得跟原厂一模一样）一律保留不动。
///
/// 判据分两层，先身份后兜底：
/// <list type="number">
/// <item><b>身份</b>：机型档案 `power.oem_plans` 记着原厂方案的 GUID（原厂随包的
///   `office.pow / Gaming.pow / HighPerformance.pow` 里带的就是这几条，与装完后
///   `powercfg /list` 一致）。当前方案 GUID 在其中 ⇒ 跟；不在 ⇒ 不跟，名字一概不看。
///   名字相同**不是**证据：复制一份原厂方案再改成同名，GUID 就是新的。</item>
/// <item><b>兜底</b>（档案没记 GUID，或记的那几条在当前系统里一条都找不到）：名字在档位映射里、
///   来源是厂商、并且这个名字只有一条厂商方案。用户另建同名方案 ⇒ 同一个名字下会有两条，
///   于是不跟 —— 这正是"同名也不能误切"的那条线。</item>
/// </list>
///
/// ⚠️ 为什么不用 `PowerPlans.SourceOf` 单独当判据：那个标记按注册表 `FriendlyName` 的形态猜
///    （`@…powrprof.dll,-15,Balanced` = 系统，写死文本 = 厂商），用户新建的方案也是写死文本。
///    它只能区分"系统自带还是别人建的"，区分不了"原厂的还是自己建的"。
/// ⚠️ 读不到当前方案（GUID 缺失、列表里找不到、来源缺失）⇒ 一律**不跟**：拿不准时不动用户的东西。
/// </summary>
public static class PowerPlanFollow
{
    /// <summary>`powercfg /list` 里"非 Windows 自带"的来源标记（见 `PowerPlans.SourceOf`）。</summary>
    public const string VendorSource = "vendor";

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
    /// 原厂方案的 GUID 白名单（机型档案 `power.oem_plans`，字符串数组）。
    /// 坏值（不是 GUID）、重复项都丢掉；档案没记就给空表 ⇒ 走兜底判据。
    /// </summary>
    public static List<Guid> OemGuids(JsonNode? power)
    {
        var list = new List<Guid>(3);
        if (power is not JsonObject o || o["oem_plans"] is not JsonArray arr) return list;

        foreach (var n in arr)
        {
            if (n is not JsonValue v || !v.TryGetValue<string>(out var s)) continue;
            if (!Guid.TryParse(s?.Trim(), out var g) || list.Contains(g)) continue;
            list.Add(g);
        }
        return list;
    }

    /// <summary>
    /// 当前方案的名字（列表里 GUID 对得上的那一行）。找不到返回 null —— 调用方据此把日志写成
    /// 「读不到当前方案」，而不是拿第一条凑。
    /// </summary>
    public static string? ActiveName(IEnumerable<PlanRow> plans, string? activeGuid)
        => RowOf(plans, activeGuid)?.Name?.Trim();

    /// <summary>
    /// 当前方案是不是「原厂那套」。
    /// </summary>
    /// <param name="plans">`powercfg /list` 的全量列表。</param>
    /// <param name="activeGuid">正在用的那条。</param>
    /// <param name="modePlanNames"><see cref="ModePlanNames"/> 的结果（兜底判据用）。</param>
    /// <param name="oemPlanGuids">机型档案 `power.oem_plans`（原厂方案的 GUID 白名单）。</param>
    public static bool ShouldFollow(IEnumerable<PlanRow> plans,
                                    string? activeGuid,
                                    IEnumerable<string?> modePlanNames,
                                    IReadOnlyCollection<Guid>? oemPlanGuids = null)
    {
        var rows = plans as IReadOnlyList<PlanRow> ?? plans.ToList();

        // ---- ① 身份：白名单里的 GUID 只要还在这台机器的列表里，就只认 GUID ----
        // （一条都找不到 ⇒ 系统重装过 / 换了厂商构建，白名单过期了，落到兜底）
        if (oemPlanGuids is { Count: > 0 } && rows.Any(r => IsIn(r.Guid, oemPlanGuids)))
            return IsIn(activeGuid, oemPlanGuids);

        // ---- ② 兜底：名字在映射里、来源是厂商、且这个名字只有一条厂商方案 ----
        var managed = Normalize(modePlanNames);
        if (managed.Count == 0) return false;

        var active = RowOf(rows, activeGuid);
        if (active is not { } row || !IsVendor(row.Source)) return false;
        if (!IsManaged(row.Name, managed)) return false;

        // 同名的厂商方案只能有一条。用户另建同名方案后这里会是 2 ⇒ 不跟（分不清哪条是原厂的，
        // 那就不动）。系统自带的同名方案不算 —— 它的来源是 `system`，不会进来。
        var sameName = rows.Count(r => IsVendor(r.Source) && NameEq(r.Name, row.Name));
        return sameName == 1;
    }

    private static PlanRow? RowOf(IEnumerable<PlanRow> plans, string? guid)
    {
        if (string.IsNullOrWhiteSpace(guid)) return null;
        var want = guid.Trim();
        foreach (var r in plans)
            if (string.Equals(r.Guid?.Trim(), want, StringComparison.OrdinalIgnoreCase)) return r;
        return null;
    }

    private static bool IsIn(string? guid, IReadOnlyCollection<Guid> set)
        => Guid.TryParse(guid?.Trim(), out var g) && set.Contains(g);

    private static bool IsVendor(string? source)
        => string.Equals(source?.Trim(), VendorSource, StringComparison.OrdinalIgnoreCase);

    private static bool NameEq(string? a, string? b)
        => !string.IsNullOrWhiteSpace(a) && string.Equals(a.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool IsManaged(string? name, IReadOnlyList<string> managedNames)
        => !string.IsNullOrWhiteSpace(name)
           && managedNames.Contains(name.Trim(), StringComparer.OrdinalIgnoreCase);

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
