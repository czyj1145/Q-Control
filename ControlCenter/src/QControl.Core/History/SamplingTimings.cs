namespace QControl.Core.History;

public readonly record struct TimingSummary(int Count, double P95Ms, double MaxMs);
public readonly record struct SamplingSummary(TimingSummary Loop, TimingSummary History, int OverBudget,
    int OverBudgetWithHistory);

/// <summary>最近一段采样的耗时；精简和全量各自统计，历史只数真正尝试写盘的轮次。</summary>
public sealed class SamplingTimings
{
    private readonly object _gate = new();
    private readonly (double LoopMs, double? HistoryMs, bool OverBudget)[] _samples;
    private int _next, _count;

    public SamplingTimings(int capacity = 300) => _samples = new (double, double?, bool)[capacity];

    public void Add(double loopMs, double? historyMs, int intervalMs)
    {
        lock (_gate)
        {
            _samples[_next] = (loopMs, historyMs, loopMs > intervalMs);
            _next = (_next + 1) % _samples.Length;
            _count = Math.Min(_count + 1, _samples.Length);
        }
    }

    public SamplingSummary Read()
    {
        var loops = new List<double>();
        var history = new List<double>();
        var overBudget = 0;
        var overBudgetWithHistory = 0;
        lock (_gate)
        {
            for (var i = 0; i < _count; i++)
            {
                var sample = _samples[i];
                loops.Add(sample.LoopMs);
                if (sample.HistoryMs is { } ms)
                {
                    history.Add(ms);
                    if (sample.OverBudget) overBudgetWithHistory++;
                }
                if (sample.OverBudget) overBudget++;
            }
        }
        return new(Summarize(loops), Summarize(history), overBudget, overBudgetWithHistory);
    }

    private static TimingSummary Summarize(List<double> values)
    {
        if (values.Count == 0) return default;
        values.Sort();
        return new(values.Count, values[(int)Math.Ceiling(values.Count * .95) - 1], values[^1]);
    }
}
