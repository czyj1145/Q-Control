using System.Text;
using System.Text.Json.Nodes;

namespace QControl.Core.Devices;

/// <summary>一次待验证的显卡模式切换。</summary>
/// <param name="Mode">写进 GFXT 的目标档位（1=混合 / 2=独显直连 / 3=集显）。</param>
/// <param name="From">切换前读到的 SAPD（不知道就是 null）。</param>
/// <param name="At">写入时刻（本地时间字符串，给人看）。</param>
public readonly record struct GfxPending(int Mode, int? From, string At);

/// <summary>一次切换的**重启后**结论。</summary>
public readonly record struct GfxSwitchResult(bool Applied, int Requested, int Current, string At);

/// <summary>
/// 显卡模式切换的**一次性记账**（`state\gfx-switch.json`）：
/// 写 GFXT 时记下"请求了哪一档"，下次开机读 SAPD 比对，把结论说出来。
///
/// <para>
/// 为什么必须要重启后再判：GFXT（写）与 SAPD（读）是两条完全不同的寄存器 ——
/// 前者是"下次开机用哪一档"，后者是"这次开机实际用的是哪一档"。写完立刻回读 0x0203
/// 读到的必然是**旧档**，拿它判"固件认不认"会把刚写进去的档误判成不接受
/// （2026-12-01 踩过，还因此永久拉黑过档位）。
/// 只有**重启之后**读 SAPD，才是"固件到底认了哪一档"的合法证据。
/// </para>
///
/// <para>
/// ⚠️ 结论只报不改：即使发现"请求 2、实际还是 1"，也**不**把这一档记进 rejected 黑名单 ——
/// 切换失败可能是电池/外接屏/固件策略造成的，一律拉黑等于永久关掉这台机器的一个功能。
/// </para>
/// <para>
/// ⚠️ pending 是**一次性**的：判过一次就清掉，不会每次开机都把同一件事报一遍。
/// </para>
/// </summary>
public sealed class GfxSwitchJournal
{
    private readonly object _lock = new();
    private readonly string _path;

    public GfxSwitchJournal(string path) => _path = path;

    public string Path => _path;

    /// <summary>待验证的切换；null = 没有（从没切过 / 已经判过）。</summary>
    public GfxPending? Pending
    {
        get
        {
            lock (_lock)
            {
                var n = Read();
                if (n?["pending"] is not JsonObject p) return null;
                var mode = Int(p["mode"]);
                if (mode is not (1 or 2 or 3)) return null;
                return new GfxPending(mode.Value, Int(p["from"]), Str(p["at"]));
            }
        }
    }

    /// <summary>上一次的结论（给 `/api/guard` 看；null = 还没判过）。</summary>
    public GfxSwitchResult? Last
    {
        get
        {
            lock (_lock)
            {
                var n = Read();
                if (n?["last"] is not JsonObject l) return null;
                var req = Int(l["requested"]);
                var cur = Int(l["current"]);
                if (req is null || cur is null) return null;
                return new GfxSwitchResult(l["ok"] is JsonValue v && v.TryGetValue<bool>(out var ok) && ok,
                    req.Value, cur.Value, Str(l["at"]));
            }
        }
    }

    /// <summary>记下"请求切到这一档"。覆盖上一笔未判的（用户又切了一次，以最后一次为准）。</summary>
    public void RecordPending(int mode, int? fromMode, DateTimeOffset at)
    {
        lock (_lock)
        {
            var n = Read() ?? new JsonObject();
            n["pending"] = new JsonObject
            {
                ["mode"] = mode,
                ["from"] = fromMode,
                ["at"] = at.ToString("yyyy-MM-dd HH:mm:ss"),
            };
            Write(n);
        }
    }

    /// <summary>
    /// 开机判定：有 pending 就拿它跟这次开机的 SAPD 比，返回结论并清掉 pending。
    /// <paramref name="currentMode"/> 读不到（null）= 这次判不了，pending 保留到下次开机。
    /// </summary>
    public GfxSwitchResult? Evaluate(int? currentMode, DateTimeOffset at)
    {
        if (currentMode is not { } cur) return null;

        lock (_lock)
        {
            var n = Read();
            if (n?["pending"] is not JsonObject p) return null;

            // 档位只可能是 1/2/3：手改坏了 / 旧格式就丢掉这笔账，别拿它去报"切换失败"
            if (Int(p["mode"]) is not (1 or 2 or 3)) { n.Remove("pending"); Write(n); return null; }
            var req = Int(p["mode"])!.Value;

            var result = new GfxSwitchResult(req == cur, req, cur,
                at.ToString("yyyy-MM-dd HH:mm:ss"));

            n.Remove("pending");
            n["last"] = new JsonObject
            {
                ["ok"] = result.Applied,
                ["requested"] = result.Requested,
                ["current"] = result.Current,
                ["at"] = result.At,
            };
            Write(n);
            return result;
        }
    }

    private JsonObject? Read()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            return JsonNode.Parse(File.ReadAllText(_path)) as JsonObject;
        }
        catch
        {
            return null;   // 坏了当作没有记账：宁可少报一次，不要让开机路径失败
        }
    }

    private void Write(JsonObject n)
    {
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            // 名字带 GUID：多个实例同时切换时不能共用同一个临时文件。
            File.WriteAllText(tmp, n.ToJsonString(new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // 写不上 = 下次判不了，不影响本次切换本身；半成品收掉，别越积越多
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    private static int? Int(JsonNode? n)
    {
        try
        {
            return n is JsonValue v && v.TryGetValue<int>(out var i) ? i
                 : n is JsonValue d && d.TryGetValue<double>(out var dd) ? (int)Math.Round(dd)
                 : null;
        }
        catch
        {
            return null;
        }
    }

    private static string Str(JsonNode? n)
    {
        try { return n is JsonValue v && v.TryGetValue<string>(out var s) ? s : ""; }
        catch { return ""; }
    }
}
