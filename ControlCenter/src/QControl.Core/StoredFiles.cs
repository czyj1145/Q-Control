namespace QControl.Core;

/// <summary>只处理目录顶层文件。各存储模块提供各自的文件筛选规则。</summary>
internal static class StoredFiles
{
    private static long LengthOrZero(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return 0; }
    }

    public static (int Files, long Bytes, IReadOnlyList<string> Names) Scan(
        string? dir, Func<string, bool> matches, bool includeNames)
    {
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return (0, 0, []);
        try
        {
            List<string>? names = includeNames ? new() : null;
            var files = 0;
            var bytes = 0L;
            foreach (var path in Directory.EnumerateFiles(dir))
            {
                if (!matches(path)) continue;
                bytes += LengthOrZero(path);
                names?.Add(Path.GetFileName(path));
                files++;
            }
            names?.Sort(StringComparer.OrdinalIgnoreCase);
            return (files, bytes, names ?? (IReadOnlyList<string>)Array.Empty<string>());
        }
        catch
        {
            return (0, 0, []);
        }
    }

    public static (int Deleted, long Freed, int Failed) Delete(string? dir, Func<string, bool> matches)
    {
        if (string.IsNullOrWhiteSpace(dir)) return (0, 0, 0);

        var deleted = 0;
        var freed = 0L;
        var failed = 0;
        try
        {
            if (!Directory.Exists(dir)) return (0, 0, 0);

            foreach (var f in Directory.EnumerateFiles(dir))
            {
                if (!matches(f)) continue;

                var len = LengthOrZero(f);
                try
                {
                    File.Delete(f);
                    deleted++;
                    freed += len;
                }
                catch
                {
                    failed++;
                }
            }
        }
        catch { /* 能删多少删多少 */ }
        return (deleted, freed, failed);
    }
}
