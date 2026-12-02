using System.Text;
using System.Text.Json.Nodes;

namespace QControl.Core.Devices;

/// <summary>固件指纹核对的结果。</summary>
/// <param name="Drift">true = BIOS 版本与本机档案被标定时的版本不一样。</param>
/// <param name="Known">备忘里记着的那个版本（空 = 没记过）。</param>
/// <param name="Current">这次读到的版本。</param>
public readonly record struct FirmwareVerdict(bool Drift, string? Known, string? Current)
{
    public static readonly FirmwareVerdict Unknown = new(false, null, null);
}

/// <summary>
/// **BIOS 指纹**的跨重启备忘（`state\firmware.json`）。
///
/// <para>
/// 为什么需要它：机型档案里的 EC 偏移、命令表、风扇槽位全是**按某个 BIOS / EC 固件版本标定**的。
/// BIOS 一升级，偏移可能整体位移 —— 那时继续按旧档案写，就是拿硬件试错：轻则写进去没反应，
/// 重则风扇停转、背光乱闪、显卡模式黑屏。
/// </para>
///
/// <para>
/// 做法：第一次见到这台机器时把 BIOS 版本记成基线；以后每次启动比对 —— 不一致就认为
/// 「档案已经不是这台机器的验证状态」，由 `<see cref="Device.WithReadOnly"/>` 把写入口关掉，
/// 并抬一条告警让用户重新采集。**用户重新采集并写入本机档案后**（<see cref="Remember"/>），
/// 基线跟着更新，只读自动解除 —— 不需要额外一个"我确认过了"的按钮。
/// </para>
///
/// <para>
/// ⚠️ 只认 BIOS 版本，不把 EC 固件版本算进来：EC 版本我们目前读不到（协议里没有可靠入口），
/// 拿 SMBIOS 型号之类的间接值当"固件指纹"只会制造假警报。
/// ⚠️ 写盘失败一律静默：记不住顶多下次又提示一遍，不能让启动路径因为备忘出错而失败。
/// </para>
/// </summary>
public sealed class FirmwareMemo
{
    private const int MaxMachines = 32;

    private readonly object _lock = new();
    private readonly string _path;
    private JsonObject _machines = new();

    public FirmwareMemo(string path)
    {
        _path = path;
        Load();
    }

    public string Path => _path;

    /// <summary>
    /// 核对：没记过 ⇒ 记下当前版本并返回"无漂移"（首次运行不该报警报）；
    /// 一致 ⇒ 无漂移；不一致 ⇒ 漂移，并把两边都带回去（界面要能说出"从哪个版本到哪个版本"）。
    /// </summary>
    public FirmwareVerdict Check(string? key, string? bios)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(bios)) return FirmwareVerdict.Unknown;

        lock (_lock)
        {
            var known = KnownLocked(key);
            if (known is null)
            {
                RememberLocked(key, bios);
                return new FirmwareVerdict(false, null, bios);
            }
            return new FirmwareVerdict(!string.Equals(known, bios, StringComparison.OrdinalIgnoreCase), known, bios);
        }
    }

    /// <summary>当前备忘里的基线版本（null = 没记过）。</summary>
    public string? Known(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        lock (_lock) return KnownLocked(key);
    }

    /// <summary>
    /// 把当前版本记成新基线（重新采集写档案后调用）。只更新这一个键，别的机器不受影响。
    /// </summary>
    public bool Remember(string? key, string? bios)
    {
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(bios)) return false;
        lock (_lock)
        {
            var was = KnownLocked(key);
            if (string.Equals(was, bios, StringComparison.OrdinalIgnoreCase)) return false;
            RememberLocked(key, bios);
            return true;
        }
    }

    private string? KnownLocked(string key)
    {
        if (_machines[key] is not JsonObject row) return null;
        var s = Str(row["bios"]);
        return s.Length == 0 ? null : s;
    }

    private void RememberLocked(string key, string bios)
    {
        _machines[key] = new JsonObject
        {
            ["bios"] = bios,
            // 本地时间（项目口径：落盘诊断时间一律本地时间）
            ["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
        };
        Trim();
        Save();
    }

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            if (JsonNode.Parse(File.ReadAllText(_path)) is JsonObject root
                && root["machines"] is JsonObject m)
                _machines = (JsonObject)m.DeepClone();
        }
        catch
        {
            _machines = new JsonObject();     // 文件坏了 = 当作没记过（下次启动重新建基线）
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
                ["note"] = "Q-Control 运行时备忘：这台机器档案标定时的 BIOS 版本。"
                           + "BIOS 变了就自动关掉 EC 写入，重新采集本机档案后自动恢复。删除本文件只会让它重新建一次基线。",
                ["machines"] = _machines.DeepClone(),
            };

            var tmp = _path + ".tmp";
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
            .OrderBy(kv => Str(kv.Value?["at"]), StringComparer.Ordinal)
            .Take(_machines.Count - MaxMachines)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var k in stale) _machines.Remove(k);
    }

    private static string Str(JsonNode? n)
    {
        try { return n is JsonValue v && v.TryGetValue<string>(out var s) ? s : ""; }
        catch { return ""; }
    }
}
