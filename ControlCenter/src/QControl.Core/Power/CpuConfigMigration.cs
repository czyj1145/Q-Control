using System.Text.Json.Nodes;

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
