using System.Text;
using System.Text.Json.Nodes;

namespace QControl.Core.Safety;

/// <summary>
/// 循环重启断路器的账本（`state\boot-guard.json`）。
///
/// <para>
/// 背景（2027-01-02 R16 Pro 用户反馈）：显卡切换后的开机自启阶段整机卡死 → 断电式重启 →
/// 再次自启再卡死 ⇒ **循环重启**。这种循环里进程自己也是一环 —— 每次开机我们都第一时间
/// 去碰 EC（SAPD 验证、AMD 基线、档位与配置重放、风扇接管），而运行中的闸门拦不住
/// "开机那一下"。账本的目标是让程序在确认"机器正在陪我们循环"之后**先什么都不做**，
/// 把开机的机会还给用户（拿日志 / 卸载 / 关自启）。
/// </para>
///
/// <para>
/// 记法：每次服务实例启动记一笔会话开始（<see cref="StartSession"/>）。上一个会话如果
/// **没有**留下"正常退出"标记（<see cref="MarkCleanExit"/>），且它的心跳很新鲜
/// （断电前还在跑），就记一次"异常结束"，连击 +1；连击 ≥ <see cref="SafeModeStreak"/>
/// ⇒ 建议本次开机进入安全模式。正常退出（用户退出 / Windows 关机钩子）把连击清零。
/// </para>
///
/// <para>
/// 判"这次进程启动是不是紧跟在整机重启之后"用**系统开机时长**（TickCount64）：
/// 自救重启 / 手动重启程序不重启机器，开机时长已经不小，不往连击上记 —— 否则一次
/// 进程崩溃重启就能把账记歪。代价是 Windows 快速启动（混合关机）下开机时长不清零，
/// 那种关机后的第一次启动会被当成自救重启放过一次，宁少勿错。
/// </para>
///
/// 所有文件操作尽力而为：账本读不了 / 写不了时按"没有账"处理，绝不让启动路径失败。
/// </summary>
public sealed class BootGuard
{
    /// <summary>连续异常结束达到这个次数 ⇒ 建议安全模式。</summary>
    public const int SafeModeStreak = 3;

    /// <summary>心跳多旧以内才算"上次会话是最近在跑的"（循环重启的特征是间隔只有几分钟；</summary>
    /// <remarks>放 24 小时是为了兼容"周末关机、周一开机发现上次是硬断电"的慢节奏用户。</remarks>
    public static readonly TimeSpan HeartbeatFreshWindow = TimeSpan.FromHours(24);

    /// <summary>开机多久以内算"紧跟在整机重启之后"（超过就当自救 / 手动重启，不计异常）。</summary>
    public static readonly TimeSpan FreshBootWindow = TimeSpan.FromMinutes(5);

    private readonly object _lock = new();
    private readonly string _path;
    private readonly Func<DateTimeOffset> _now;
    private readonly Func<TimeSpan> _systemUptime;

    public BootGuard(string path, Func<DateTimeOffset>? now = null, Func<TimeSpan>? systemUptime = null)
    {
        _path = path;
        _now = now ?? (() => DateTimeOffset.Now);
        _systemUptime = systemUptime ?? (() => TimeSpan.FromMilliseconds(Environment.TickCount64));
    }

    /// <summary>一次开机判定的结论。</summary>
    /// <param name="AbnormalStreak">连续异常结束的次数（含本次判定）。</param>
    /// <param name="SafeMode">连击达到阈值：本次开机建议不碰硬件。</param>
    public readonly record struct Session(int AbnormalStreak, bool SafeMode);

    /// <summary>
    /// 服务会话开始。<paramref name="freshBoot"/> = 这次进程启动紧跟在整机重启之后
    /// （开机时长在窗口内）。上一会话没正常退出且心跳新鲜、且确实是重启后的第一次启动
    /// ⇒ 连击 +1；正常退出 / 自救重启 / 心跳太旧 ⇒ 连击保持或清零。
    /// </summary>
    public Session StartSession(bool freshBoot)
    {
        lock (_lock)
        {
            var now = _now();
            var n = Read();
            var prevClean = n?["clean"] is JsonValue v && v.TryGetValue<bool>(out var c) && c;
            var streak = Int(n?["abnormal"]) ?? 0;
            var prevBeat = ParseTime(n?["heartbeat"]);

            if (!freshBoot)
            {
                // 自救重启 / 手动重启程序：机器没重启，账不能动（保持连击），只刷新心跳
            }
            else if (prevClean)
            {
                streak = 0;
            }
            else if (prevBeat is { } beat && now - beat <= HeartbeatFreshWindow)
            {
                streak++;
            }
            else
            {
                // 上次异常结束太久了（比如几天前硬断电）：循环重启的特征不存在，从零起算
                streak = 0;
            }

            Write(streak, clean: false, now);
            return new Session(streak, streak >= SafeModeStreak);
        }
    }

    /// <summary>心跳：运行中每分钟刷一次。断电 / 卡死的时刻就取这份时间戳的近似。</summary>
    public void MarkHeartbeat()
    {
        lock (_lock)
        {
            var n = Read();
            Write(Int(n?["abnormal"]) ?? 0, clean: false, _now());
        }
    }

    /// <summary>正常退出（用户退出 / Windows 关机钩子）：连击清零。只有服务实例该调。</summary>
    public void MarkCleanExit()
    {
        lock (_lock)
        {
            Write(0, clean: true, _now());
        }
    }

    // ------------------------------------------------------------------ 账本文件

    private JsonObject? Read()
    {
        try
        {
            if (!File.Exists(_path)) return null;
            return JsonNode.Parse(File.ReadAllText(_path)) as JsonObject;
        }
        catch
        {
            return null;   // 坏了当作没有账：宁可少保护一次，不能让启动路径失败
        }
    }

    private void Write(int streak, bool clean, DateTimeOffset at)
    {
        var tmp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var n = new JsonObject
            {
                // abnormal / clean 是判定用的账；heartbeat 是"最后一次还活着"的证据，
                // 会话开始与每分钟心跳都刷新它 —— 机器断电那刻的近似值就是它。
                ["abnormal"] = streak,
                ["clean"] = clean,
                ["heartbeat"] = at.ToString("O"),
                ["at"] = at.ToString("yyyy-MM-dd HH:mm:ss"),
            };
            File.WriteAllText(tmp, n.ToJsonString(new System.Text.Json.JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }), new UTF8Encoding(false));
            File.Move(tmp, _path, overwrite: true);
        }
        catch
        {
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
        catch { return null; }
    }

    private static DateTimeOffset? ParseTime(JsonNode? n)
    {
        try { return n is JsonValue v && v.TryGetValue<string>(out var s) ? DateTimeOffset.Parse(s) : null; }
        catch { return null; }
    }
}
