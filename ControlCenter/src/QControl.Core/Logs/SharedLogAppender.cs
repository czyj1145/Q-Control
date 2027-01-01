using System.Security.Cryptography;
using System.Text;
using QControl.Core.Security;

namespace QControl.Core.Logs;

/// <summary>
/// 多个进程**同时**往同一个日志文件追加一行时用的写入器。
///
/// 为什么不能直接 <c>new FileStream(path, FileMode.Append, ...)</c> 各写各的：
/// 每个进程拿到的文件指针是**自己那一瞬间**的末尾，之后别人追加了多少它并不知道。
/// 于是 B 从旧位置接着写，就把 A 刚写的那几行盖掉 —— 2026-11-08 的运行日志里出现过
/// 乱序（<c>19:16:26</c> 排在 <c>19:16:17</c> 前面）和半截行
/// （<c>ve] 已接管风扇…</c>）：提权跳板进程与正式实例重叠的那十几秒正是这种局面。
/// 日志是开机排障唯一的证据，行被覆盖等于"显示错的"，比少一行更糟。
///
/// 两条措施缺一不可：
///   · 每次写前 <c>Seek(0, End)</c> —— 补上别人刚追加的字节，指针不再落在旧位置；
///   · 命名 Mutex 把「Seek → 写 → Flush」包成跨进程临界区 —— 光 Seek 不够，
///     两个进程可能同时 Seek 到同一个末尾，再各自写入仍会互相覆盖。
///
/// ⚠️ 锁名按文件全路径取哈希：同一目录同一份日志的进程才会互相等，
///    不同日志（<c>--log</c> 指到别处 / 临时调试目录）互不干扰。
///    <c>Local\</c> 是会话作用域 —— 自启任务与桌面进程属于同一用户会话，够了；
///    <c>Global\</c> 要 SeCreateGlobalPrivilege，非管理员实例建不出来。
/// </summary>
public sealed class SharedLogAppender : IDisposable
{
    private FileStream _fs;
    private readonly Mutex? _gate;
    private bool _disposed;
    private int _writes;

    /// <summary>
    /// 等跨进程锁的上限。**不能无限等**：对端（提权跳板 / 绿色版副本）持锁后挂住的话，
    /// 这里会把采样线程一起冻住 —— 采样一停，`Temps` 10 秒后变"未知"、曲线一个字节都不写、
    /// 卡转自救也卡在同一线程上。日志可以少一行，控制线程不能停（2026-11-23 审查）。
    /// </summary>
    private static readonly TimeSpan GateTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 本进程因为拿不到跨进程写锁而放弃的行数（累计，不随开关/轮转清零）。
    ///
    /// 等锁超时时仍然 return true —— 不能让采样线程冻在日志锁上（见 GateTimeout）。
    /// 但"少了几行"必须能被看见：界面与接口读这个计数，如实报出未落盘的行数。
    /// </summary>
    private static long _dropped;

    /// <summary>本进程未落盘的日志行数（跨进程写锁超时导致）。</summary>
    public static long DroppedLines => Interlocked.Read(ref _dropped);

    public SharedLogAppender(string path)
    {
        FilePath = System.IO.Path.GetFullPath(path);

        // 带 Delete 共享：外部（资源管理器 / 清理按钮）能在我们写的时候删掉或改名，
        // 这一条不能丢 —— 否则「清理日志」会连当天那份都删不掉。
        _fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write,
                             FileShare.ReadWrite | FileShare.Delete);
        _gate = TryCreateGate(FilePath);
    }

    public string FilePath { get; }

    /// <summary>磁盘上这份日志此刻的真实大小（含别的进程刚写的字节）。</summary>
    public long Length => _fs.Length;

    /// <summary>追加一行（自带换行）。false = 写坏了，调用方该停用这个写入器、如实报原因。</summary>
    public bool WriteLine(string line)
    {
        if (_disposed) return false;      // 已释放：如实报失败，调用方该换/停用这个写入器

        var held = false;
        try
        {
            if (_gate is not null)
            {
                try
                {
                    held = _gate.WaitOne(GateTimeout);
                }
                catch (AbandonedMutexException)
                {
                    // 上一个写者被强杀：OS 已经把所有权交给本线程，照常写并归还即可，
                    // 不 Release 的话后面每次 WaitOne 都会一直抛 abandoned。
                    held = true;
                }
                catch
                {
                    held = false;      // 锁建不起来/被拒绝：退化成只靠 Seek，不为此丢日志
                }

                // 没拿到锁就**别写**：不持锁的 Seek+Write 正是这个类要消灭的互相覆盖。
                // 少一行日志，换采样线程不被冻住（见 GateTimeout 注释）；
                // 仍返回 true 给调用方，但把丢弃计入 DroppedLines，让界面与接口看得见。
                if (!held)
                {
                    Interlocked.Increment(ref _dropped);
                    return true;
                }
            }

            // 路径可能已经被**别的进程**轮转/清理掉了（它们 Dispose + Move + 新建），
            // 而我们的句柄还指着旧文件 —— 之后每一行都写进"已无目录项"的文件，
            // 界面上看得见的那份日志里一行都没有，`Length` 上限也失效。
            // 每 16 行核对一次，不对就重开（本进程这一侧等价于也跟着换了一份）。
            if (++_writes % 16 == 0 && PathReplaced()) Reopen();

            _fs.Seek(0, SeekOrigin.End);
            var bytes = Encoding.UTF8.GetBytes(line + Environment.NewLine);
            _fs.Write(bytes, 0, bytes.Length);
            _fs.Flush();                  // 开机阶段随时可能被强杀，每行都要真落盘
            return true;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        catch (ObjectDisposedException) { return false; }
        finally
        {
            if (held)
            {
                try { _gate!.ReleaseMutex(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try { _fs.Dispose(); } catch { }
        try { _gate?.Dispose(); } catch { }
    }

    /// <summary>
    /// 路径还指着我这个句柄吗（被删除 / 轮转 = 不是了）。
    /// 不能只看长度：新文件在下次核对前已经写得比旧句柄更长时，长度判据会漏检，
    /// 之后每行都落进已无目录项的归档里。按卷序列号 + 文件索引比对文件身份。
    /// </summary>
    private bool PathReplaced()
    {
        try
        {
            var info = new FileInfo(FilePath);
            if (!info.Exists) return true;               // 被「清理日志」删掉了
            if (info.Length < _fs.Length) return true;   // 轮转/清空：路径指向的是新的小文件
            if (!FileIdentity.TryForHandle(_fs.SafeFileHandle, out var ours, out _)) return false;
            if (!FileIdentity.TryForPath(FilePath, out var disk, out _)) return true;
            return !FileIdentity.Same(ours, disk);       // 路径已换成另一个文件（哪怕更大）
        }
        catch
        {
            return false;                                // 查不动就照旧写，别把日志弄停
        }
    }

    private void Reopen()
    {
        // ⚠️ 先建新句柄、再放旧句柄：反过来写的话，一旦新句柄因为目录被删/权限变化
        // 建不出来，_fs 就停在已释放状态，之后每一行都走 ObjectDisposedException
        // ⇒ 日志静默停写，而用户正是指望这份日志排障。旧句柄持有 Delete 共享，
        // 与新句柄同时存在一瞬间没有冲突。
        var old = _fs;
        _fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write,
                             FileShare.ReadWrite | FileShare.Delete);
        try { old.Dispose(); } catch { }
    }

    private static Mutex? TryCreateGate(string path)
    {
        try
        {
            var hash = Convert.ToHexString(
                SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant())))[..16];
            return new Mutex(false, "Local\\QControl-Log-" + hash);
        }
        catch
        {
            return null;      // 没有命名对象权限：仍写日志，只是少了跨进程互斥
        }
    }
}
