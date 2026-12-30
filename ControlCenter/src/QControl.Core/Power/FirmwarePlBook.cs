using System.Diagnostics.CodeAnalysis;
using System.Text.Json.Nodes;

namespace QControl.Core.Power;

/// <summary>
/// 「本机观测到的**固件功耗墙**」—— 档案里没写 `power.firmware_pl` 的机器，靠它拿到默认值。
///
/// 为什么是机器级的一条（2026-11-29 真机标定后改）：让原厂 ControlCenter 自己切三档、
/// 同时读 `0x610`，三档全程不变 —— 固件不按档写这个寄存器，"固件墙"本来就是开机时写一次的一对值。
/// 所以这里也只存一条，不再按档存三条（那三条是"各档实际功耗"，见 <see cref="CpuFirmwarePl"/>）。
///
/// 为什么可信：MSR 是易失的，开机 CPU 复位后由 BIOS/EC 重新写一版 ⇒ **本次开机第一次读到的就是固件值**。
/// 采集条件见 `AppState.CaptureBootStockPl`（开机第一次启动 + TS 没在跑 + 档案里没有）。
///
/// 存哪儿：`stock-pl.json`，与机型档案分开放（档案 = 作者实测、随程序分发；这份 = 本机观测）；
/// 恢复出厂**不清**它 —— 它是这台机器的属性。
/// </summary>
public static class FirmwarePlBook
{
    /// <summary>文件名（与 model.json 同目录）。</summary>
    public const string FileName = "stock-pl.json";

    /// <summary>一条观测：值 + 来源 + 首次观测时间 + 累计次数。</summary>
    public readonly record struct Entry(int Pl1, int Pl2, string Source, string At, int Samples);

    /// <summary>只有 PL2 的那条观测（MCHBAR 0x59A0 的固件副本；PL1 不猜）。</summary>
    public readonly record struct Pl2Entry(int Pl2, string Source, string At, int Samples);

    /// <summary>新书（空的）。</summary>
    public static JsonObject NewBook() => new() { ["devices"] = new JsonObject() };

    /// <summary>上一次进程启动时的系统 uptime（秒）。用来判断"这次开机我们是不是还没跑过"。</summary>
    public static long? LastUptime(JsonObject? book)
        => book?["boot"] is JsonObject b && b["last_uptime_sec"] is JsonValue v
           && v.TryGetValue<long>(out var sec) ? sec : null;

    /// <summary>记下本次启动的 uptime（每次启动都要写，否则下一次判断不了）。</summary>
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

    /// <summary>取这台机器观测到的固件墙。写坏 / 越界 / 缺项 ⇒ null（调用方当"没有依据"处理）。</summary>
    public static Entry? Get(JsonObject? book, string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        if (book?["devices"] is not JsonObject devices) return null;
        if (devices[deviceId] is not JsonObject dev) return null;
        if (dev["firmware"] is not JsonObject o) return null;

        var pl1 = IntOf(o["pl1"]);
        var pl2 = IntOf(o["pl2"]);
        if (pl1 is not { } a || pl2 is not { } b) return null;
        if (!CpuFirmwarePl.IsPlausible(a, b)) return null;      // 手改坏了：当没记过

        return new Entry(a, b,
            StrOf(o["source"]) ?? "unknown",
            StrOf(o["at"]) ?? "",
            IntOf(o["samples"]) ?? 1);
    }

    /// <summary>
    /// 记一条观测。返回 true = 书变了（调用方负责落盘）。
    ///
    /// 合并规则：同值 ⇒ 只把 `samples` 加一（`at` 保留首次观测时间，那才有信息量）；
    /// 值变了 ⇒ 覆盖，但旧值留在 `prev` 里 —— 以后有人问"为什么这台机器固件墙是 90 W"，
    /// 能看出它变过（换了 BIOS / 我们先写过一次）。
    /// </summary>
    public static bool Put(JsonObject book, string? deviceId,
                           int pl1, int pl2, string source, string at)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        if (!CpuFirmwarePl.IsPlausible(pl1, pl2)) return false;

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

        JsonObject? prev = null;
        if (dev["firmware"] is JsonObject cur)
        {
            var same = IntOf(cur["pl1"]) == pl1 && IntOf(cur["pl2"]) == pl2;
            if (same)
            {
                cur["samples"] = (IntOf(cur["samples"]) ?? 1) + 1;
                return true;
            }
            // ⚠️ 不能先 cur["prev"] = … 再整条替换：那样刚写进去的 prev 会被覆盖掉
            prev = new JsonObject { ["pl1"] = IntOf(cur["pl1"]), ["pl2"] = IntOf(cur["pl2"]) };
        }

        var next = new JsonObject
        {
            ["pl1"] = pl1,
            ["pl2"] = pl2,
            ["source"] = source,
            ["at"] = at,
            ["samples"] = 1,
        };
        if (prev is not null) next["prev"] = prev;
        dev["firmware"] = next;
        return true;
    }

    /// <summary>
    /// 取这台机器只记了 PL2 的那条观测（MCHBAR 固件副本）。
    /// 与 <see cref="Get"/> 完整一对分开放，避免把半套观测当成可写回的固件墙。
    /// </summary>
    public static Pl2Entry? Pl2Only(JsonObject? book, string? deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return null;
        if (book?["devices"] is not JsonObject devices) return null;
        if (devices[deviceId] is not JsonObject dev) return null;
        if (dev["pl2_only"] is not JsonObject o) return null;

        var pl2 = IntOf(o["pl2"]);
        if (pl2 is not { } p || !CpuFirmwarePl.IsPlausible(p, p)) return null;

        return new Pl2Entry(p,
            StrOf(o["source"]) ?? "unknown",
            StrOf(o["at"]) ?? "",
            IntOf(o["samples"]) ?? 1);
    }

    /// <summary>记一条只有 PL2 的观测（同值累加次数，异值覆盖并留 prev）。</summary>
    public static bool PutPl2Only(JsonObject book, string? deviceId,
                                  int pl2, string source, string at)
    {
        if (string.IsNullOrWhiteSpace(deviceId)) return false;
        if (!CpuFirmwarePl.IsPlausible(pl2, pl2)) return false;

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

        JsonObject? prev = null;
        if (dev["pl2_only"] is JsonObject cur)
        {
            if (IntOf(cur["pl2"]) == pl2)
            {
                cur["samples"] = (IntOf(cur["samples"]) ?? 1) + 1;
                return true;
            }
            prev = new JsonObject { ["pl2"] = IntOf(cur["pl2"]) };
        }

        var next = new JsonObject
        {
            ["pl2"] = pl2,
            ["source"] = source,
            ["at"] = at,
            ["samples"] = 1,
        };
        if (prev is not null) next["prev"] = prev;
        dev["pl2_only"] = next;
        return true;
    }

    /// <summary>
    /// 按系统模式观测到的 BIOS/DPTF 动态 PL1（W）。只给机型档案没记
    /// `power.dptf_pl1_by_mode` 的机器当初始 / 复位默认值用；null = 没观测过。
    /// </summary>
    public static int? DptfOf(JsonObject? book, string? deviceId, string? mode)
    {
        if (!ValidKey(deviceId) || !ValidKey(mode)) return null;
        if (book?["devices"] is not JsonObject devices) return null;
        if (devices[deviceId] is not JsonObject dev) return null;
        if (dev["dptf_by_mode"] is not JsonObject byMode) return null;

        var pl1 = byMode[mode] is JsonObject o ? IntOf(o["pl1"]) : null;
        return pl1 is { } p && CpuFirmwarePl.IsPlausible(p, p) ? p : null;
    }

    /// <summary>
    /// 记一条按档动态 PL1 观测。只保留见过的**最大值**：DPTF 会随温度临时压低 PL1，
    /// 拿瞬态低值当复位默认会凭空造出一道新瓶颈。返回 true = 书变了（调用方负责落盘）。
    /// </summary>
    public static bool PutDptf(JsonObject book, string? deviceId, string? mode,
                               int pl1, string source, string at)
    {
        if (!ValidKey(deviceId) || !ValidKey(mode)) return false;
        if (!CpuFirmwarePl.IsPlausible(pl1, pl1)) return false;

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
        if (dev["dptf_by_mode"] is not JsonObject byMode)
        {
            byMode = new JsonObject();
            dev["dptf_by_mode"] = byMode;
        }

        var prev = byMode[mode] is JsonObject cur ? IntOf(cur["pl1"]) : null;
        if (prev >= pl1) return false;

        var next = new JsonObject
        {
            ["pl1"] = pl1,
            ["source"] = source,
            ["at"] = at,
        };
        if (prev is not null) next["prev"] = prev;
        byMode[mode] = next;
        return true;
    }

    private static bool ValidKey([NotNullWhen(true)] string? s)
        => !string.IsNullOrWhiteSpace(s) && s.Length <= 32;

    private static int? IntOf(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<int>(out var i) ? i : null;

    private static string? StrOf(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
