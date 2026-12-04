using QControl.Core.History;

namespace QControl.Tests;

public class SamplingTimingsTests
{
    [Fact]
    public void CapturesRollingTailAndCountsOnlyActualHistoryWrites()
    {
        var timing = new SamplingTimings(20);
        timing.Add(4000, 3000, 500);
        for (var i = 0; i < 18; i++) timing.Add(50, null, 500);
        timing.Add(600, null, 500);
        timing.Add(800, 620, 500);

        var report = timing.Read();
        Assert.Equal(new TimingSummary(20, 600, 800), report.Loop);
        Assert.Equal(new TimingSummary(1, 620, 620), report.History);
        Assert.Equal(2, report.OverBudget);
        Assert.Equal(1, report.OverBudgetWithHistory);
    }
}
