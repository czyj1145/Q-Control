namespace QControl.Core.Logs;

/// <summary>
/// 界面卡死转储（`logs\ui-stall-*.dmp`，由 <c>StallDumper</c> 写出）的枚举、清理与保留。
///
/// 为什么要单独管：这类文件每份几百 MB（整进程内存），只在界面线程卡住 20 秒以上时生成。
/// 以前既不在 <c>FileLog.DirStats</c> / <c>FileLog.ClearLogs</c> 的匹配范围内，也没有数量上限，
/// 重启几次就攒到几个 GB —— 关于页的日志占用报 0 B、点「清理日志」也删不掉。
///
/// ⚠️ 与 <c>AdoptPackStore</c> / <c>FileLog.ClearLogs</c> 同一条纪律：只认顶层、
///    名字以 `ui-stall-` 开头且扩展名是 `.dmp` 的文件，绝不递归、绝不碰别的文件。
/// </summary>
public static class UiDumpStore
{
    /// <summary>文件名前缀（格式 `ui-stall-yyyyMMdd-HHmmss.dmp`，见 StallDumper）。</summary>
    public const string Prefix = "ui-stall-";

    /// <summary>自动保留的最新份数：更早的转储在启动与写出新转储后清掉，避免无限增长。</summary>
    public const int KeepNewest = 2;

    /// <summary>目录扫描结果。</summary>
    public readonly record struct Stats(int Files, long Bytes)
    {
        public static Stats Empty => new(0, 0);
    }

    /// <summary>统计目录顶层的界面转储。目录不存在 / 读不动一律当"没有"。</summary>
    public static Stats Scan(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return Stats.Empty;
        try
        {
            if (!Directory.Exists(dir)) return Stats.Empty;

            var files = 0;
            var bytes = 0L;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                if (!IsDump(f)) continue;
                long len;
                try { len = new FileInfo(f).Length; } catch { len = 0; }
                files++;
                bytes += len;
            }
            return new Stats(files, bytes);
        }
        catch
        {
            return Stats.Empty;
        }
    }

    /// <summary>
    /// 删掉目录顶层的界面转储。返回（删掉几个、释放多少字节、几个没删掉）。
    /// 没删掉通常是被别的程序独占或权限不足，照实回 <c>Failed</c>，不假装删了。
    /// </summary>
    public static (int Deleted, long Freed, int Failed) Delete(string? dir)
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
                if (!IsDump(f)) continue;

                long len = 0;
                try { len = new FileInfo(f).Length; } catch { }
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

    /// <summary>
    /// 只保留文件名排序最新的 <paramref name="keep"/> 份，其余删掉。
    /// 文件名带 `yyyyMMdd-HHmmss` 时间戳，按名字升序即按时间从旧到新。
    /// 返回（删掉几个、释放多少字节、几个没删掉）。
    /// </summary>
    public static (int Deleted, long Freed, int Failed) Prune(string? dir, int keep = KeepNewest)
    {
        if (string.IsNullOrWhiteSpace(dir) || keep < 0) return (0, 0, 0);

        var deleted = 0;
        var freed = 0L;
        var failed = 0;
        try
        {
            if (!Directory.Exists(dir)) return (0, 0, 0);

            var dumps = new List<(string Path, long Len)>();
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                if (!IsDump(f)) continue;
                long len = 0;
                try { len = new FileInfo(f).Length; } catch { }
                dumps.Add((f, len));
            }
            dumps.Sort((a, b) => string.CompareOrdinal(Path.GetFileName(a.Path), Path.GetFileName(b.Path)));

            var remove = dumps.Count - keep;
            for (var i = 0; i < remove; i++)
            {
                try
                {
                    File.Delete(dumps[i].Path);
                    deleted++;
                    freed += dumps[i].Len;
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

    /// <summary>我们自己写的那类文件：顶层 `ui-stall-*.dmp`。</summary>
    public static bool IsDump(string path)
    {
        var name = Path.GetFileName(path);
        return name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
               && name.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase);
    }
}
