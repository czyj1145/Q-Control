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
/// `Local\`，避免不同会话同时占用 EC）+ 一条**专职持有线程**。为什么要那条线程：`Mutex` 的所有权绑定在线程上，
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
    public string Name => _lease.Name;

    /// <summary>此刻拿不到通道的原因（给用户看的那句话）。</summary>
    public string BusyReason => !_lease.Available ? NoChannelMessage : BusyMessage;

    /// <summary>这条进程现在有没有 EC 通道的所有权。</summary>
    public bool IsOwner => _lease.IsOwner;

    private readonly NamedMutexLease _lease;
    private double _lastTryAt;

    private EcOwner(NamedMutexLease lease) => _lease = lease;

    /// <summary>
    /// 创建并向通道申请所有权。拿不到就 <see cref="IsOwner"/> 为 false（不抛 ——
    /// 拿不到是**正常状态**，第二份实例就该这样，而不是崩）。
    /// </summary>
    /// <param name="baseName">互斥体基名；测试用唯一名字，生产用 <see cref="DefaultName"/>。</param>
    /// <param name="waitMs">等多久（默认 0 = 只试一次）。</param>
    /// <param name="allowSessionFallback">
    /// 拿不到 `Global\` 时是否退回 `Local\`。**生产必须是 false**；
    /// 只有单测在非管理员环境下跑时才需要它。
    /// </param>
    public static EcOwner Start(string? baseName = null, int waitMs = 0, bool allowSessionFallback = false)
        => new(new NamedMutexLease(baseName ?? DefaultName, allowSessionFallback, "ec-owner-hold", waitMs));

    /// <summary>
    /// 没拿到时再试一次（对方可能已经退出）。节流到 30 秒一次 —— 采样每秒都问一遍也没意义。
    /// 返回当前是否持有。
    /// </summary>
    public bool TryAcquire(int waitMs = 0)
    {
        if (!_lease.Available) return false;
        if (_lease.IsOwner) return true;
        if (_lease.IsDisposed) return false;

        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        lock (_lease)
        {
            if (_lease.IsOwner) return true;
            if (now - _lastTryAt < 30) return false;
            _lastTryAt = now;
            _lease.Begin(waitMs);
            return _lease.IsOwner;
        }
    }

    public void Dispose() => _lease.Dispose();
}
