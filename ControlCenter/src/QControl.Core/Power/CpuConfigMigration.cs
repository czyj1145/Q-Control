using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Core.Power;

/// <summary>一次 CPU 配置迁移的结果（只描述改动，不碰磁盘）。</summary>
public readonly record struct CpuMigrationResult(
    bool Changed,
    int Moved = 0,
    string? Active = null,
    bool Swapped = false);

/// <summary>
/// 三套 CPU 配置的两次一次性迁移，纯树操作 —— 只改传进来的配置副本。
///
/// 与 ModelStore.UpdateAtomic 配套：调用方拿到副本上的结果，落盘成功后才发布。
/// 中途失败时原配置一个字不动，下次启动可以从头再试。
/// </summary>
public static class CpuConfigMigration
{
    private static readonly (string Key, string Mode)[] Pairs =
        [("c1", "beast"), ("c2", "game"), ("c3", "office")];

    /// <summary>
    /// 系统模式键 → 对应的 CPU 配置键（固定序 配置 1/2/3 = 狂暴/游戏/办公，与迁移同一份配对）。
    /// 「跟随系统模式」（`presets.perf.follow_cpu_config`）用它决定切到哪一套；认不出的档位返回 null。
    /// </summary>
    public static string? ConfigKeyForMode(string? modeKey)
    {
        foreach (var (key, mode) in Pairs)
            if (mode == modeKey) return key;
        return null;
    }

    /// <summary>
    /// 把旧的按档配置 `perf.modes.{beast,game,office}.cpu` 搬进 `cpu.profiles`，
    /// 同时定下 active 与「排布已规范化」标记，最后清掉旧键。
    /// 幂等：`cpu` 已经是对象时什么都不做。
    /// </summary>
    public static CpuMigrationResult MigrateLegacy(JsonObject presets, bool isAmd, string? currentMode)
    {
        if (presets["cpu"] is JsonObject) return default;

        var profiles = new JsonObject();
        var moved = 0;
        foreach (var (key, mode) in Pairs)
        {
            if (Node(presets, "perf", "modes", mode, "cpu") is not JsonObject old || old.Count == 0)
                continue;
            profiles[key] = old.DeepClone();
            moved++;
        }

        var active = isAmd ? "c1" : currentMode switch
        {
            "game" => "c2",
            "beast" => "c1",
            _ => "c3",
        };

        presets["cpu"] = new JsonObject
        {
            ["profiles"] = profiles,
            ["active"] = active,
            // 搬出来的已经是新键位（c1 = 高功耗），别让 NormalizeOrder 再对调一次。
            ["layout_rev"] = 1,
        };

        foreach (var (_, mode) in Pairs)
            Remove(presets, "perf", "modes", mode, "cpu");

        return new CpuMigrationResult(Changed: true, Moved: moved, Active: active);
    }

    /// <summary>
    /// 老口径 c1 = 办公 / c3 = 狂暴，整套对调 c1 ↔ c3 的值、名字与当前选中。
    /// 幂等靠 `cpu.layout_rev &gt;= 1`；一套都没配过只打标记。
    /// </summary>
    public static CpuMigrationResult NormalizeOrder(JsonObject presets)
    {
        var cpu = presets["cpu"] as JsonObject;
        if (cpu is null) return default;
        if (cpu["layout_rev"] is JsonValue rev && rev.TryGetValue<int>(out var r) && r >= 1)
            return default;

        var p1 = Node(cpu, "profiles", "c1");
        var p3 = Node(cpu, "profiles", "c3");
        var n1 = Text(Node(cpu, "names", "c1"));
        var n3 = Text(Node(cpu, "names", "c3"));
        var active = Text(Node(cpu, "active"));

        if (p1 is null && p3 is null && n1 is null && n3 is null)
        {
            cpu["layout_rev"] = 1;
            return new CpuMigrationResult(Changed: true);
        }

        Put(cpu, p3?.DeepClone(), "profiles", "c1");
        Put(cpu, p1?.DeepClone(), "profiles", "c3");
        Put(cpu, n3 is null ? null : JsonValue.Create(n3), "names", "c1");
        Put(cpu, n1 is null ? null : JsonValue.Create(n1), "names", "c3");
        if (active is "c1") cpu["active"] = "c3";
        else if (active is "c3") cpu["active"] = "c1";

        cpu["layout_rev"] = 1;
        return new CpuMigrationResult(Changed: true, Swapped: true);
    }

    /// <summary>
    /// 补齐已存配置里缺的那一头功耗墙（两头都缺或已经成对都不动）。
    /// 2026-12-30：启动时 MCHBAR 的 PL2 还没读进缓存，补齐三套时存成了只有 PL1 的半套墙；
    /// 而套用计划要求墙成对，切到那几套就一个字节都不发、报「没有可写入的项」。
    /// 已存的 PL1 与六路电压一个字不改，只把缺的那头按调用方给的初值补上。
    /// </summary>
    public static CpuMigrationResult BackfillMissingWalls(
        JsonObject presets, Func<string, (int? Pl1, int? Pl2)> initial)
    {
        var cpu = presets["cpu"] as JsonObject;
        var profiles = cpu is null ? null : Node(cpu, "profiles") as JsonObject;
        if (profiles is null) return default;

        var filled = 0;
        foreach (var (key, _) in Pairs)
        {
            if (profiles[key] is not JsonObject profile) continue;
            var pl1 = Int(profile["pl1_w"]);
            var pl2 = Int(profile["pl2_w"]);
            if (pl1 is null == (pl2 is null)) continue;   // 两头都缺（跟随固件）或已经成对都不动

            var init = initial(key);
            // 补回来的那一头必须能与已存的另一头组成合法配对（PL2 ≥ PL1）：
            // 否则旧存档里 PL1 高于初值 PL2 时，补齐会造出一对非法墙，
            // SetCpuLimit 的配对校验把整笔写入（连电压一起）拒掉，又回到「改不了」。
            // 补不成合法配对就保持半套，由界面按固件默认成对补全。
            if (pl1 is null && init.Pl1 is { } wantPl1
                && (pl2 is null || !CpuPowerLimit.Pl2BelowPl1(wantPl1, pl2.Value)))
            {
                profile["pl1_w"] = wantPl1;
                filled++;
            }
            else if (pl2 is null && init.Pl2 is { } wantPl2
                     && (pl1 is null || !CpuPowerLimit.Pl2BelowPl1(pl1.Value, wantPl2)))
            {
                profile["pl2_w"] = wantPl2;
                filled++;
            }
        }

        return filled > 0 ? new CpuMigrationResult(Changed: true, Moved: filled) : default;
    }

    private static int? Int(JsonNode? node)
        => Bounds.TryToDouble(node, out var v) ? (int)Math.Round(v) : null;

    private static JsonNode? Node(JsonObject root, params string[] path)
    {
        JsonNode? cur = root;
        foreach (var key in path)
        {
            if (cur is not JsonObject o || !o.TryGetPropertyValue(key, out var next)) return null;
            cur = next;
        }
        return cur;
    }

    private static void Put(JsonObject root, JsonNode? value, params string[] path)
    {
        var parent = root;
        for (var i = 0; i < path.Length - 1; i++)
        {
            if (parent[path[i]] is not JsonObject child)
            {
                child = new JsonObject();
                parent[path[i]] = child;
            }
            parent = child;
        }
        parent[path[^1]] = value;
    }

    private static void Remove(JsonObject root, params string[] path)
    {
        var parent = root;
        for (var i = 0; i < path.Length - 1; i++)
        {
            if (parent[path[i]] is not JsonObject child) return;
            parent = child;
        }
        parent.Remove(path[^1]);
    }

    private static string? Text(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s)
            ? s
            : null;
}
