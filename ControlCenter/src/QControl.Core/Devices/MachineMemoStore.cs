using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace QControl.Core.Devices;

/// <summary>按机器保存备忘。写入时先取跨进程互斥，再锁定本实例并重读磁盘。</summary>
internal sealed class MachineMemoStore
{
    /// <summary>最多记多少台机器（绿色版被拷来拷去时别让文件无限长）。</summary>
    private const int MaxMachines = 32;

    public object SyncRoot { get; } = new();
    private readonly string _note;
    private readonly string _path;
    private readonly string _muxName;
    private JsonObject _machines = new();

    public MachineMemoStore(string path, string prefix, string note)
    {
        _path = path;
        _note = note;
        _muxName = prefix
                   + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..16];
        Load(resetOnFailure: true);
    }

    /// <summary>
    /// 跨进程串行化**整个读—改—写**。原来只有写盘那一步拿了互斥：绿色版被拷成两份时，
    /// 两个实例各拿自己那份旧内存快照写回，后写的会把先写的记录整条抹掉 —— 用户看到的
    /// 是「重启后第三个风扇又不见了」或「SKU 认领的记忆没了」（与 GfxModeMemo 同一类问题）。
    /// </summary>
    private bool WithLock(Func<bool> body)
    {
        Mutex? mux = null;
        var held = false;
        try
        {
            try { mux = new Mutex(false, _muxName); }
            catch { return body(); }                       // 平台/权限不允许命名互斥：仍按原子写盘
            try { held = mux.WaitOne(); }
            catch (AbandonedMutexException) { held = true; } // 上一个持有者死了：账归我们
            catch { return body(); }
            return body();
        }
        finally
        {
            if (held) { try { mux!.ReleaseMutex(); } catch { } }
            mux?.Dispose();
        }
    }

    /// <summary>备忘文件的完整路径（日志里打出来，用户报障时能直接找到）。</summary>
    public string Path => _path;

    public JsonObject? Row(string key) => _machines[key] as JsonObject;

    public bool Forget(string? key)
        => !string.IsNullOrWhiteSpace(key) && Update(rows => rows.Remove(key), trim: false);

    public bool Update(Func<JsonObject, bool> change, bool trim = true) => WithLock(() =>
    {
        lock (SyncRoot)
        {
            Load(resetOnFailure: false);
            if (!change(_machines)) return false;
            if (trim) Trim();
            Save();
            return true;
        }
    });

    private void Load(bool resetOnFailure)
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
            // 构造时坏文件 = 什么都没记过；改写到一半读失败则保留内存里的那份，
            // 别把别的进程刚写好的记录也一起丢掉。读路径绝不抛。
            if (resetOnFailure) _machines = new JsonObject();
        }
    }

    private void Save()
    {
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var root = new JsonObject
            {
                ["note"] = _note,
                ["machines"] = _machines.DeepClone(),
            };

            // 跨进程锁由调用方（WithLock）持有，覆盖"重读 → 改 → 写"整段，不只保护替换这一步。
            // 先写临时文件再替换：写一半掉电别把旧记录毁掉；名字带 GUID 防并发撞车。
            File.WriteAllText(tmp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // 目录不可写 / 被杀软锁住：静默放弃，下次判定成功时还会再试；半成品收掉，别越积越多
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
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
