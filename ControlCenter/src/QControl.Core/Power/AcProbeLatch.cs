namespace QControl.Core.Power;

/// <summary>
/// 插电探测的"连续两次才算数"锁存器：电池上每 250 ms 喂一次 ACLineStatus，
/// 只有真正**第一次**确认回插才返回 true（叫醒采样线程）。
///
/// 为什么单独放在 Core：这是纯状态判定，要能单测钉住；<c>Timer</c> 与采样线程
/// 属于 App 层，进不了测试工程。
///
/// ⚠️ 三态不可简化成"读到 true 就计数"：叫醒之后采样线程未必立刻翻转电池态
///    （那一拍可能正在读 EC，或恰好读不到档位而重试）。这时后面的探测必须保持
///    在"已叫醒"态，不能因为一次读取又回到"只看到一次"，否则每 500 ms 就会
///    重复 Set 一次唤醒事件，把电池档 2 秒一拍的节奏打乱。
/// </summary>
public sealed class AcProbeLatch
{
    /// <summary>0 = 这一轮没看到插电；1 = 看到一次；2 = 已经叫醒过。</summary>
    private int _state;

    /// <summary>
    /// 喂一个读数。<paramref name="plugged"/> 为 false / null（读不到）就清零重来；
    /// 连续两次 true 时**只返回一次 true**。
    /// </summary>
    public bool Observe(bool? plugged)
    {
        if (plugged != true)
        {
            Volatile.Write(ref _state, 0);
            return false;
        }

        var seen = Volatile.Read(ref _state);
        if (seen == 0)
        {
            Interlocked.CompareExchange(ref _state, 1, 0);
            return false;
        }
        // 只有 1 → 2 这一次跃迁才叫醒；state 已经是 2 时保持不动。
        return seen == 1 && Interlocked.CompareExchange(ref _state, 2, 1) == 1;
    }

    /// <summary>离开电池态时归零：下一次回插必须重新连续确认两次。</summary>
    public void Reset() => Volatile.Write(ref _state, 0);
}
