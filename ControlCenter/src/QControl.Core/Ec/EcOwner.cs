using System.Diagnostics;
using QControl.Core.Localization;

namespace QControl.Core.Ec;

/// <summary>
/// 本机 EC 通道的「**唯一主人**」—— 跨进程互斥，谁拿到谁才有资格往 <c>RW_GMWMI</c> 发命令。
///
/// <para>
/// 为什么必须要有它（2026-12-08）：`RW_GMWMI.BufferBytes` 是**跨进程共享的单槽 32 字节缓冲区**，
/// 写 → Put → 重取读回三步非原子，也没有任何跨进程锁。我们一直按"同一时刻只有一个进程在碰 EC"
/// 来设计（原厂占用时全部让开、单实例端口门、断路器、写批串行），但这些都只覆盖"进程内"或
/// "整个程序"这一层；**两个我们自己的进程同时活着**时，两条链各自持有自己的锁，仍然会把
/// 对方的命令顶掉 —— 轻则两边都读不到数，重则 EC 卡在半条命令上（关机要长按、拔电 30 秒才清）。
/// 现场能出现两个进程的路径不止一条：安装版与绿色版并存、`--port` 换端口起第二份、
/// 提权重启的窄窗口（启动器判断"端口上没有实例"之后、新进程绑定端口之前）。
/// </para>
///
/// <para>
/// 做法：一个**命名互斥体**（`Global\QControl-EcOwner`；拿不到就**没有通道**，绝不退回
/// `Local\`，理由见 <see cref="OpenMutex"/>）+ 一条**专职持有线程**。为什么要那条线程：`Mutex` 的所有权绑定在线程上，
/// 而我们的 EC 收发来自采样线程、HTTP 线程、热键线程 —— 谁都不可能"一直持有"。
/// 所以让一条后台线程 `WaitOne` 拿到它、一直握着，直到 <see cref="Dispose"/> 再
/// `ReleaseMutex`。别的线程只读 <see cref="IsOwner"/>。
/// </para>
///
/// <para>
/// 崩溃语义：持有者进程被杀 ⇒ 内核把互斥体标成 **abandoned**，下一个 <c>WaitOne</c> 抛
/// <c>AbandonedMutexException</c>，这里直接接管 —— 不需要用户清任何文件。
/// </para>
///
/// <para>
/// ⚠️ 拿不到所有权时**一个字节都不发**（读也不发）：读同样是"写 BufferBytes 再 Put"。
/// 提示文案见 <see cref="BusyMessage"/>，用户点一次「退出」就能让出来。
/// </para>
/// </summary>
public sealed class EcOwner : IDisposable
{
    /// <summary>互斥体基名（真正创建时会加 `Global\` 或 `Local\` 前缀）。</summary>
    public const string DefaultName = "QControl-EcOwner";

    /// <summary>拿不到通道时给用户看的那句话（也进 `/api/status.ec.error`）。</summary>
    public static string BusyMessage =>
        Loc.T("EC 通道正被另一个控制中心进程占用（同一时刻仅允许一个进程访问）：")
        + Loc.T("请退出多余的实例（托盘图标 → 退出），或重启本程序。");

    /// <summary>连互斥体都建不出来（通常是本进程不是管理员）时给用户看的那句话。</summary>
    public static string NoChannelMessage =>
        Loc.T("本进程没能拿到整机唯一的 EC 通道锁：EC 读写已停用。")
        + Loc.T("以管理员身份重启本程序即可恢复（只读模式下风扇转速等 EC 读数会整行隐藏）。");

    /// <summary>实际用的互斥体名（含 `Global\` / `Local\` 前缀），诊断用。</summary>
    public string Name { get; }

    /// <summary>此刻拿不到通道的原因（给用户看的那句话）。</summary>
    public string BusyReason => _mux is null ? NoChannelMessage : BusyMessage;

    /// <summary>这条进程现在有没有 EC 通道的所有权。</summary>
    public bool IsOwner => _owned;

    private readonly Mutex? _mux;
    private readonly ManualResetEventSlim _stop = new(false);
    private readonly ManualResetEventSlim _decided = new(false);
    private readonly object _takeLock = new();

    private Thread? _thread;
    private volatile bool _owned;
    private bool _disposed;
    private double _lastTryAt;

    private EcOwner(Mutex? mux, string name)
    {
        _mux = mux;
        Name = name;
    }

    /// <summary>
    /// 创建并向通道申请所有权。拿不到就 <see cref="IsOwner"/> 为 false（不抛 ——
    /// 拿不到是**正常状态**，第二份实例就该这样，而不是崩）。
    /// </summary>
    /// <param name="baseName">互斥体基名；测试用唯一名字，生产用 <see cref="DefaultName"/>。</param>
    /// <param name="waitMs">等多久（默认 0 = 只试一次）。</param>
    /// <param name="allowSessionFallback">
    /// 拿不到 `Global\` 时是否退回 `Local\`。**生产必须是 false**（见 <see cref="OpenMutex"/>）；
    /// 只有单测在非管理员环境下跑时才需要它。
    /// </param>
    public static EcOwner Start(string? baseName = null, int waitMs = 0, bool allowSessionFallback = false)
    {
        var (mux, name) = OpenMutex(baseName ?? DefaultName, allowSessionFallback);
        var owner = new EcOwner(mux, name);
        owner.Begin(waitMs);
        return owner;
    }

    /// <summary>
    /// 没拿到时再试一次（对方可能已经退出）。节流到 30 秒一次 —— 采样每秒都问一遍也没意义。
    /// 返回当前是否持有。
    /// </summary>
    public bool TryAcquire(int waitMs = 0)
    {
        if (_mux is null) return false;
        if (_owned) return true;
        if (_disposed) return false;

        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        lock (_takeLock)
        {
            if (_owned) return true;
            if (now - _lastTryAt < 30) return false;
            _lastTryAt = now;
            Begin(waitMs);
            return _owned;
        }
    }

    // ---------------------------------------------------------------- 内部

    /// <summary>
    /// 找互斥体对象：只用 `Global\`（跨会话、整机唯一）。
    ///
    /// ⚠️ **不再退回 `Local\`**（2026-12-09 复核）：`Local\` 只在本会话里唯一，而"提升版 + 普通版
    ///    同时跑"正是我们最怕的组合 —— 普通权限进程建不了 `Global\` 就退到 `Local\`，
    ///    随后拉起来的管理员实例建的是 `Global\`，两只互不可见、各自认为自己独占，
    ///    于是两条链同时往同一个单槽缓冲区写（这正是原厂抢 EC 让人长按电源键的同款事故）。
    ///    拿不到就**一个字节都不发**，风扇转速等 EC 读数整行隐藏 —— 宁可少显示，不可双主人。
    ///
    /// 提升后的进程建的那只，普通权限的同一用户通常能打开（默认 ACL 给了创建者），
    /// 所以只读模式仍然能正常读到数；真打不开就走 <see cref="NoChannelMessage"/>。
    /// </summary>
    private static (Mutex? Mux, string Name) OpenMutex(string baseName, bool allowSessionFallback)
    {
        var prefixes = allowSessionFallback
            ? new[] { @"Global\", @"Local\" }
            : new[] { @"Global\" };

        foreach (var prefix in prefixes)
        {
            var name = prefix + baseName;
            try
            {
                return (new Mutex(false, name), name);
            }
            catch (UnauthorizedAccessException)
            {
                // 已经存在但不给我们建：试着打开它来判断归属（打不开就当被别人占着）。
                try { return (Mutex.OpenExisting(name), name); }
                catch { /* 这个前缀不行，看下一个 */ }
            }
            catch (Exception)
            {
                // 名字非法 / 平台不支持等：按"没有通道"处理。
            }
        }
        return (null, "");
    }

    /// <summary>
    /// 起（或再起）那条持有线程：它 <c>WaitOne</c> 成功就算我们拿到了，然后一直挂着，
    /// 直到 <see cref="Dispose"/> 让它 <c>ReleaseMutex</c>。同一条线程上等、同一条线程上放。
    /// </summary>
    private void Begin(int waitMs)
    {
        if (_mux is null || _disposed) return;

        _decided.Reset();
        _thread = new Thread(() =>
        {
            try
            {
                bool got;
                try
                {
                    got = _mux.WaitOne(waitMs);
                }
                catch (AbandonedMutexException)
                {
                    // 上一个主人崩了（或没释放就退出）：内核把所有权直接交给这里，接管。
                    got = true;
                }
                _owned = got;
            }
            catch (Exception)
            {
                _owned = false;
            }
            finally
            {
                _decided.Set();
            }

            if (!_owned) return;

            _stop.Wait();                       // 持有到 Dispose
            try { _mux.ReleaseMutex(); } catch { /* 已经不属于我们：无所谓 */ }
            _owned = false;
        })
        {
            IsBackground = true,
            Name = "ec-owner-hold",
        };
        _thread.Start();
        // 等它把 WaitOne 做完再返回：调用方要立刻知道 IsOwner，不能"等下一拍再看"。
        _decided.Wait(Math.Max(100, waitMs + 1000));
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Set();

        // ⚠️ **只有确认持有线程已经退出，才销毁那两个事件**（2026-12-10 审查）。
        //    `Join(1000)` 超时（线程被长时间抢占、或正卡在 ReleaseMutex）时，worker 随后还要
        //    走 `finally { _decided.Set(); }`：对已 Dispose 的 ManualResetEventSlim 调 Set()
        //    抛 ObjectDisposedException，而这个异常出自 finally，**同级 catch 拦不到**，
        //    一路冒到线程根部 ⇒ 整个进程被未处理异常带走。
        //    这两个事件没有内核句柄（除非有人取过 WaitHandle），晚点交给终结器无害；
        //    相比之下"退出时把主进程炸掉"是不可接受的。
        bool finished;
        try { finished = _thread?.Join(1000) ?? true; } catch { finished = false; }
        if (!finished) return;

        _stop.Dispose();
        _decided.Dispose();
        try { _mux?.Dispose(); } catch { }
    }
}
