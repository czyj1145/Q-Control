using System;
using System.Threading;

namespace QControl.Shared;

/// <summary>
/// 安装器进程间互斥（`Global\QControl-Setup` 命名互斥体）。
///
/// 为什么要有：软件内自动更新（`/silent`）和手动双击安装包（向导）没有共同的入口拦截，
/// 撞在一起就是两个提权安装器同时写同一个安装目录和事务目录 —— 事务日志能防"装坏"，
/// 但两笔交错提交可能互相把对方的 backup 当成自己的收走。从源头挡住：同一时刻只允许
/// 一个安装器动文件。
///
/// net48 / net10 共用，不依赖任何框架类型；拿不到互斥体本身（受限环境）时不挡安装。
/// </summary>
public sealed class InstallGuard : IDisposable
{
    public const string Name = "Global\\QControl-Setup";

    private readonly Mutex? _mutex;
    private readonly bool _owned;

    private InstallGuard(Mutex? mutex, bool owned)
    {
        _mutex = mutex;
        _owned = owned;
    }

    /// <summary>拿到返回守卫（用完 Dispose 释放）；被别的安装器占着返回 null。</summary>
    public static InstallGuard? TryAcquire()
    {
        Mutex m;
        try
        {
            m = new Mutex(initiallyOwned: false, Name, out _);
        }
        catch
        {
            // 互斥体创建不了（受限环境）：放弃互斥也不挡安装，事务仍是最后一道防线
            return new InstallGuard(null, false);
        }

        var owned = false;
        try
        {
            owned = m.WaitOne(TimeSpan.Zero);
        }
        catch (AbandonedMutexException)
        {
            // 上一个持有者进程被强杀：残留现场由安装事务日志兜底恢复，这里直接接管
            owned = true;
        }

        if (!owned)
        {
            m.Dispose();
            return null;
        }
        return new InstallGuard(m, owned: true);
    }

    public void Dispose()
    {
        if (_owned)
        {
            try { _mutex!.ReleaseMutex(); }
            catch { /* 持有者线程已变（不该发生），不影响安装 */ }
        }
        _mutex?.Dispose();
    }
}
