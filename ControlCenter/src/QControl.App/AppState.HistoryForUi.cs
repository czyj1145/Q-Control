using QControl.App.Http.Contract;

namespace QControl.App;

public sealed partial class AppState
{
    // 与图表降采样保持一致。HTTP 仍保留原始精度。
    private static long? ChartInteger(double? value) =>
        value is { } n ? (long)Math.Round(n, MidpointRounding.AwayFromZero) : null;

    internal HistoryDto HistoryForUi()
    {
        lock (_histLock)
        {
            var points = new List<HistoryPointsItemDto>(_history.Count);
            foreach (var p in _history)
            {
                points.Add(new()
                {
                    T = Math.Round(p.T, 3),
                    CpuT = ChartInteger(p.CpuT),
                    GpuT = ChartInteger(p.GpuT),
                    CpuP = p.CpuP,
                    GpuP = p.GpuP,
                    Fan = ChartInteger(p.Fan),
                    Fan2 = ChartInteger(p.Fan2),
                });
            }
            return new HistoryDto { Points = points };
        }
    }
}
