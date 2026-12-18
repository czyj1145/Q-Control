using System.Text.Json.Nodes;

namespace QControl.Core.Power;

/// <summary>
/// 本机观测到的 AMD **固件功耗基线**（SPL / sPPT / fPPT，整瓦）—— `amd-power-baseline.json`。
///
/// 为什么要有（2026-12-18）：Intel 有 `FirmwarePlBook` 记开机时的 PL1/PL2，AMD 这边
/// 「恢复默认」过去只把 EC 覆盖字段写回 0，再用「数值合理」当成功 —— 那证明不了
/// 读回的就是这台机器开机时的固件值。SMU PM 表是易失的，开机后第一次读到的那一组
/// 限值就是固件下发的基线（与 Intel 0x610 同一个道理）。
///
/// ⚠️ 采集条件（缺一不可，别放宽）：
///   ① 本次开机的**第一次启动**（`BootSession.IsFresh`，uptime 回退 = 重启过）；
///   ② EC 的 0x29 / 0x2A / 0x2B **三个覆盖字段全为 0** —— 否则读到的可能是我们自己
///      上次重放进去的值，抄下来就成了「固件基线 = 我们的配置」；
///   ③ 原厂控制中心不在跑、机型已标定、管理员、EC 总闸开着。
///
/// 复位路径额外允许记一条 `source=reset`：那时 EC 字段已确认交回 0，读回值同样是固件值。
/// 这份书**只读观测，不写硬件**；手改坏了当没记过，绝不拿别的机器的数顶替。
/// </summary>
public static class AmdPowerBaseline
{
    public const string FileName = "amd-power-baseline.json";

    /// <summary>一条观测：三项限值 + 来源 + 首次观测时间 + 累计次数。</summary>
    public readonly record struct Entry(int Spl, int Sppt, int Fppt,
                                        string Source, string At, int Samples);

    public static JsonObject NewBook() => new() { ["devices"] = new JsonObject() };

    public static long? LastUptime(JsonObject? book)
        => book?["boot"] is JsonObject b && b["last_uptime_sec"] is JsonValue v
           && v.TryGetValue<long>(out var sec) ? sec : null;

    public static void SetLastUptime(JsonObject book, long uptimeSec)
    {
        if (book["boot"] is not JsonObject b)
        {
            b = new JsonObject();
            book["boot"] = b;
        }
        b["last_uptime_sec"] = uptimeSec;
        b["last_start"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
    }

    /// <summary>
    /// 取这台机器观测到的固件基线；缺项 / 写坏 / 越界 ⇒ null（调用方当没有依据）。
    /// <paramref name="modeKey"/> 非空时优先读按性能档分开记的 <c>by_mode[档]</c>
    /// （狂暴 / 游戏 / 办公的固件默认不同，混记会互相误报"与基线不符"）；
    /// 没有该档记录时退回旧的单条 <c>firmware</c>（兼容旧文件；调用方还应优先用档案默认值）。
    /// </summary>
    public static Entry? Get(JsonObject? book, string? deviceId, string? modeKey = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        if (book?["devices"] is not JsonObject devices) return null;
        if (devices[deviceId] is not JsonObject dev) return null;
        if (!string.IsNullOrEmpty(modeKey)
            && dev["by_mode"] is JsonObject byMode
            && byMode[modeKey] is JsonObject perMode
            && perMode["firmware"] is JsonObject perFw
            && Parse(perFw) is { } per)
            return per;
        return dev["firmware"] is JsonObject o && Parse(o) is { } legacy ? legacy : null;
    }

    /// <summary>只取按性能档分开记的 <c>by_mode[档]</c>；没有该档记录 ⇒ null（不回退旧单条）。</summary>
    public static Entry? GetMode(JsonObject? book, string? deviceId, string? modeKey)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || string.IsNullOrEmpty(modeKey)) return null;
        if (book?["devices"] is not JsonObject devices) return null;
        if (devices[deviceId] is not JsonObject dev) return null;
        if (dev["by_mode"] is not JsonObject byMode) return null;
        if (byMode[modeKey] is not JsonObject perMode) return null;
        return perMode["firmware"] is JsonObject fw ? Parse(fw) : null;
    }

    private static Entry? Parse(JsonObject o)
    {
        var spl = IntOf(o["spl_w"]);
        var sppt = IntOf(o["sppt_w"]);
        var fppt = IntOf(o["fppt_w"]);
        if (spl is not { } a || sppt is not { } b || fppt is not { } c) return null;
        if (!IsPlausible(a, b, c)) return null;

        return new Entry(a, b, c,
            StrOf(o["source"]) ?? "unknown",
            StrOf(o["at"]) ?? "",
            IntOf(o["samples"]) ?? 1);
    }

    /// <summary>
    /// 记一条观测。同值只加 `samples`（`at` 保留首次时间）；值变了覆盖并把旧值留在 `prev`。
    /// <paramref name="modeKey"/> 非空时写进 <c>by_mode[档]</c>（按性能档分开，互不覆盖）；
    /// 为空时保持旧的单条 <c>firmware</c> 写法（兼容旧调用与旧文件）。
    /// </summary>
    public static bool Put(JsonObject book, string? deviceId,
                           int spl, int sppt, int fppt, string source, string at,
                           string? modeKey = null)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        if (!IsPlausible(spl, sppt, fppt)) return false;

        if (book["devices"] is not JsonObject devices)
        {
            devices = new JsonObject();
            book["devices"] = devices;
        }
        if (devices[deviceId] is not JsonObject dev)
        {
            dev = new JsonObject();
            devices[deviceId] = dev;
        }

        JsonObject container = dev;
        if (!string.IsNullOrEmpty(modeKey))
        {
            if (dev["by_mode"] is not JsonObject byMode)
            {
                byMode = new JsonObject();
                dev["by_mode"] = byMode;
            }
            if (byMode[modeKey] is not JsonObject modeNode)
            {
                modeNode = new JsonObject();
                byMode[modeKey] = modeNode;
            }
            container = modeNode;
        }

        JsonObject? prev = null;
        if (container["firmware"] is JsonObject cur)
        {
            var same = IntOf(cur["spl_w"]) == spl && IntOf(cur["sppt_w"]) == sppt
                       && IntOf(cur["fppt_w"]) == fppt;
            if (same)
            {
                cur["samples"] = (IntOf(cur["samples"]) ?? 1) + 1;
                return true;
            }
            // 先抄 prev 再整条替换：反过来会把刚写进去的 prev 覆盖掉。
            prev = new JsonObject
            {
                ["spl_w"] = IntOf(cur["spl_w"]),
                ["sppt_w"] = IntOf(cur["sppt_w"]),
                ["fppt_w"] = IntOf(cur["fppt_w"]),
            };
        }

        var next = new JsonObject
        {
            ["spl_w"] = spl,
            ["sppt_w"] = sppt,
            ["fppt_w"] = fppt,
            ["source"] = source,
            ["at"] = at,
            ["samples"] = 1,
        };
        if (prev is not null) next["prev"] = prev;
        container["firmware"] = next;
        return true;
    }

    /// <summary>固件基线的合理性：与 UI 的 15–95/120 量程无关，原厂游戏档 fPPT 实测就有 102 W。</summary>
    public static bool IsPlausible(int spl, int sppt, int fppt)
        => spl is >= 1 and <= 300 && sppt is >= 1 and <= 300 && fppt is >= 1 and <= 300
           && sppt <= fppt;

    /// <summary>SMU 读回是否就是这条基线（PM 表的浮点尾数按 0.05 W 容差忽略）。</summary>
    public static bool Matches(Entry baseline, DragonRangePpt live)
        => Math.Abs(live.Stapm - baseline.Spl) < 0.05f
           && Math.Abs(live.Slow - baseline.Sppt) < 0.05f
           && Math.Abs(live.Fast - baseline.Fppt) < 0.05f;

    public static string Describe(Entry e)
        => $"SPL {e.Spl} / sPPT {e.Sppt} / fPPT {e.Fppt} W";

    private static int? IntOf(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static string? StrOf(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
