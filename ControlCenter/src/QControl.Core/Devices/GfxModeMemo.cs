using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace QControl.Core.Devices;

/// <summary>
/// 「这台机器哪些显卡模式被固件接受过」的**跨重启备忘**（`state\gfx-modes.json`）。
///
/// <para>
/// 为什么需要它：档位清单本来只有两个来源 —— 机型档案手写的 `ec.gfx_modes`（作者照着原厂
/// 控制台确认），和采集时观察到的 `0x0203` 写值（切换要重启，几乎抓不到）。两个来源都拿不到时，
/// 未适配机型在这块就是一张卡都没有。
/// </para>
///
/// <para>
/// 所以未适配机型改成「三档都摆出来、勾一次再写」：勾选按机器记一次（<see cref="Acknowledge"/>），
/// 写成功后就不再问。<c>accepted</c>/<c>rejected</c> 两组字段只为兼容既有备忘保留，
/// **没有运行时写入方** —— `0x0203` 读的是上次开机生效的 SAPD（见 `EcHal.ReadGfxProbe`），
/// 写完 GFXT 立刻回读只会读到旧档位，拿它记账会把刚写进去的档永久拉黑。
/// 键取 SMBIOS 厂商+型号+主板型号，与 <see cref="FanCountMemo"/> 同一个口径 ——
/// 不含 SKU：想读它的时候恰恰常读不到。
/// </para>
///
/// <para>
/// ⚠️ 真正确认某一档只能重启后看显示输出；勾选门按机器只问一次，
///    这个文件让第二次以后不再反复拦，但它不替固件作证。
/// ⚠️ 写盘失败一律静默：记不住顶多下次再问一遍，绝不能让状态读取因为备忘出错而失败。
/// </para>
/// </summary>
public sealed class GfxModeMemo
{
    /// <summary>最多记多少台机器（绿色版被拷来拷去时别让文件无限长）。</summary>
    private const int MaxMachines = 32;

    private readonly object _lock = new();
    private readonly string _path;
    private JsonObject _machines = new();

    public GfxModeMemo(string path)
    {
        _path = path;
        Load();
    }

    /// <summary>备忘文件的完整路径（日志里打出来，用户报障时能直接找到）。</summary>
    public string Path => _path;

    /// <summary>备忘记过接受的档位（目前无运行时写入方）；没记过返回空。</summary>
    public IReadOnlyList<int> Accepted(string? key) => Read(key, "accepted");

    /// <summary>备忘记过拒绝的档位（目前无运行时写入方）；没记过返回空。</summary>
    public IReadOnlyList<int> Rejected(string? key) => Read(key, "rejected");

    /// <summary>
    /// 这台机器上用户**已经勾选承认过**"只切原厂有的档位"。
    /// 未适配机型的勾选门按机器记一次，不是按档位记 —— 用户既然认了这台机器的风险，
    /// 没必要换个档位再让他勾一遍。
    /// </summary>
    public bool IsAcknowledged(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_lock)
        {
            return _machines[key] is JsonObject row
                   && row["ack"] is JsonValue v && v.TryGetValue<bool>(out var ack) && ack;
        }
    }

    /// <summary>记下"这台机器已经勾选承认过"。已经记过就不写盘。返回真的写了才 true。</summary>
    public bool Acknowledge(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;

        lock (_lock)
        {
            if (IsAcknowledged(key)) return false;

            var row = _machines[key] is JsonObject old ? (JsonObject)old.DeepClone() : new JsonObject();
            row["ack"] = true;
            // 本地时间（项目口径：落盘的时间一律本地时间）
            row["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            _machines[key] = row;
            Trim();
            Save();
            return true;
        }
    }

    /// <summary>
    /// 记下一个档位的结论（诊断/手工维护备忘用；运行时不调用，原因见类型注释）。
    /// <paramref name="accepted"/> = 这一档被接受。同一个档位只会待在一边：
    /// 接受后自动从 rejected 里摘掉，反之亦然。与上次结论相同就不写盘。
    /// 返回真的写了才 true。
    /// </summary>
    public bool Record(string? key, int mode, bool accepted)
    {
        if (string.IsNullOrWhiteSpace(key) || mode is < 1 or > 3) return false;

        lock (_lock)
        {
            var row = _machines[key] is JsonObject old ? (JsonObject)old.DeepClone() : new JsonObject();
            var acceptedNow = Ints(row["accepted"]);
            var rejectedNow = Ints(row["rejected"]);

            var acceptedAfter = new List<int>(acceptedNow);
            var rejectedAfter = new List<int>(rejectedNow);
            var addTo = accepted ? acceptedAfter : rejectedAfter;
            var dropFrom = accepted ? rejectedAfter : acceptedAfter;
            if (!addTo.Contains(mode)) addTo.Add(mode);
            addTo.Sort();
            dropFrom.RemoveAll(m => m == mode);

            if (acceptedAfter.SequenceEqual(acceptedNow) && rejectedAfter.SequenceEqual(rejectedNow))
                return false;

            row["accepted"] = Array(acceptedAfter);
            row["rejected"] = Array(rejectedAfter);
            // 本地时间（项目口径：落盘的时间一律本地时间）
            row["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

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

    // ---------------------------------------------------------------- 内部

    private IReadOnlyList<int> Read(string? key, string field)
    {
        if (string.IsNullOrWhiteSpace(key)) return [];
        lock (_lock)
        {
            return _machines[key] is JsonObject row ? Ints(row[field]) : [];
        }
    }

    private static List<int> Ints(JsonNode? node)
    {
        if (node is not JsonArray arr) return [];
        var list = new List<int>();
        foreach (var item in arr)
        {
            if (item is JsonValue v && v.TryGetValue<int>(out var n) && n is >= 1 and <= 3
                && !list.Contains(n))
                list.Add(n);
        }
        list.Sort();
        return list;
    }

    private static JsonArray Array(List<int> modes)
        => new(modes.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray());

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
            // 文件坏了 / 不是合法 JSON ⇒ 当作"什么都没记过"。绝不在读路径上抛。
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
                ["note"] = "Q-Control 运行时备忘：这台机器切显卡模式时的确认记录（ack）。"
                         + "accepted/rejected 仅为兼容旧版本保留，程序不再写入。"
                         + "删除本文件只会让程序重新问一次确认，没有别的影响。",
                ["machines"] = _machines.DeepClone(),
            };

            // 跨进程串行化：绿色版可能被拷成两份同时跑，两个实例都来写这份备忘。
            // 名字只取路径哈希（十六进制），不带路径里的非法字符。
            var muxName = "QControl-GfxMemo-"
                          + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_path)))[..16];
            using var mux = new Mutex(false, muxName);
            try { mux.WaitOne(); }
            catch (AbandonedMutexException) { /* 上一个进程崩了，接管即可 */ }

            try
            {
                // 先写临时文件再替换：写一半掉电别把旧记录毁掉。
                // 临时名带 GUID —— 固定 `.tmp` 会被另一个实例同时写花。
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
            // 目录不可写 / 被杀软锁住：静默放弃，下次写入成功时还会再试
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
}
