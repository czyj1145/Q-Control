using System.Text;
using QControl.Shared;

namespace QControl.Setup;

/// <summary>提交日志里的一条文件操作。恢复时按倒序执行。</summary>
internal sealed class TransactionEntry(string target, string backupName, bool existed, string kind)
{
    public string Target { get; } = target;
    public string BackupName { get; } = backupName;
    public bool Existed { get; } = existed;
    public string Kind { get; } = kind;
}

/// <summary>提交日志里的一条目录操作（新建 = 回滚时删，删除 = 回滚时重建）。</summary>
internal sealed class TransactionDirectory(string path, bool existed)
{
    public string Path { get; } = path;
    public bool Existed { get; } = existed;
}

/// <summary>从磁盘读出来的事务现场，供失败恢复与下次启动恢复共用。</summary>
internal sealed class TransactionInfo(string dir, string root, string stage, string backup,
                                      string journal, string state)
{
    public string Dir { get; } = dir;
    public string Root { get; } = root;
    public string Stage { get; } = stage;
    public string Backup { get; } = backup;
    public string Journal { get; } = journal;
    public string State { get; } = state;
    public List<TransactionEntry> Entries { get; } = [];
    public List<TransactionDirectory> Directories { get; } = [];

    public string BackupPath(string name) => Path.Combine(Backup, name);
}

/// <summary>
/// 覆盖安装的文件事务。
///
/// 为什么要它（2026-12-21）：旧实现先 `File.Delete(target)` 再 `File.Move(stage, target)`，
/// 中途 I/O 失败就留下"新文件盖了一半、旧文件还剩一半"的目录；版本登记/快捷方式又是在
/// 这之后才写，于是旧版 exe 被换掉、注册表却还是旧版本，重启之后连入口都对不上。
///
/// 现在每一次覆盖都走同一条路径：
///   1. 先把**旧目标改名**进同卷 backup 目录（同卷改名不搬字节，且 Linux 式"删了再写"的
///      空窗期也没有了）；
///   2. 在动第一刀之前把意图写进 journal，每个操作都 Flush(true)；
///   3. 再把暂存文件搬进目标位置；
///   4. 全部成功才把 journal 标成 committed，删 backup。
/// 失败时按倒序恢复：backup 存在就把旧文件搬回去，原本不存在的新文件删掉。
///
/// ⚠️ Windows 文件占用：正在运行的 exe/dll 既不能 Delete 也不能 Move（共享节句柄会挡住），
///    `File.Replace` 同样挡。所以停实例必须在事务开始**之前**完成；恢复阶段如果仍被杀软/
///    索引器短暂握着，就带退避重试。重试到最后仍失败时**保留 backup 和 journal**，
///    明确报错而不是假装回滚成功 —— 下次运行安装器会先恢复这笔挂起事务。
/// </summary>
internal sealed class InstallTransaction : IDisposable
{
    private const string Header = "QCONTROL-INSTALL-TXN 1";
    private const int RetryTimes = 12;
    private const int RetryDelayMs = 200;

    private readonly string _dir;
    private readonly string _journal;
    private readonly string _backup;
    private int _nextId;
    private bool _finished;

    private InstallTransaction(string dir, string root, string stage, string backup, string journal)
    {
        _dir = dir;
        _journal = journal;
        _backup = backup;
        Info = new TransactionInfo(dir, root, stage, backup, journal, "preparing");
    }

    public TransactionInfo Info { get; }
    public bool Finished => _finished;

    /// <summary>固定路径：同一安装目录只有一笔事务，下次启动不需要猜随机后缀。</summary>
    public static string DirectoryFor(string root) => root.TrimEnd('\\', '/') + ".qcontrol-txn";

    /// <summary>开始一笔新事务。要求在动目标之前调用；旧的事务必须先恢复/清掉。</summary>
    public static InstallTransaction Begin(string root, string stage)
    {
        var dir = DirectoryFor(root);
        var journal = Path.Combine(dir, "journal.txt");
        // 暂存目录（Stage）会先建好同名的 txn 目录；真正表示"有未完成事务"的是提交日志。
        if (File.Exists(journal))
            throw new SetupException(UiLoc.T("上一次安装留下了未完成的事务，请先重新运行安装包以恢复：") + dir);

        var backup = Path.Combine(dir, "backup");
        Directory.CreateDirectory(backup);

        var txn = new InstallTransaction(dir, root, stage, backup, journal);
        txn.Append(Header);
        txn.Append("root=" + Enc(root));
        txn.Append("stage=" + Enc(stage));
        txn.Append("backup=" + Enc(backup));
        txn.Append("state=preparing");
        return txn;
    }

    /// <summary>读挂起事务。日志不存在（解压阶段就崩了）返回 null —— 目标目录一定没被动过。</summary>
    public static TransactionInfo? Read(string root)
    {
        var dir = DirectoryFor(root);
        if (!Directory.Exists(dir)) return null;
        return ReadInfo(dir);
    }

    private static TransactionInfo? ReadInfo(string dir)
    {
        var journal = Path.Combine(dir, "journal.txt");
        if (!File.Exists(journal)) return null;

        string[] lines;
        try { lines = File.ReadAllLines(journal, Encoding.UTF8); }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("读提交记录失败（保留现场，不猜着恢复）：") + ex.Message);
            return null;
        }
        if (lines.Length == 0 || !string.Equals(lines[0], Header, StringComparison.Ordinal)) return null;

        string root = "", stage = "", backup = "", state = "preparing";
        var info = new TransactionInfo(dir, "", "", "", journal, state);
        foreach (var line in lines.Skip(1))
        {
            var parts = line.Split('\t');
            if (parts[0] == "OP" && parts.Length >= 5)
            {
                info.Entries.Add(new TransactionEntry(Dec(parts[1]), Dec(parts[2]),
                                                      parts[3] == "1", parts[4]));
            }
            else if (parts[0] == "DIR" && parts.Length >= 3)
            {
                info.Directories.Add(new TransactionDirectory(Dec(parts[1]), parts[2] == "1"));
            }
            else if (line.StartsWith("root=", StringComparison.Ordinal)) root = Dec(line.Substring(5));
            else if (line.StartsWith("stage=", StringComparison.Ordinal)) stage = Dec(line.Substring(6));
            else if (line.StartsWith("backup=", StringComparison.Ordinal)) backup = Dec(line.Substring(7));
            else if (line.StartsWith("state=", StringComparison.Ordinal)) state = line.Substring(6);
        }
        return new TransactionInfo(dir, root, stage,
                                   backup.Length > 0 ? backup : Path.Combine(dir, "backup"),
                                   journal, state);
    }

    private void Append(string line)
    {
        using var fs = new FileStream(_journal, FileMode.Append, FileAccess.Write, FileShare.Read);
        using var sw = new StreamWriter(fs, new UTF8Encoding(false));
        sw.WriteLine(line);
        sw.Flush();
        // 进程崩了以后 OS 缓存还在，Flush() 足够；Flush(true) 是给断电也留证据。
        fs.Flush(true);
    }

    private string NextBackupName() => "f" + (++_nextId).ToString("D4") + ".bak";

    /// <summary>为新文件建父目录；每建一层都先记日志，恢复时才能把它收掉。</summary>
    public void EnsureParent(string target)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(target));
        if (string.IsNullOrEmpty(dir)) return;
        var missing = new Stack<string>();
        var cur = dir;
        while (!Directory.Exists(cur) && !IsRoot(cur))
        {
            missing.Push(cur);
            var parent = Path.GetDirectoryName(cur);
            if (string.IsNullOrEmpty(parent) || parent == cur) break;
            cur = parent;
        }
        while (missing.Count > 0)
        {
            var next = missing.Pop();
            Append("DIR\t" + Enc(next) + "\t0");
            Directory.CreateDirectory(next);
        }
    }

    /// <summary>
    /// 只先把已有目标挪进 backup，留给调用方随后自己写新内容（快捷方式走这条路：
    /// COM 的 IPersistFile.Save 是自己写文件的，没法借事务的 Move）。
    /// </summary>
    public void BackupOnly(string target, string kind)
    {
        Directory.CreateDirectory(_backup);
        var name = NextBackupName();
        var existed = File.Exists(target);
        Append("OP\t" + Enc(target) + "\t" + Enc(name) + "\t" + (existed ? "1" : "0") + "\t" + kind);
        if (existed) MoveWithRetry(target, Info.BackupPath(name), "备份 " + target);
    }

    /// <summary>把暂存文件搬到目标位置（旧目标先进 backup）。</summary>
    public void ReplaceFile(string source, string target, string kind)
    {
        if (!File.Exists(source))
            throw new SetupException(UiLoc.T("暂存文件丢失：") + source);
        EnsureParent(target);
        BackupOnly(target, kind);
        MoveWithRetry(source, target, "写入 " + target);
    }

    /// <summary>从安装目录之外复制文件到目标（没有精简卸载器资源时的回退路径）。</summary>
    public void CopyFile(string source, string target, string kind)
    {
        EnsureParent(target);
        BackupOnly(target, kind);
        Retry(() => File.Copy(source, target, overwrite: true), "复制 " + target);
    }

    /// <summary>把嵌入的精简卸载器写到目标（旧目标先进 backup）。</summary>
    public void WriteBytes(byte[] bytes, string target, string kind)
    {
        EnsureParent(target);
        BackupOnly(target, kind);
        Retry(() => File.WriteAllBytes(target, bytes), "写入 " + target);
    }

    /// <summary>把旧文件从安装目录挪走（清残留也走 backup，而不是直接删）。</summary>
    public void RemoveFile(string target, string kind) => BackupOnly(target, kind);

    /// <summary>删空目录；回滚时按原样重建。</summary>
    public void RemoveEmptyDir(string dir)
    {
        if (!Directory.Exists(dir) || Directory.EnumerateFileSystemEntries(dir).Any()) return;
        Append("DIR\t" + Enc(dir) + "\t1");
        try { Directory.Delete(dir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warn(UiLoc.T($"空目录暂未删掉（被占用，不影响安装）：{dir} —— {ex.Message}"));
        }
    }

    /// <summary>全部步骤成功：标记提交完成并删 backup。backup 删不掉留给下次启动收拾。</summary>
    public void Commit()
    {
        WriteState(_journal, "committed");
        _finished = true;
        TryDeleteDirectory(_dir);
    }

    /// <summary>失败回滚（含快照里的注册表/快捷方式由调用方先恢复）。回滚不了就保留现场。</summary>
    public void Rollback()
    {
        if (_finished) return;
        // 先置位：回滚失败时必须把 backup 留在磁盘上，Dispose 不能再顺手删现场。
        _finished = true;
        RollbackInfo(ReadInfo(_dir) ?? Info);
        TryDeleteDirectory(_dir);
    }

    /// <summary>
    /// 下次启动/重试前的挂起事务恢复。返回 true 表示确实恢复了一笔。
    /// sideEffects 在安装器里负责恢复注册表版本登记与快捷方式，必须在文件恢复前跑。
    /// </summary>
    public static bool RecoverPending(string root, Action<TransactionInfo>? sideEffects = null)
    {
        var info = Read(root);
        if (info is null)
        {
            // 没有日志但目录在：解压阶段就崩了，目标目录一定没动过。
            TryDeleteDirectory(DirectoryFor(root));
            return false;
        }
        if (info.State == "committed")
        {
            TryDeleteDirectory(info.Dir);   // 提交成功后只剩清理没做完
            return false;
        }

        Log.Warn(UiLoc.T("发现上次未完成的安装事务，正在恢复：") + info.Dir);
        sideEffects?.Invoke(info);
        RollbackInfo(info);
        TryDeleteDirectory(info.Dir);
        Log.Info(UiLoc.T("旧版本已恢复，可以重新升级"));
        return true;
    }

    private static void RollbackInfo(TransactionInfo info)
    {
        WriteState(info.Journal, "rollingback");
        var problems = new List<string>();

        for (var i = info.Entries.Count - 1; i >= 0; i--)
        {
            var op = info.Entries[i];
            var backup = info.BackupPath(op.BackupName);
            try
            {
                if (op.Existed)
                {
                    if (!File.Exists(backup)) continue;      // 旧文件还没挪走，目标仍是旧的
                    var parent = Path.GetDirectoryName(op.Target);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    if (File.Exists(op.Target)) DeleteWithRetry(op.Target);
                    MoveWithRetry(backup, op.Target, "恢复 " + op.Target);
                }
                else if (File.Exists(op.Target))
                {
                    DeleteWithRetry(op.Target);              // 这次新加的文件，回滚要收掉
                }
            }
            catch (Exception ex)
            {
                problems.Add(op.Target + "：" + ex.Message);
                Log.Error(UiLoc.T("恢复失败：") + op.Target + " —— " + ex.Message);
            }
        }

        for (var i = info.Directories.Count - 1; i >= 0; i--)
        {
            var d = info.Directories[i];
            try
            {
                if (d.Existed) Directory.CreateDirectory(d.Path);
                else if (Directory.Exists(d.Path) && !Directory.EnumerateFileSystemEntries(d.Path).Any())
                    Directory.Delete(d.Path);
            }
            catch (Exception ex)
            {
                problems.Add(d.Path + "：" + ex.Message);
            }
        }

        if (problems.Count > 0)
        {
            WriteState(info.Journal, "rollback-failed");
            throw new SetupException(
                UiLoc.T("旧版本恢复不完整，backup 已保留在：") + info.Backup
                + UiLoc.T("\n\n请关掉占用这些文件的程序后重新运行安装包：\n  ")
                + string.Join("\n  ", problems.Take(5)));
        }

        WriteState(info.Journal, "committed");   // 恢复完成，下次只做清理
    }

    private static void WriteState(string journal, string state)
    {
        try
        {
            using var fs = new FileStream(journal, FileMode.Append, FileAccess.Write, FileShare.Read);
            using var sw = new StreamWriter(fs, new UTF8Encoding(false));
            sw.WriteLine("state=" + state);
            sw.Flush();
            fs.Flush(true);
        }
        catch (Exception ex)
        {
            Log.Warn(UiLoc.T("写提交记录状态失败：") + ex.Message);
        }
    }

    private static void Retry(Action action, string what)
    {
        for (var i = 0; i < RetryTimes; i++)
        {
            try { action(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (i == RetryTimes - 1)
                    throw new SetupException(UiLoc.T($"{what} 失败（文件仍被占用）：{ex.Message}\n\n")
                        + UiLoc.T("请关闭控制中心 / 资源管理器里打开的程序后重试。"));
                Thread.Sleep(RetryDelayMs);
            }
        }
    }

    private static void MoveWithRetry(string source, string target, string what)
    {
        Retry(() =>
        {
            if (File.Exists(source)) ClearReadOnly(source);
            if (File.Exists(target)) ClearReadOnly(target);
            File.Move(source, target);
        }, what);
    }

    private static void DeleteWithRetry(string target)
    {
        Retry(() =>
        {
            ClearReadOnly(target);
            File.Delete(target);
        }, "删除 " + target);
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0) File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
        }
        catch { /* 没权限清就不清，后面的 Move/Delete 自己会报错 */ }
    }

    private static bool IsRoot(string path)
        => string.Equals(path, Path.GetPathRoot(path), StringComparison.OrdinalIgnoreCase);

    private static string Enc(string text)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(text ?? ""));

    private static string Dec(string text)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(text)); }
        catch { return ""; }
    }

    private static void TryDeleteDirectory(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
        catch (Exception ex) { Log.Warn(UiLoc.T($"事务目录没删干净（{dir}）：{ex.Message}")); }
    }

    public void Dispose()
    {
        // 正常路径已 Commit/Rollback；异常路径由调用方显式 Rollback（要先恢复快照），
        // 这里只兜底清掉还没开始改目标的现场。
        if (_finished) return;
        TryDeleteDirectory(_dir);
        _finished = true;
    }
}
