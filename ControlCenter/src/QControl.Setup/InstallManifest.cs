using System.Text;
using QControl.Shared;

namespace QControl.Setup;

/// <summary>
/// 安装目录里的**程序文件清单**：安装完成时写下本版实际装进去的程序文件，
/// 覆盖安装只清理上一版清单里已经废弃的文件，卸载只删除清单里的程序文件。
///
/// 为什么不能继续用"载荷里没有的都删"：安装目录里除了程序文件，还可能躺着
/// 用户自己的 `model.json`、`devices\` 本机档案、备份、HWiNFO 等；按差集删
/// 等于把用户数据当残留清掉。清单是唯一能证明"这个路径是我们装的"的依据。
///
/// 格式（UTF-8 文本，一行一个相对路径，统一正斜杠）：
///   # QControl install manifest v1
///   QControl.exe
///   tests/fixtures/status.json
///   ...
///
/// 所有路径在读写两端都必须通过 <see cref="TryResolveInside"/>：只接受相对路径，
/// 拒绝绝对路径、盘符、`..`、ADS（`:`）以及目录内的链接/联接点，保证清单条目
/// 始终落在安装目录内 —— 清单文件即使被改写，也不能把删除范围引到目录外面。
/// </summary>
internal static class InstallManifest
{
    public const string FileName = "install-manifest.txt";
    private const string Header = "# QControl install manifest v1";

    public static string PathOf(string installDir) => Path.Combine(installDir, FileName);

    public static bool Exists(string installDir)
    {
        try
        {
            return File.Exists(PathOf(installDir));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 读取清单。没有清单返回 null（调用方按"无清单的旧版本"走保守清理）；
    /// 清单存在但读不动 / 没有一条有效路径也返回 null，绝不拿半截清单去删文件。
    /// 非法条目（越界、绝对路径等）逐条跳过并记日志。
    /// </summary>
    public static HashSet<string>? Read(string installDir)
    {
        var path = PathOf(installDir);
        try
        {
            if (!File.Exists(path)) return null;

            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;

                if (!TryResolveInside(installDir, line, out _))
                {
                    Log.Warn(UiLoc.T($"清单条目越出安装目录，已忽略：{line}"));
                    continue;
                }
                var normalized = NormalizeRelative(line);
                if (normalized is not null) set.Add(normalized);
            }

            if (set.Count == 0)
            {
                Log.Warn(UiLoc.T("安装清单没有有效条目，按无清单的旧版本处理：") + path);
                return null;
            }
            return set;
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("读取安装清单失败，按无清单的旧版本处理：") + ex.Message);
            return null;
        }
    }

    /// <summary>写清单（原子替换：先写临时文件再换上去）。路径先过 <see cref="TryResolveInside"/>。</summary>
    public static bool Write(string installDir, IEnumerable<string> relPaths)
    {
        var target = PathOf(installDir);
        var tmp = target + ".tmp";
        try
        {
            var entries = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rel in relPaths)
            {
                if (!TryResolveInside(installDir, rel, out _)) continue;
                var normalized = NormalizeRelative(rel);
                if (normalized is not null && seen.Add(normalized)) entries.Add(normalized);
            }
            entries.Sort(StringComparer.OrdinalIgnoreCase);

            var lines = new List<string>(entries.Count + 1) { Header };
            lines.AddRange(entries);

            Directory.CreateDirectory(installDir);
            File.WriteAllLines(tmp, lines, new UTF8Encoding(false));
            if (File.Exists(target)) File.Delete(target);
            File.Move(tmp, target);
            return true;
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("写入安装清单失败（不影响程序使用）：") + ex.Message);
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    /// <summary>
    /// 把清单里的相对路径规整成绝对路径，并要求它**始终落在 <paramref name="installDir"/> 内**。
    /// 绝对路径、盘符、`..`、空段、冒号（ADS）、以及路径上任何一层是链接/联接点都拒绝。
    /// </summary>
    public static bool TryResolveInside(string installDir, string? rel, out string fullPath)
    {
        fullPath = "";
        var normalized = NormalizeRelative(rel);
        if (normalized is null) return false;

        try
        {
            var root = Path.GetFullPath(installDir);
            var sep = Path.DirectorySeparatorChar;
            var rootWithSep = root.EndsWith(sep.ToString(), StringComparison.Ordinal) ? root : root + sep;
            var candidate = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', sep)));
            if (string.Equals(candidate, root, StringComparison.OrdinalIgnoreCase)) return false;
            if (!candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase)) return false;

            // 词法上在目录内还不够：安装目录里若被放了指向外面的联接点/符号链接，
            // 顺着它删会删到目录外。路径上已存在的每一层都必须是普通文件/目录。
            if (HasReparsePointUnder(root, candidate)) return false;

            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool HasReparsePointUnder(string root, string candidate)
    {
        try
        {
            var relative = candidate.Substring(root.Length)
                                    .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (relative.Length == 0) return false;

            var cur = root;
            foreach (var part in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
            {
                if (part.Length == 0) continue;
                cur = Path.Combine(cur, part);
                if (Directory.Exists(cur))
                {
                    if ((new DirectoryInfo(cur).Attributes & FileAttributes.ReparsePoint) != 0) return true;
                }
                else if (File.Exists(cur))
                {
                    if ((File.GetAttributes(cur) & FileAttributes.ReparsePoint) != 0) return true;
                }
            }
        }
        catch
        {
            // 判不出来就按不安全处理：清单路径宁可少删也不能越界
            return true;
        }
        return false;
    }

    /// <summary>严格规整相对路径；任何可疑写法返回 null。</summary>
    private static string? NormalizeRelative(string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel)) return null;
        var s = rel!.Trim().Replace('\\', '/');
        if (s.Length == 0) return null;
        if (s.StartsWith("/", StringComparison.Ordinal)) return null;
        if (Path.IsPathRooted(s)) return null;
        if (s.IndexOf(':') >= 0) return null;

        var parts = s.Split('/');
        var kept = new List<string>(parts.Length);
        foreach (var part in parts)
        {
            if (part.Length == 0 || part == "." || part == "..") return null;
            if (part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
            kept.Add(part);
        }
        return kept.Count == 0 ? null : string.Join("/", kept);
    }
}
