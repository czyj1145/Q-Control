using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace QControl.Shared;

/// <summary>主程序点「安装」时留下的交接标记。安装器只认这个文件，不看命令行参数。</summary>
public sealed class UpdateHandoffMarker
{
    public string Installer { get; set; } = "";
    public string Version { get; set; } = "";
    public DateTime At { get; set; }
}

/// <summary>安装器写回的结果，控制中心下次启动时读一次就删。</summary>
public sealed class UpdateHandoffResult
{
    public bool Ok { get; set; }
    public string Version { get; set; } = "";
    /// <summary>覆盖安装前本机装的版本。没有它就无法区分"升级"和"降级/同版重装"。</summary>
    public string? FromVersion { get; set; }
    public string? Error { get; set; }
    public DateTime At { get; set; }
}

/// <summary>
/// 软件内自动更新的**交接文件**：主程序与安装器之间的唯一约定。
///
/// 为什么不用命令行参数：安装器是 independent 进程，主程序退出后参数就没了；
/// 而安装失败也要把"拉起旧版 + 告诉用户失败"这件事接着做完。文件能跨进程、跨提权级别，
/// 放在 ProgramData（安装器已给它 Users 写权限），两边都写得到。
///
/// ⚠️ 故意用 key=value 纯文本而不是 JSON：安装器是 net48，不带 System.Text.Json；
///    为一个两行的标记加依赖不值得。
/// ⚠️ 标记 30 分钟过期、结果 24 小时过期：上一次没装完的残留不能让几天后的静默安装
///    莫名自动拉起程序，也不能在几天后弹一条陈旧的成功提示。
/// </summary>
public static class UpdateHandoff
{
    /// <summary>只给单测用：把交接文件挪到临时目录，别碰真实 ProgramData。</summary>
    public static string? DirectoryOverride { get; set; }

    private static readonly TimeSpan MarkerMaxAge = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan ResultMaxAge = TimeSpan.FromHours(24);

    private static string Dir => DirectoryOverride
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                        "Q-Control", "update");

    /// <summary>交接文件所在目录（单测可经 <see cref="DirectoryOverride"/> 挪到临时目录）。</summary>
    public static string DirectoryPath => Dir;

    private static string MarkerPath => Path.Combine(Dir, "silent-install.marker");
    private static string ResultPath => Path.Combine(Dir, "silent-install.result");

    public static void WriteMarker(string installer, string version)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllLines(MarkerPath, new[]
        {
            "installer=" + installer,
            "version=" + version,
            "at=" + DateTime.Now.ToString("o", CultureInfo.InvariantCulture),
        }, Encoding.UTF8);
    }

    public static UpdateHandoffMarker? ReadMarker()
        => Read(MarkerPath, line =>
        {
            var m = new UpdateHandoffMarker();
            foreach (var pair in Pairs(line))
            {
                var key = pair.Key;
                var value = pair.Value;
                if (key == "installer") m.Installer = value;
                else if (key == "version") m.Version = value;
                else if (key == "at") m.At = ParseTime(value);
            }
            return string.IsNullOrEmpty(m.Installer) ? null : m;
        }, MarkerMaxAge, deleteOnExpire: true);

    public static void DeleteMarker() => TryDelete(MarkerPath);

    public static void WriteResult(bool ok, string version, string? error, string? fromVersion = null)
    {
        Directory.CreateDirectory(Dir);
        File.WriteAllLines(ResultPath, new[]
        {
            "ok=" + (ok ? "true" : "false"),
            "version=" + version,
            "from=" + (fromVersion ?? ""),
            "error=" + (error ?? ""),
            "at=" + DateTime.Now.ToString("o", CultureInfo.InvariantCulture),
        }, Encoding.UTF8);
    }

    /// <summary>
    /// target 是否真比 from 新。读不出版本号一律返回 false —— 宁可不弹，
    /// 也不能把同版重装 / 降级说成"更新完成"。
    /// </summary>
    public static bool IsNewer(string target, string from)
    {
        var a = NormalizeVersion(target);
        var b = NormalizeVersion(from);
        if (a.Length == 0 || b.Length == 0) return false;
        return Version.TryParse(a, out var av) && Version.TryParse(b, out var bv) && av > bv;
    }

    private static string NormalizeVersion(string text)
    {
        var s = text.Trim().TrimStart('v', 'V');
        var plus = s.IndexOf('+');
        if (plus >= 0) s = s.Substring(0, plus);
        var dash = s.IndexOf('-');
        if (dash >= 0) s = s.Substring(0, dash);
        return s.Trim();
    }

    public static UpdateHandoffResult? ReadResult()
        => Read(ResultPath, line =>
        {
            var r = new UpdateHandoffResult();
            foreach (var pair in Pairs(line))
            {
                var key = pair.Key;
                var value = pair.Value;
                if (key == "ok") r.Ok = string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
                else if (key == "version") r.Version = value;
                else if (key == "from") r.FromVersion = string.IsNullOrEmpty(value) ? null : value;
                else if (key == "error") r.Error = string.IsNullOrEmpty(value) ? null : value;
                else if (key == "at") r.At = ParseTime(value);
            }
            return string.IsNullOrEmpty(r.Version) ? null : r;
        }, ResultMaxAge, deleteOnExpire: true);

    /// <summary>读到就删：同一条结果只弹一次提示，不能每次开窗都弹。</summary>
    public static UpdateHandoffResult? ConsumeResult()
    {
        var r = ReadResult();
        if (r is not null) DeleteResult();
        return r;
    }

    public static void DeleteResult() => TryDelete(ResultPath);

    // ---------------------------------------------------------------- 工具

    private static T? Read<T>(string path, Func<string[], T?> parse,
                              TimeSpan maxAge, bool deleteOnExpire) where T : class
    {
        string[] line;
        try
        {
            if (!File.Exists(path)) return null;
            line = File.ReadAllLines(path, Encoding.UTF8);
        }
        catch
        {
            return null;                       // 半截文件 / 被杀软拦住：当没交接，别拦住安装
        }

        var item = parse(line);
        if (item is null) return null;

        var at = item switch
        {
            UpdateHandoffMarker m => m.At,
            UpdateHandoffResult r => r.At,
            _ => DateTime.MinValue,
        };
        // ⚠️ 时间读不出来（文件半截 / 手改坏）也必须按过期处理：ParseTime 给的是
        //    DateTime.MinValue，旧判据把它当成"没有时间、不过期"，于是一份不知道什么时候
        //    留下的标记/结果会被无限期当成新的 —— 静默安装可能拿旧包装回去，旧提示也会
        //    在几天后弹出来。读不出时间 ⇒ 无从证明新鲜 ⇒ 按过期删掉。
        if (at == DateTime.MinValue || DateTime.Now - at > maxAge)
        {
            if (deleteOnExpire) TryDelete(path);
            return null;
        }
        return item;
    }

    /// <summary>按第一个等号拆；路径里带等号也不会被截断。值里的换行被 WriteAllLines 挡住。</summary>
    private static IEnumerable<KeyValuePair<string, string>> Pairs(string[] lines)
    {
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var i = line.IndexOf('=');
            if (i <= 0) continue;
            yield return new KeyValuePair<string, string>(line.Substring(0, i).Trim(),
                                                          line.Substring(i + 1).Trim());
        }
    }

    private static DateTime ParseTime(string s)
        => DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t)
            ? t
            : DateTime.MinValue;

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { /* 交接文件删不掉不影响安装/启动 */ }
    }
}
