using System.IO.Compression;
using System.Security.Cryptography;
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
    public const string UninstallResource = "QControl.Setup.uninstall.exe.gz";

    /// <summary>gzip 嵌入的不含 payload 精简卸载器；没有资源时返回 null（回退复制安装器自身）。</summary>
    public static byte[]? ReadUninstallBytes()
    {
        using var s = typeof(Payload).Assembly.GetManifestResourceStream(UninstallResource);
        if (s is null) return null;
        using var gz = new GZipStream(s, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>
    /// 自检专用：在提交第 N 个文件后抛这个异常，模拟"部分替换成功后 I/O 出错"。
    /// 正常安装永远是 null。
    /// </summary>
    internal static Func<string, int, Exception?>? CommitFaultForTest { get; set; }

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
    /// 只解包（`/extract=` 用）：同卷暂存 + 完整性校验 + 事务提交。
    /// 覆盖安装另走 <see cref="Stage"/>，因为要先校验、再停旧程序、最后才提交。
    /// </summary>
    public static void ExtractTo(string destDir, IProgress<SetupProgress>? progress,
                                 int fromPercent, int toPercent, CancellationToken ct)
    {
        using var staged = Stage(destDir, progress, fromPercent, toPercent, ct);
        using var txn = staged.BeginTransaction();
        try
        {
            staged.CommitFiles(txn, ct);
            txn.Commit();
            staged.Detach();
        }
        catch
        {
            txn.Rollback();
            staged.Detach();
            throw;
        }
    }

    /// <summary>
    /// 把载荷解到**同卷的临时目录**并逐项校验，返回尚未提交到目标目录的暂存件。
    ///
    /// 2026-12-21 起解包与提交彻底分开：以前 `ExtractTo` 里边解边提交，`Installer` 只好在
    /// 解包**之前**停掉旧程序 —— 一旦下载/解压/校验失败，用户正在用的实例白白被关了；
    /// 而提交中途 I/O 失败又会留下新旧混装。现在顺序是：
    ///   暂存 + 校验 → 停旧程序 → 事务提交 → 登记/快捷方式 → 最终提交。
    /// 暂存失败时目标目录一个字节都没动，旧版照常运行。
    ///
    /// 逐条解而不是 `ZipFile.ExtractToDirectory`：① 要报进度；② 要挡住 zip-slip
    /// （条目名里写 `..\` 就能往安装目录外面写文件，解压器的经典老洞）。
    /// </summary>
    public static StagedPayload Stage(string destDir, IProgress<SetupProgress>? progress,
                                      int fromPercent, int toPercent, CancellationToken ct)
    {
        var root = Path.GetFullPath(destDir);
        var txnDir = InstallTransaction.DirectoryFor(root);
        if (Directory.Exists(txnDir))
            throw new SetupException(UiLoc.T("上一次安装留下了未完成的事务，请先重新运行安装包以恢复：") + txnDir);

        var stage = Path.Combine(txnDir, "stage");
        Directory.CreateDirectory(stage);

        var staged = new StagedPayload(root, txnDir, stage);
        try
        {
            staged.Extract(progress, fromPercent, toPercent, ct);
            staged.Verify();
            return staged;
        }
        catch
        {
            staged.Dispose();
            throw;
        }
    }

    /// <summary>安装器侧统一入口：恢复上次失败留下的挂起事务。</summary>
    public static bool RecoverPending(string installDir, Action<TransactionInfo>? sideEffects = null)
        => InstallTransaction.RecoverPending(installDir, sideEffects);

    /// <summary>
    /// 打开 zip。<c>out</c> 里的动作负责清理（资源流不可定位时要先落临时文件：
    /// 单文件发布下资源流可能不可 seek）。
    /// </summary>
    internal static ZipArchive OpenArchive(out Action cleanup)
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

/// <summary>已解到同卷暂存目录、但尚未提交到安装目录的载荷。</summary>
internal sealed class StagedPayload : IDisposable
{
    private readonly string _stage;
    private readonly string _txnDir;
    private readonly Dictionary<string, string> _hashes = new(StringComparer.OrdinalIgnoreCase);
    private bool _handedOff;

    public StagedPayload(string root, string txnDir, string stage)
    {
        Root = root;
        _txnDir = txnDir;
        _stage = stage;
    }

    public string Root { get; }
    public string StageDir => _stage;

    /// <summary>把事务所有权交给调用方；之后 Dispose 不再删暂存目录。</summary>
    public void Detach() => _handedOff = true;

    internal void Extract(IProgress<SetupProgress>? progress, int fromPercent, int toPercent, CancellationToken ct)
    {
        var rootWithSep = _stage.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
            ? _stage
            : _stage + Path.DirectorySeparatorChar;

        using var zip = Payload.OpenArchive(out var cleanup);
        try
        {
            var total = Math.Max(1, zip.Entries.Count);
            var done = 0;

            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();

                var target = Path.GetFullPath(Path.Combine(_stage, entry.FullName.Replace('/', Path.DirectorySeparatorChar)));
                if (!target.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                    throw new SetupException(UiLoc.T("安装包内容异常（条目越出安装目录）：") + entry.FullName);

                if (entry.Name.Length == 0)
                {
                    Directory.CreateDirectory(target);      // 目录条目
                }
                else
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    _hashes[Compat.GetRelativePath(_stage, target)] = ExtractAndHash(entry, target);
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

    private static string ExtractAndHash(ZipArchiveEntry entry, string target)
    {
        using var input = entry.Open();
        using var output = File.Create(target);
        using var sha = SHA256.Create();
        var buffer = new byte[81920];
        long written = 0;
        int n;
        while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            output.Write(buffer, 0, n);
            sha.TransformBlock(buffer, 0, n, null!, 0);
            written += n;
        }
        sha.TransformFinalBlock([], 0, 0);
        if (written != entry.Length)
            throw new SetupException(UiLoc.T("安装包内容不完整（解压长度不符）：") + entry.FullName);
        return BitConverter.ToString(sha.Hash!).Replace("-", "");
    }

    /// <summary>
    /// 完整性校验：清单里每个文件都在暂存目录里、长度与哈希与解压时一致，
    /// 而且唯一入口 QControl.exe 非空。任何一条不满足就中止，目标目录不受影响。
    /// </summary>
    internal void Verify()
    {
        foreach (var pair in _hashes)
        {
            var file = Path.Combine(_stage, pair.Key);
            if (!File.Exists(file))
                throw new SetupException(UiLoc.T("安装包校验失败（暂存文件丢失）：") + pair.Key);
            if (new FileInfo(file).Length == 0)
                throw new SetupException(UiLoc.T("安装包校验失败（0 字节文件）：") + pair.Key);
            using var fs = File.OpenRead(file);
            using var sha = SHA256.Create();
            var actual = BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", "");
            if (!string.Equals(actual, pair.Value, StringComparison.OrdinalIgnoreCase))
                throw new SetupException(UiLoc.T("安装包校验失败（文件校验和不一致）：") + pair.Key);
        }

        var exe = Path.Combine(_stage, SetupOptions.MainExe);
        if (!File.Exists(exe) || new FileInfo(exe).Length == 0)
            throw new SetupException(UiLoc.T("解包后没找到 ") + SetupOptions.MainExe + UiLoc.T("，安装包可能不完整。"));
    }

    internal InstallTransaction BeginTransaction() => InstallTransaction.Begin(Root, _stage);

    /// <summary>
    /// 把暂存文件提交到目标目录。目标已存在时逐文件走事务；全新安装直接整目录改名，
    /// 一步到位（同卷改名，不搬字节）。
    /// </summary>
    internal void CommitFiles(InstallTransaction txn, CancellationToken ct)
    {
        if (!Directory.Exists(Root))
        {
            var parent = Path.GetDirectoryName(Root);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            try
            {
                Directory.Move(_stage, Root);
                return;
            }
            catch (IOException)
            {
                // 这期间目标目录被建出来了（并发安装 / 杀软抢先建目录）：退回逐文件搬
                Directory.CreateDirectory(Root);
            }
        }

        var files = Directory.GetFiles(_stage, "*", SearchOption.AllDirectories)
                             .OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
        var done = 0;
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var rel = Compat.GetRelativePath(_stage, file);
            txn.ReplaceFile(file, Path.Combine(Root, rel), "payload");
            done++;

            var fault = Payload.CommitFaultForTest?.Invoke(rel, done);
            if (fault is not null) throw fault;
        }
    }

    public void Dispose()
    {
        if (_handedOff) return;
        try { if (Directory.Exists(_txnDir)) Directory.Delete(_txnDir, recursive: true); }
        catch (Exception ex) { Log.Warn(UiLoc.T($"暂存目录没删干净（{_txnDir}）：{ex.Message}")); }
        _handedOff = true;
    }
}
