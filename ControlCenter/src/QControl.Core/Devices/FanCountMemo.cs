using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace QControl.Core.Devices;

/// <summary>
/// 「这台机器实测是三路风扇」的**跨重启备忘**（`state\fan-count.json`）。
///
/// <para>
/// 为什么需要它：三风扇判定有两来源 —— 档案 `ec.fans_by_sku` 查表（重启后 SKU 读成功
/// 就能恢复），和运行时实测 `0x0207` 的 a3（<see cref="Ec.ThirdFanProbe"/>）。
/// 后者是**进程内**结论：进程一退（重启 / 退出再开）就归零，下一轮要从头攒证据；
/// 而冷机重启后 SYS 风扇本来就不转，探不到转速 ⇒ 用户看到的就是
/// 「重启以后第三个风扇不见了」（2026-11-29 用户报障）。
/// </para>
///
/// <para>
/// 所以判出三路之后把结论按**机器身份**记下来，下次启动直接按三路出发，
/// 不必再等风扇转起来。键取 SMBIOS 厂商+型号+主板型号 —— 不含 SKU：
/// 重启那一刻 SKU 恰恰是最可能读不到的东西，拿它当键就等于"要用的时候取不出来"。
/// </para>
///
/// <para>
/// 两个来源都记：运行时实测（`sys_probe`）与启动时 `0x0201` 查表（`sku`）。
/// <c>source=sku</c> 时一并记下 SKU 值：下次开机 EC 未就绪、0x0201 读空时还要拿它
/// 重走一次档案升级（见 <see cref="GetSku"/>）—— 只把风扇路数顶到三路是不够的，
/// Logo 灯、背光分区和专用布局都跟着档案走，缺了它们用户看到的仍是"重启后少了一块"。
/// </para>
/// <para>
/// ⚠️ 写盘失败一律静默（默认目录不可写、被杀软锁住都可能）—— 记不住顶多退回"再探一次"，
///    绝不能让读状态这条路因为备忘出错而失败。
/// </para>
/// </summary>
public sealed class FanCountMemo
{
    /// <summary>最多记多少台机器（绿色版被拷来拷去时别让文件无限长）。</summary>
    private const int MaxMachines = 32;

    private readonly object _lock = new();
    private readonly string _path;
    private JsonObject _machines = new();

    public FanCountMemo(string path)
    {
        _path = path;
        Load();
    }

    /// <summary>备忘文件的完整路径（日志里打出来，用户报障时能直接找到）。</summary>
    public string Path => _path;

    /// <summary>
    /// 机器身份键：`厂商|型号|主板型号`，归一化成小写。三项都拿不到时返回 null
    /// （没有身份就别记 —— 记了也认不回是哪台机）。
    /// </summary>
    public static string? KeyFor(string? vendor, string? product, string? board)
    {
        static string N(string? s) => (s ?? "").Trim().ToLowerInvariant();
        var v = N(vendor);
        var p = N(product);
        var b = N(board);
        if (v.Length == 0 && p.Length == 0 && b.Length == 0) return null;
        return $"{v}|{p}|{b}";
    }

    /// <summary>这台机器上次实测记住了几路；没记过 / 值不合法返回 null。</summary>
    public int? Get(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        lock (_lock)
        {
            if (_machines[key] is not JsonObject row) return null;
            return row["fans"] is JsonValue v && v.TryGetValue<int>(out var n) && n is >= 1 and <= 4
                ? n
                : null;
        }
    }

    /// <summary>
    /// 备忘里记下的 SKU 值；没记过 / 格式不对 / <b>不是 SKU 认领那条路写的</b> 都返回 null。
    /// 供下次开机 0x0201 读空时重走档案升级用，不能只靠风扇路数顶三路。
    ///
    /// <para>
    /// ⚠️ 只认 <c>source=sku</c>：<c>sys_probe</c> 那条路也会顺手把当时读到的 SKU 记进来
    /// （见 EcHal），而它可能来自串帧/未就绪的脏值；拿那种值去升档案会连带把 Logo 灯、
    /// 背光分区这些"只有名字命中才给"的控件也打开，与探测只配得到三路的设计冲突。
    /// </para>
    /// </summary>
    public uint? GetSku(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        lock (_lock)
        {
            if (_machines[key] is not JsonObject row) return null;
            if (!string.Equals(Str(row["source"]), "sku", StringComparison.Ordinal)) return null;
            var raw = Str(row["sku"]);
            if (raw.Length == 0) return null;
            // Set 写的是 "0x33"；也认纯十进制，免得手工改过备忘就读不回来
            return raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                ? uint.TryParse(raw.AsSpan(2), System.Globalization.NumberStyles.HexNumber,
                                null, out var hex) ? hex : null
                : uint.TryParse(raw, out var dec) ? dec : null;
        }
    }

    /// <summary>
    /// 记下这台机器的实测路数。与上次相同就不写盘（每秒都可能被调用的路径）。
    /// 返回真的写了才 true。
    ///
    /// <para>
    /// ⚠️ SKU 认领（<c>source=sku</c>）是权威证据，sys_probe 顺带记下的 SKU 可能来自串帧：
    ///    后到的探测<b>不许</b>把 source / sku 覆盖掉。否则下次开机 0x0201 读空时
    ///    <see cref="GetSku"/> 恒为 null，Logo 灯与背光分区又退回家族档案（2026-12-03 实测）。
    /// </para>
    /// </summary>
    public bool Set(string? key, int fans, string source, uint? sku = null)
    {
        if (string.IsNullOrWhiteSpace(key) || fans is < 1 or > 4) return false;

        lock (_lock)
        {
            var old = _machines[key] as JsonObject;
            var oldSource = old is null ? "" : Str(old["source"]);
            var keepSku = old is not null
                          && string.Equals(oldSource, "sku", StringComparison.Ordinal)
                          && !string.Equals(source, "sku", StringComparison.Ordinal);

            if (old?["fans"] is JsonValue ov && ov.TryGetValue<int>(out var was)
                && was == fans
                && (source.Length == 0 || oldSource == source || keepSku))
                return false;

            var row = new JsonObject
            {
                ["fans"] = fans,
                ["source"] = keepSku ? "sku" : source,
                // 本地时间（项目口径：落盘的诊断时间一律本地时间，别写 UTC 让人读错）
                ["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
            if (keepSku)
            {
                if (old!["sku"] is { } saved) row["sku"] = saved.DeepClone();
            }
            else if (sku is { } s) row["sku"] = $"0x{s:X}";

            _machines[key] = row;
            Trim();
            Save();
            return true;
        }
    }

    /// <summary>忘掉一台（诊断/测试用）。</summary>
    public bool Forget(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_lock)
        {
            if (_machines.Remove(key)) { Save(); return true; }
            return false;
        }
    }

    // ---------------------------------------------------------------- 落盘

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            if (JsonNode.Parse(File.ReadAllText(_path)) is JsonObject root
                && root["machines"] is JsonObject m)
            {
                _machines = (JsonObject)m.DeepClone();
                foreach (var k in _machines.Where(kv => kv.Value is not JsonObject)
                                           .Select(kv => kv.Key).ToList())
                    _machines.Remove(k);
            }
        }
        catch
        {
            // 文件坏了 / 不是合法 JSON ⇒ 当作"什么都没记过"。
            // 绝不在读路径上抛：这份备忘只是加速，坏了顶多再探一次。
            _machines = new JsonObject();
        }
    }

    private void Save()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var root = new JsonObject
            {
                ["note"] = "Q-Control 运行时备忘：这台机器实测是几路风扇（跨重启不丢）。删除本文件只会让程序重新探一次，没有别的影响。",
                ["machines"] = _machines.DeepClone(),
            };

            // 跨进程串行化：两个实例同时写同一份备忘时，固定 `.tmp` 会被写花。
            var muxName = "QControl-FanMemo-"
                          + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path)))[..16];
            using var mux = new Mutex(false, muxName);
            try { mux.WaitOne(); }
            catch (AbandonedMutexException) { /* 上个进程崩了，接管即可 */ }

            try
            {
                // 先写临时文件再替换：写一半掉电别把旧记录毁掉；名字带 GUID 防并发撞车。
                var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(tmp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                    Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
                }), new UTF8Encoding(false));
                File.Move(tmp, _path, overwrite: true);
            }
            finally { mux.ReleaseMutex(); }
        }
        catch
        {
            // 目录不可写 / 被杀软锁住：静默放弃，下次判定成功时还会再试
        }
    }

    /// <summary>超过上限就按 `at` 从旧到新删，只留最近的若干台。</summary>
    private void Trim()
    {
        if (_machines.Count <= MaxMachines) return;

        var stale = _machines
            .OrderBy(kv => At(kv.Value), StringComparer.Ordinal)
            .Take(_machines.Count - MaxMachines)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var k in stale) _machines.Remove(k);
    }

    /// <summary>只从对象行里取 at；标量 / 数组行返回空串（不抛）。</summary>
    private static string At(JsonNode? node)
    {
        if (node is not JsonObject row) return "";
        try { return row["at"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : ""; }
        catch { return ""; }
    }

    private static string Str(JsonNode? n)
    {
        try { return n is JsonValue v && v.TryGetValue<string>(out var s) ? s : ""; }
        catch { return ""; }
    }
}
