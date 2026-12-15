using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace QControl.Core.Devices;

/// <summary>
/// 「这台机器风扇满转能到多少转」的**跨重启备忘**（`state\fan-rpm-peak.json`）。
///
/// <para>
/// 为什么需要它：风扇图案的进度环要有满量程刻度。EC 里**没有**"最大转速"这个字段 ——
/// tach 只报当前转速，固件表里的数字（网上传的 6000）是固件作者填的标称值、运行时还读不到
/// （在 flash 常量表里），而且实测会打脸（表 6000、真机 5000）。
/// </para>
///
/// <para>
/// 所以刻度只能来自**观察**：日常采样里见过的最高转速就是这台机器的满速。
/// 不主动拉满去标定（用户明确不要那种打扰），只在正常使用中被动记录；
/// 一次都没超过默认值时就按 <see cref="DefaultScale"/> = 5000 画。
/// </para>
///
/// <para>
/// 峰值**只升不降**：风扇转速随温度波动，刻度过山车会让环一抖一抖。
/// 换了风扇（变小了）需要重标，删掉这个文件或调 <see cref="Forget"/> 即可。
/// </para>
///
/// <para>
/// ⚠️ 写盘失败一律静默（同 <see cref="FanCountMemo"/>）：记不住顶多回到默认刻度，
///    绝不能让读状态这条路因为备忘出错而失败。
/// </para>
/// </summary>
public sealed class FanRpmScaleMemo
{
    /// <summary>没观察到更高转速时的满量程（G16 Pro 这类机器 100% 占空比约 5000 转）。</summary>
    public const int DefaultScale = 5000;

    /// <summary>低于这个转速不算"满转证据"（怠速/起转阶段会白记一笔噪声）。</summary>
    public const int MinPeak = 800;

    /// <summary>高于这个转速当脏数据（EC 串帧 / 全 0 帧反算出的离谱值）。</summary>
    public const int MaxPeak = 9000;

    /// <summary>增量小于它就不落盘 —— 转速每拍都在抖几十转，没必要每次都写文件。</summary>
    private const int Hysteresis = 20;

    /// <summary>
    /// 要换刻度得比默认值高出一截（5500 = 5000 × 1.1）。
    /// 本机满转 5014 这种 1% 的差异不值得改刻度（环看起来一模一样），
    /// 只有真的换了更强的风扇（6000/7000）才切换。
    /// </summary>
    private const int AdoptFloor = 5500;

    private const int MaxMachines = 32;

    private readonly object _lock = new();
    private readonly string _path;
    private readonly string _muxName;
    private JsonObject _machines = new();

    public FanRpmScaleMemo(string path)
    {
        _path = path;
        _muxName = "QControl-RpmMemo-"
                   + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(path)))[..16];
        Load(resetOnFailure: true);
    }

    /// <summary>
    /// 跨进程串行化**整个读—改—写**。原来只有写盘那一步拿了互斥：绿色版被拷成两份时，
    /// 两个实例各拿自己那份旧内存快照写回，后写的会把先写的峰值记录整条抹掉 —— 用户看到的
    /// 是「换过更大风扇后刻度又回到 5000」（与 GfxModeMemo 同一类问题）。
    /// </summary>
    private T WithLock<T>(Func<T> body)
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

    private void WithLock(Action body) => WithLock(() => { body(); return true; });

    /// <summary>备忘文件的完整路径（日志里打出来，用户报障时能直接找到）。</summary>
    public string Path => _path;

    /// <summary>这台机器该用的满量程刻度：至少 <see cref="DefaultScale"/>，观察到更高就用更高。</summary>
    public int ScaleFor(string? key)
    {
        lock (_lock)
            return Math.Max(DefaultScale, PeakLocked(key) ?? 0);
    }

    /// <summary>备忘里记下的峰值；没有 / 不合法返回 null（诊断用）。</summary>
    public int? PeakFor(string? key)
    {
        lock (_lock) return PeakLocked(key);
    }

    /// <summary>
    /// 喂一拍转速。返回 true = 峰值被刷新且已落盘。
    /// 三路取较大者；任一路越界（&lt; <see cref="MinPeak"/> 或 &gt; <see cref="MaxPeak"/>）就忽略那一路。
    /// <para>
    /// ⚠️ 第三路不能漏：三风扇机型的 SYS 圈与另两个共用同一个刻度，
    ///    只按 fan1/fan2 记会让先转起来的 SYS 顶格，环画成"假的满转"。
    /// </para>
    /// </summary>
    public bool Observe(string? key, int? fan1, int? fan2, int? fan3 = null)
    {
        var v = Math.Max(Math.Max(Sane(fan1), Sane(fan2)), Sane(fan3));
        if (v <= 0) return false;

        return WithLock(() =>
        {
            lock (_lock)
            {
                ReloadFromDisk();
                var cur = PeakLocked(key) ?? 0;
                // 低于 AdoptFloor（5500）的峰值记了也用不上（ScaleFor 会取 5000），
                // 别往备忘里塞噪声；超过当前峰值不足 Hysteresis 的抖动同样不落盘。
                if (v <= Math.Max(AdoptFloor, cur + Hysteresis)) return false;

                if (string.IsNullOrWhiteSpace(key))
                {
                    // 没有机器身份就不落盘 —— 记了也认不回是哪台机（同 FanCountMemo）。
                    // 但进程内仍要能立刻用上：调用方从 ScaleFor 读不到时就退回默认值，
                    // 这种情况由 App 层自己保证（本机档案都有身份）。
                    return false;
                }

                var row = _machines[key] is JsonObject old ? (JsonObject)old.DeepClone() : new JsonObject();
                row["peak"] = v;
                // 本地时间（项目口径：落盘诊断时间一律本地时间）
                row["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                _machines[key] = row;
                Trim();
                Save();
                return true;
            }
        });
    }

    /// <summary>忘掉一台（换风扇 / 诊断时重标）。</summary>
    public bool Forget(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        return WithLock(() =>
        {
            lock (_lock)
            {
                ReloadFromDisk();
                if (_machines.Remove(key)) { Save(); return true; }
                return false;
            }
        });
    }

    // ---------------------------------------------------------------- 内部

    private int? PeakLocked(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        if (_machines[key] is not JsonObject row) return null;
        return row["peak"] is JsonValue v && v.TryGetValue<int>(out var n) && n is >= MinPeak and <= MaxPeak
            ? n
            : null;
    }

    private static int Sane(int? rpm)
        => rpm is { } v && v is >= MinPeak and <= MaxPeak ? v : 0;

    private void Load(bool resetOnFailure)
    {
        try
        {
            if (!File.Exists(_path)) return;
            if (JsonNode.Parse(File.ReadAllText(_path)) is JsonObject root
                && root["machines"] is JsonObject m)
            {
                _machines = (JsonObject)m.DeepClone();
                // 手工改坏 / 旧版本写过的标量条目直接丢掉：留着既读不出峰值，
                // 还会在 Trim 里被当成 JsonObject 取 at 而抛异常。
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

    /// <summary>在跨进程锁内重读磁盘，避免拿旧快照覆盖别人的记录。</summary>
    private void ReloadFromDisk() => Load(resetOnFailure: false);

    private void Save()
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var root = new JsonObject
            {
                ["note"] = "Q-Control 运行时备忘：这台机器观察到的风扇最高转速（用于转速环满量程）。"
                         + "删除本文件只会让刻度回到默认 5000，没有别的影响。",
                ["machines"] = _machines.DeepClone(),
            };

            // 跨进程锁由调用方（WithLock）持有，覆盖"重读 → 改 → 写"整段，不只保护替换这一步。
            // 临时名带 GUID —— 固定 `.tmp` 会被两个实例同时写花（与 GfxModeMemo 同一条规矩）。
            var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, root.ToJsonString(new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
            // 目录不可写 / 被杀软锁住：静默放弃
        }
    }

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
