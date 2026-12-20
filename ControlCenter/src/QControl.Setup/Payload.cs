using System.IO.Compression;
using QControl.Shared;

namespace QControl.Setup;

/// <summary>安装进度的一步。</summary>
internal sealed record SetupProgress(int Percent, string Text);

/// <summary>安装器主动抛的"能讲清楚原因"的失败（界面上原样展示，不打堆栈）。</summary>
internal sealed class SetupException(string message) : Exception(message);

/// <summary>
/// 嵌入载荷（`payload.zip` + 首次安装用的 `model.json`）的读取与解包。
///
/// 载荷是**编译期**塞进程序集的（见 csproj 的 EmbeddedResource），所以安装包是
/// 一个文件、可以离线装、不需要旁边躺一堆散件。
/// </summary>
internal static class Payload
{
    public const string ZipResource = "QControl.Setup.payload.zip";
    public const string ModelResource = "QControl.Setup.model.json";

    private static long _sizeCache;

    /// <summary>载荷在不在（没有就说明打包脚本没跑，属于打包错误）。</summary>
    public static bool HasPayload
        => typeof(Payload).Assembly.GetManifestResourceNames().Contains(ZipResource);

    /// <summary>首次安装种子配置。payload 里**故意不含** model.json（见 Installer 注释）。</summary>
    public static string? ReadModelBytes()
    {
        using var s = typeof(Payload).Assembly.GetManifestResourceStream(ModelResource);
        if (s is null) return null;
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>
    /// 载荷里所有文件的相对路径（统一成正斜杠）。
    ///
    /// 用途只有一个：升级安装时判断"这个文件是不是本版该有的"。清单外的就是上一版残留
    /// （老布局把 240 多个 dll 平铺在安装目录根，不清掉的话新布局等于白改）。
    /// 拿不到就返回空集合 —— 调用方会因此跳过清理，而不是把整个安装目录清空。
    /// </summary>
    public static HashSet<string> EntryRelativePaths()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var zip = OpenArchive(out var cleanup);
            try
            {
                foreach (var entry in zip.Entries)
                    if (entry.Name.Length > 0) set.Add(entry.FullName.Replace('\\', '/'));
            }
            finally
            {
                cleanup();
            }
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("读取载荷清单失败：") + ex.Message);
            set.Clear();
        }
        return set;
    }

    /// <summary>解包后的总字节数（界面上"需要约 xx MB"用）。读不到返回 0。</summary>
    public static long UncompressedSize()
    {
        if (_sizeCache > 0) return _sizeCache;
        try
        {
            using var zip = OpenArchive(out var cleanup);
            try
            {
                _sizeCache = zip.Entries.Sum(e => e.Length);
            }
            finally
            {
                cleanup();
            }
        }
        catch
        {
            _sizeCache = 0;
        }
        return _sizeCache;
    }

    /// <summary>
    /// 解包到 <paramref name="destDir"/>（保留子目录结构）。
    ///
    /// 分两步：**先解到同卷的临时目录，全部成功再搬进目标目录**（2026-12-10 修）。
    /// 以前是直接往目标目录里逐条覆盖，解到一半失败（磁盘满 / 包损坏 / 用户取消 /
    /// 某个 dll 正被占用）就留下"新文件盖了一半、旧文件还剩一半"的混装目录 ——
    /// 那台机器上主程序和运行时版本对不上，装完反而起不来，而且没有任何回滚。
    /// 现在解压阶段失败时目标目录**一个字节都没动**，旧版本照样能跑。
    ///
    /// 逐条解而不是 `ZipFile.ExtractToDirectory`：① 要报进度；② 要挡住 zip-slip
    /// （条目名里写 `..\` 就能往安装目录外面写文件，解压器的经典老洞）。
    /// </summary>
    public static void ExtractTo(string destDir, IProgress<SetupProgress>? progress,
                                 int fromPercent, int toPercent, CancellationToken ct)
    {
        var root = Path.GetFullPath(destDir);

        // 临时目录取**目标目录的兄弟目录**：同卷 ⇒ 搬运用改名（不搬字节）；
        // 在目标目录之外 ⇒ 后面的 CleanStale / 枚举都不会把它当成"上一版残留"删掉。
        var parent = Path.GetDirectoryName(root);
        var leaf = Path.GetFileName(root);
        var suffix = ".new-" + Guid.NewGuid().ToString("N").Substring(0, 8);

        // ⚠️ "兄弟目录"这条路只在目标**确实有父目录**时成立（2026-12-10 审查）。
        //    装到盘根（`C:\`）时 GetFileName 返回空串，旧兜底 `root + suffix` 把临时目录
        //    建到了目标**里面** —— 于是 CleanStale 把解到一半的载荷当"上一版残留"删掉，
        //    而 Commit 是在同一棵树里自己搬自己，两步法保证的"失败时目标一个字节没动"
        //    当场失效。没有兄弟位置可借时就不玩两步法，直接解进目标（退回旧版行为）。
        if (string.IsNullOrEmpty(parent) || string.IsNullOrEmpty(leaf))
        {
            ExtractInto(root, progress, fromPercent, toPercent, ct);
            return;
        }

        var stage = Path.Combine(parent, leaf + suffix);

        try
        {
            ExtractInto(stage, progress, fromPercent, toPercent, ct);
            ct.ThrowIfCancellationRequested();
            progress?.Report(new SetupProgress(toPercent, UiLoc.T("正在写入程序文件…")));
            Commit(stage, root, ct);
        }
        finally
        {
            TryDeleteDirectory(stage);
        }
    }

    /// <summary>把载荷逐条解到 <paramref name="destDir"/>（不做任何"整体成功"的保证）。</summary>
    private static void ExtractInto(string destDir, IProgress<SetupProgress>? progress,
                                    int fromPercent, int toPercent, CancellationToken ct)
    {
        var root = Path.GetFullPath(destDir);
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? root
            : root + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(root);

        using var zip = OpenArchive(out var cleanup);
        try
        {
            var total = Math.Max(1, zip.Entries.Count);
            var done = 0;

            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();

                var target = Path.GetFullPath(Path.Combine(root, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                    throw new SetupException(UiLoc.T("安装包内容异常（条目越出安装目录）：") + entry.FullName);

                if (entry.Name.Length == 0)
                {
                    Directory.CreateDirectory(target);      // 目录条目
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    entry.ExtractToFile(target, overwrite: true);
                }

                done++;
                if (progress is not null && (done % 8 == 0 || done == total))
                {
                    var pct = fromPercent + (int)((long)(toPercent - fromPercent) * done / total);
                    progress.Report(new SetupProgress(pct, UiLoc.T($"正在解压程序文件… {done}/{total}")));
                }
            }
        }
        finally
        {
            cleanup();
        }
    }

    /// <summary>
    /// 把解好的临时目录搬进目标目录。
    ///
    /// 同卷内 `File.Move` 只是改名，所以这一步是"每个文件一次 rename"：比边解边覆盖快得多，
    /// 失败窗口也从"整个解压过程"缩到最后这几个 rename。目标目录还不存在（全新安装 /
    /// `/extract=`）时直接整目录改名，一步到位。
    ///
    /// ⚠️ 这一步仍不是原子的（Windows 没有"目录整体替换"的通用做法，而目标目录里可能有
    ///    正在运行的 exe，不能先改名挪走）。但相比以前，最可能失败的阶段（解压：磁盘满、
    ///    包损坏、用户取消）已经完全不碰目标目录了。
    /// </summary>
    private static void Commit(string stage, string root, CancellationToken ct)
    {
        if (!Directory.Exists(root))
        {
            var parent = Path.GetDirectoryName(root);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            try
            {
                Directory.Move(stage, root);
                return;
            }
            catch (IOException)
            {
                // 这期间目标目录被建出来了（并发安装 / 杀软抢先建目录）：退回逐文件搬
                Directory.CreateDirectory(root);
            }
        }

        foreach (var dir in Directory.GetDirectories(stage, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(root, Compat.GetRelativePath(stage, dir)));

        foreach (var file in Directory.GetFiles(stage, "*", SearchOption.AllDirectories))
        {
            ct.ThrowIfCancellationRequested();

            var rel = Compat.GetRelativePath(stage, file);
            var target = Path.Combine(root, rel);
            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            try
            {
                // net48 没有 File.Move(overwrite)：先删再搬。删不掉多半是目标正被占用
                // （从安装目录里重装时安装器自己的副本），这时退回"复制覆盖"。
                if (File.Exists(target)) File.Delete(target);
                File.Move(file, target);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                try
                {
                    File.Copy(file, target, overwrite: true);
                }
                catch (Exception ex2)
                {
                    // 讲清楚是哪个文件：此刻安装目录已经是"新旧各一半"，用户需要知道
                    // 该关掉什么再重试，而不是看到一句"拒绝访问"。
                    throw new SetupException(
                        UiLoc.T($"写入安装目录失败（{rel}）：{ex2.Message}\n\n")
                        + UiLoc.T("安装目录里的程序可能还在运行。请先在托盘图标上右键退出控制中心，然后重试。"));
                }
            }
        }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch
        {
            // 删不掉就留着：目录名带随机后缀，不会和下一次安装撞车
        }
    }

    /// <summary>
    /// 打开 zip。<c>out</c> 里的动作负责清理（资源流不可定位时要先落临时文件：
    /// 单文件发布下资源流可能不可 seek）。
    /// </summary>
    private static ZipArchive OpenArchive(out Action cleanup)
    {
        var stream = typeof(Payload).Assembly.GetManifestResourceStream(ZipResource)
            ?? throw new SetupException(UiLoc.T("安装包里没有程序文件（payload.zip）。这是打包错误，请重新获取安装包。"));

        if (!stream.CanSeek)
        {
            var temp = Path.Combine(Path.GetTempPath(), "qcontrol-payload-" + Guid.NewGuid().ToString("N") + ".zip");
            using (stream)
            using (var file = File.Create(temp))
                stream.CopyTo(file);

            var read = File.OpenRead(temp);
            var archive = new ZipArchive(read, ZipArchiveMode.Read);
            cleanup = () =>
            {
                archive.Dispose();
                try { File.Delete(temp); } catch { /* 下次启动会被临时目录清理 */ }
            };
            return archive;
        }

        var zip = new ZipArchive(stream, ZipArchiveMode.Read);
        cleanup = () =>
        {
            zip.Dispose();
            stream.Dispose();
        };
        return zip;
    }
}
