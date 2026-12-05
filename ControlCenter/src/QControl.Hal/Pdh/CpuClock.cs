namespace QControl.Hal.Pdh;

/// <summary>
/// CPU 实际主频（MHz）= 标称基频 × `\Processor Information(_Total)\% Processor Performance` / 100。
///
/// 为什么不用 `CallNtPowerInformation(ProcessorInformation).CurrentMhz`（2026-12-05）：
/// 那个字段在 HWP / Speed Shift 机型上**不随负载变化**，本机 i9-13900HX 恒返回 2200
/// （= 标称基频），空载和满载一个数，界面上就是「频率一直不动」。
/// 它还在，但不作为本机口径 —— 只在 PDH 这条路彻底不可用时兜底。
///
/// 现在这条路与资源管理器 / 任务管理器的「速度」字段**同一个算式**，实测会动：
/// <code>
///   % Processor Performance   3851 → 9899      （空载 847 MHz → 负载 2178 MHz）
/// </code>
///
/// ⚠️ 基频必须取 `\Processor Information(_Total)\Processor Frequency`（本机 2200），
///   **不能取注册表 `~MHz`**：本机那个键是 2419，按它算会整体高 10%。
///   `Processor Frequency` 恒为标称值、不随负载变，正好当乘数（它不是当前频率，别混）。
/// </summary>
public sealed class CpuClock : IDisposable
{
    private const string PerfCounter = @"\Processor Information(_Total)\% Processor Performance";
    private const string BaseCounter = @"\Processor Information(_Total)\Processor Frequency";

    private readonly object _lock = new();
    private IntPtr _query;
    private IntPtr _perfCounter;
    private IntPtr _baseCounter;
    private double _retryAt;

    /// <summary>标称基频（MHz），读到一次就留住 —— 它在同一台机器上不变。</summary>
    private double _baseMhz;

    /// <summary>最近一次失败原因（诊断口用）。</summary>
    public string? Why { get; private set; }

    /// <summary>当前频率（MHz）；还没读到 / 值不可信时返回 null。</summary>
    public double? Mhz()
    {
        lock (_lock)
        {
            var now = Now();
            if (_query == IntPtr.Zero)
            {
                if (now < _retryAt) return null;
                if (!Open())
                {
                    _retryAt = now + PdhNative.RetrySeconds;
                    return null;
                }
            }

            if (PdhNative.PdhCollectQueryData(_query) != PdhNative.ErrorSuccess)
            {
                Reset("PdhCollectQueryData 失败");
                return null;
            }

            // 第一拍常常还是 PDH_CSTATUS_INVALID_DATA（没有可用的上一拍），
            // 这一轮就返回 null，下一拍自然有值 —— 不要拿无效值当真值。
            if (!TryValue(_perfCounter, out var perf))
            {
                return null;
            }

            // % 单位：100 = 标称频率。0 / 离谱值都当「没读到」
            if (!(perf > 0 && perf < 1000)) return null;

            if (_baseMhz <= 0 && !TryValue(_baseCounter, out _baseMhz)) return null;
            if (!(_baseMhz >= 100 && _baseMhz <= 10000)) return null;

            var mhz = _baseMhz * perf / 100.0;

            // 越界当「没读到」：常见于计数器在睡眠唤醒后回 0 或离谱值
            if (!(mhz >= 100 && mhz <= 8000)) return null;
            return mhz;
        }
    }

    private static double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    private static bool TryValue(IntPtr counter, out double value)
    {
        value = 0;
        var st = PdhNative.PdhGetFormattedCounterValue(
            counter, PdhNative.FmtDouble | PdhNative.FmtNoCap100, out _, out var val);
        if (st != PdhNative.ErrorSuccess || val.CStatus != 0) return false;
        value = val.DoubleValue;
        return true;
    }

    private bool Open()
    {
        var st = PdhNative.PdhOpenQueryW(null, 0, out var hq);
        if (st != PdhNative.ErrorSuccess)
        {
            Why = $"PdhOpenQuery 失败 0x{st:X}";
            return false;
        }

        st = PdhNative.PdhAddEnglishCounterW(hq, PerfCounter, 0, out var perf);
        if (st != PdhNative.ErrorSuccess)
        {
            Why = $"PdhAddEnglishCounter(% Processor Performance) 失败 0x{st:X}";
            PdhNative.PdhCloseQuery(hq);
            return false;
        }

        // 标称基频拿不到就整条路作废：没有乘数，宁可回兜底也不给错数
        st = PdhNative.PdhAddEnglishCounterW(hq, BaseCounter, 0, out var baseC);
        if (st != PdhNative.ErrorSuccess)
        {
            Why = $"PdhAddEnglishCounter(Processor Frequency) 失败 0x{st:X}";
            PdhNative.PdhCloseQuery(hq);
            return false;
        }

        _query = hq;
        _perfCounter = perf;
        _baseCounter = baseC;
        Why = null;
        return true;
    }

    private void Reset(string why)
    {
        if (_query != IntPtr.Zero)
        {
            try { PdhNative.PdhCloseQuery(_query); } catch { }
        }
        _query = IntPtr.Zero;
        _perfCounter = IntPtr.Zero;
        _baseCounter = IntPtr.Zero;
        Why = why;
        _retryAt = Now() + PdhNative.RetrySeconds;
    }

    public void Dispose()
    {
        lock (_lock) Reset("disposed");
    }
}
