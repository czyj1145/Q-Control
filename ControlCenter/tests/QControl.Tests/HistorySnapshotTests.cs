using System.Text.Json;

namespace QControl.App;

// 测试程序集仅链接历史缓冲，不加载 WPF 或硬件。
public sealed partial class AppState
{
    private void Push(double t, double temp, int limit = 3)
    {
        _history.Add(new HistPoint(t, temp, null, 1.25, null, 1600, null, 27.5, null));
        if (_history.Count > limit) _history.RemoveRange(0, _history.Count - limit);
        _histVersion++;
    }

    [Fact]
    public void HistoryPacksAllMissingValueCombinationsWithoutLosingPrecision()
    {
        Assert.True(System.Runtime.CompilerServices.Unsafe.SizeOf<HistPoint>() <= 80);
        for (int mask = 0; mask < 256; mask++)
        {
            double? Value(int i) => (mask & (1 << i)) == 0 ? null : i * 1.234567890123;
            var point = new HistPoint(1, Value(0), Value(1), Value(2), Value(3),
                Value(4), Value(5), Value(6), Value(7));
            Assert.Equal(Enumerable.Range(0, 8).Select(Value), new[] {
                point.CpuT, point.GpuT, point.CpuP, point.GpuP,
                point.Fan, point.Fan2, point.CpuUsage, point.GpuUsage });
        }
    }

    [Fact]
    public void ChartChangesOnlySendsNewPointsAfterTrimming()
    {
        Assert.Empty(ChartChanges(-1).Added!);
        Push(1, 40);
        Push(1, 41);
        var first = ChartChanges(-1);
        Assert.Equal(2, first.Added!.Count);
        Assert.Equal(27.5, first.Added[0].CpuUsage);
        Assert.Null(first.Added[0].GpuUsage);
        Assert.Null(ChartChanges(first.Version).Added);
        Push(0, 42);
        Push(0, 43);
        var next = ChartChanges(first.Version);
        Assert.Equal(1, next.Keep);
        Assert.Equal(new long?[] { 42, 43 }, next.Added!.Select(p => p.CpuT));
        Push(2, 50, 1);
        var reset = ChartChanges(next.Version);
        Assert.Equal(0, reset.Keep);
        Assert.Equal(50, Assert.Single(reset.Added!).CpuT);
        Assert.Single(ChartChanges(99).Added!);
    }

    [Fact]
    public void ChartReusesOnlySurvivingPoints()
    {
        long version = -1;
        Push(2, 43);
        Push(2, 44.5);
        var first = ChartSnapshot(ref version, null);
        Assert.Same(first, ChartSnapshot(ref version, first));
        Push(1, 46);
        Push(0, 47);
        var next = ChartSnapshot(ref version, first);
        Assert.Same(first.Points![1], next.Points![0]);
        Assert.Equal(45, next.Points[0].CpuT);
        Assert.Null(next.Points[0].Fan2);
        Assert.Equal(47, next.Points[2].CpuT);
        Push(0, 51, 1);
        Assert.Equal(51, Assert.Single(ChartSnapshot(ref version, next).Points!).CpuT);
    }

    [Fact]
    public void HistoryPreservesFractionalValuesAndNullKeys()
    {
        var options = new JsonSerializerOptions();
        Assert.Equal("{\"points\":[]}", System.Text.Encoding.UTF8.GetString(HistoryBytes(options)));
        Push(1.23456, 41.5);
        Assert.Equal("""{"points":[{"t":1.235,"cpu_t":41.5,"gpu_t":null,"cpu_p":1.25,"gpu_p":null,"fan":1600,"fan2":null,"cpu_usage":27.5,"gpu_usage":null}]}""",
            System.Text.Encoding.UTF8.GetString(HistoryBytes(options)));
    }
}
