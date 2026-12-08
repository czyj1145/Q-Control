using System.Threading;

namespace QControl.Core.Concurrency;

/// <summary>
/// 一次性占位的互斥门：同一时刻只允许一段动作真正执行，后来者直接拿到"没抢到"。
/// </summary>
/// <para>
/// 用于两类后台维护动作（工作集修剪与 GC 提交回收）的互相让路。它们各自原本就有
/// 自己的 in-flight 标志，但那两层检查之间存在窗口：两边都看到对方"没在跑"之后
/// 才各自进 Run，最后两发全堆回收并发执行。把占位动作收敛到这一层，抢不到就
/// 立刻返回，调用方按"这一轮没做成"处理即可。
/// </para>
/// <remarks>
/// 刻意只提供 TryEnter / Exit，不提供等待：维护动作错过一轮不会有副作用，
/// 等下一拍再试比把采样线程或关机流程卡在这里安全。
/// </remarks>
public sealed class SingleFlightGate
{
    private int _busy;

    /// <summary>当前有没有动作占着门。</summary>
    public bool Busy => Volatile.Read(ref _busy) != 0;

    /// <summary>抢到 true 的那一方负责在 finally 里调 <see cref="Exit"/>。</summary>
    public bool TryEnter() => Interlocked.CompareExchange(ref _busy, 1, 0) == 0;

    /// <summary>放行下一位。必须由抢到门的那一方调用。</summary>
    public void Exit() => Volatile.Write(ref _busy, 0);
}
