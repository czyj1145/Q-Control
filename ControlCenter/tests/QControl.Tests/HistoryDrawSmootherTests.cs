using QControl.Core.History;

namespace QControl.Tests;

/// <summary>
/// 历史曲线绘图平滑器：压住瞬时毛刺，但不许碰悬停/CSV 的原始读数。
///
/// 重点钉三件事：分桶边界按绝对时间（12-18 的乱跳修复不能被平滑带回）、
/// 缺数据的线仍逐点断开、EMA 只影响画布值。
/// </summary>
public sealed class HistoryDrawSmootherTests
{
    [Fact]
    public void ReuseKeepsGapsAndResetsPreviousFrame()
    {
        var buffer = new List<HistorySample>();
        var points = Enumerable.Range(0, 2400).Select(i => S(i / 2.0, fan2: null)).ToArray();
        Assert.Same(buffer, HistoryDrawSmoother.Smooth(points, 600, buffer));
        Assert.Equal(points.Length, buffer.Count);
        Assert.All(buffer, p => Assert.Null(p.Fan2));
        var capacity = buffer.Capacity;
        HistorySample[] next = [S(1, 80), S(2, 80), S(3, 80)];
        Assert.Equal(HistoryDrawSmoother.Smooth(next, 2), HistoryDrawSmoother.Smooth(next, 2, buffer));
        Assert.Equal(capacity, buffer.Capacity);
        Assert.Throws<ArgumentException>(() => HistoryDrawSmoother.Smooth(buffer, 2, buffer));
    }

    private static HistorySample S(double t, double cpuT = 50, double gpuT = 40,
                                   double cpuP = 10, double gpuP = 20,
                                   double? fan = 2000, double? fan2 = 1500)
        => new(t, cpuT, gpuT, cpuP, gpuP, fan, fan2);

    [Fact]
    public void 完整桶取均值_单拍尖峰不会画成针()
    {
        var src = new[]
        {
            S(0.0, 50, cpuP: 10),
            S(0.5, 70, cpuP: 60),   // 单拍尖峰
            S(1.0, 50, cpuP: 10),
            S(1.5, 50, cpuP: 10),
        };

        // maxDraw=1 强制选 2 秒桶：四拍落一桶，只画一个均值点。
        var result = HistoryDrawSmoother.Smooth(src, 1);

        var point = Assert.Single(result);
        Assert.Equal(1.5, point.T, 3);       // 横坐标仍钉在桶末的真实时间
        Assert.Equal(55, point.CpuT!.Value, 3);     // (50+70+50+50)/4，不是 70
        Assert.Equal(22.5, point.CpuP!.Value, 3);   // (10+60+10+10)/4
    }

    [Fact]
    public void 相邻桶之间做轻EMA_负载阶跃仍然看得见()
    {
        var src = new[]
        {
            S(0.0, 50), S(0.5, 50), S(1.0, 50), S(1.5, 50),
            S(2.0, 60), S(2.5, 60), S(3.0, 60), S(3.5, 60),
        };

        var result = HistoryDrawSmoother.Smooth(src, 2);

        Assert.Equal(2, result.Count);
        Assert.Equal(50, result[0].CpuT!.Value, 3);
        // 第一桶 50 → 第二桶 60，EMA 0.35：50 + 0.35*10 = 53.5。
        Assert.Equal(53.5, result[1].CpuT!.Value, 3);
        Assert.Equal(3.5, result[1].T, 3);
    }

    [Fact]
    public void 某条线缺数据时逐点画_断线不被平滑吃掉()
    {
        var src = new[]
        {
            S(0.0, 50), S(0.5, 50), S(1.0, 50), S(1.5, 50),
            S(2.0, 60, fan2: 1500), S(2.5, 60, fan2: null),
            S(3.0, 60, fan2: 1600), S(3.5, 60, fan2: 1600),
        };

        var result = HistoryDrawSmoother.Smooth(src, 2);

        // 第一桶完整 → 1 点；第二桶 fan2 有 null → 4 个原始点，保住断线。
        Assert.Equal(5, result.Count);
        Assert.All(result.Skip(1), p => Assert.Equal(53.5, p.CpuT!.Value, 3));
        Assert.Null(result[2].Fan2);                       // 原来 null 的那拍还是 null
        Assert.Equal(1500, result[1].Fan2);
        Assert.Equal(1600, result[3].Fan2);
    }

    [Fact]
    public void 缺数据线恢复后从新桶均值起算_不拖断线前的尾巴()
    {
        var src = new[]
        {
            S(0.0, 50, fan: 3000), S(0.5, 50, fan: 3000),
            S(1.0, 50, fan: 3000), S(1.5, 50, fan: 3000),
            S(2.0, 60, fan: null), S(2.5, 60, fan: 4000),  // 断了一拍，这一桶的 fan 均值被跳过
            S(3.0, 60, fan: 4000), S(3.5, 60, fan: 4000),
            S(4.0, 60, fan: 4000), S(4.5, 60, fan: 4000),
            S(5.0, 60, fan: 4000), S(5.5, 60, fan: 4000),
        };

        // span=5.5、avg=0.5、maxDraw=3 ⇒ 仍选 2 秒桶：完整桶 1 点，缺数据桶 4 点，完整桶 1 点。
        var result = HistoryDrawSmoother.Smooth(src, 3);

        Assert.Equal(6, result.Count);
        Assert.Equal(3000, result[0].Fan);        // 第一桶均值
        Assert.Null(result[1].Fan);               // 断线那拍原样保留
        Assert.Equal(4000, result[^1].Fan);       // 恢复后从 4000 重新起算，不是从 3000 慢慢爬
    }

    [Fact]
    public void 桶边界钉在绝对时间_窗口前移不改变已完成桶()
    {
        // 每桶内常数一致：0~2s 都是 50，2~4s 都是 60。窗口右移一拍后，
        // 已完成桶的均值仍应分别是 50 和 60（EMA 后的第二桶也仍是 53.5）。
        var a = new[]
        {
            S(0.0, 50), S(0.5, 50), S(1.0, 50), S(1.5, 50),
            S(2.0, 60), S(2.5, 60),
        };
        var b = new[]
        {
            S(0.5, 50), S(1.0, 50), S(1.5, 50),
            S(2.0, 60), S(2.5, 60), S(3.0, 60),
        };

        var ra = HistoryDrawSmoother.Smooth(a, 2);
        var rb = HistoryDrawSmoother.Smooth(b, 2);

        Assert.Equal(ra.Select(p => p.CpuT), rb.Select(p => p.CpuT));
    }

    [Fact]
    public void 占用率两路随桶带过去且保留断线()
    {
        HistorySample S2(double t, double? cpuUsage, double? gpuUsage, double? fan2 = 1500)
            => new(t, 50, 40, 10, 20, 2000, fan2, cpuUsage, gpuUsage);

        var src = new[]
        {
            S2(0.0, 10, 0), S2(0.5, 30, 0), S2(1.0, 10, 0), S2(1.5, 10, 0),
            S2(2.0, 20, 5), S2(2.5, 20, null, fan2: null), S2(3.0, 20, 5), S2(3.5, 20, 5),
        };

        var result = HistoryDrawSmoother.Smooth(src, 2);

        // 第一桶完整：占用率取桶均值；第二桶按原始点画，占用率逐点原样带过去、断线不补。
        Assert.Equal(5, result.Count);
        Assert.Equal(15, result[0].CpuUsage!.Value, 3);
        Assert.Equal(0, result[0].GpuUsage!.Value, 3);
        Assert.All(result.Skip(1), p => Assert.Equal(20, p.CpuUsage!.Value, 3));
        Assert.Equal(5, result[1].GpuUsage);
        Assert.Null(result[2].GpuUsage);
        Assert.Equal(5, result[3].GpuUsage);
        Assert.Equal(5, result[4].GpuUsage);
    }

    [Fact]
    public void 时间倒退或全相同_原样返回不造平滑()
    {
        var flat = new[] { S(10, 50), S(10, 70), S(10, 90) };
        Assert.Same(flat, HistoryDrawSmoother.Smooth(flat, 10));

        var back = new[] { S(10, 50), S(9, 70), S(8, 90) };
        Assert.Same(back, HistoryDrawSmoother.Smooth(back, 10));
    }
}
