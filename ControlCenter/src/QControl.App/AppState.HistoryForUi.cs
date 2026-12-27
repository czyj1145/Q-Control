using QControl.App.Http.Contract;

namespace QControl.App;

public sealed partial class AppState
{
    internal HistoryDto HistoryForUi()
    {
        lock (_histLock)
        {
            var points = new List<HistoryPointsItemDto>(_history.Count);
            foreach (var p in _history) points.Add(p.ToChart());
            return new HistoryDto { Points = points };
        }
    }
}
