namespace QControl.Core.Power;

/// <summary>
/// 按档 DPTF PL1 观测的**档位稳定闸**：同一档位连续保持 <see cref="SettleMs"/> 才放行记录。
///
/// <para>
/// 为什么需要：观测值按档存进 `stock-pl.json` 且只抬高不降低（DPTF 会随温度临时压低，
/// 瞬态低值不能当默认值），因此一次记错就永久留下错误默认。而切档后有两个过渡窗口：
/// 状态快照里的 `perf.mode` 可能仍复用旧档位（≤1.2 s），此时 MCHBAR 已经是新档的高值，
/// 直接拿快照档位当键会把高档读数记到旧档头上（例如办公档被记成 110 W）。
/// </para>
/// <para>
/// 档位必须由调用方现读 EC 后传入，不读硬件、纯逻辑，便于回归测试。
/// </para>
/// </summary>
public sealed class DptfObserveGate
{
    /// <summary>同一档位要持续这么久才允许记录观测（毫秒）。</summary>
    public const long SettleMs = 1500;

    private readonly object _lock = new();
    private string? _mode;
    private long _sinceMs;

    /// <summary>
    /// 档位为 <paramref name="mode"/>、时刻为 <paramref name="nowMs"/> 时可否记录观测。
    /// 首次见到某档位或档位刚变化时返回 false 并重新计时；同档持续满 <see cref="SettleMs"/> 后返回 true。
    /// 空档位一律拒绝。
    /// </summary>
    public bool Allow(string? mode, long nowMs)
    {
        if (string.IsNullOrWhiteSpace(mode)) return false;
        lock (_lock)
        {
            if (!string.Equals(_mode, mode, StringComparison.Ordinal))
            {
                _mode = mode;
                _sinceMs = nowMs;
                return false;
            }
            return nowMs - _sinceMs >= SettleMs;
        }
    }

    /// <summary>清掉已记档位（例如恢复出厂 / 重置状态后要求重新计时）。</summary>
    public void Reset()
    {
        lock (_lock)
        {
            _mode = null;
            _sinceMs = 0;
        }
    }
}
