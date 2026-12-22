using QControl.Core.FanCurve;

namespace QControl.Tests;

/// <summary>
/// 实时控制路径用的单调平滑插值。
///
/// 曲线支持任意加点、温度间距不固定，线性插值在控制点处转速变化率会突变。这里钉住
/// 平滑插值的两条安全底线：温度升转速不倒降、结果不冲出相邻两点 —— 这两条错了就是
/// 过热或者噪音，比"顺不顺滑"重要得多。
/// </summary>
public sealed class FanCurveSmoothTests
{
    private static readonly CurvePoint[] Curve =
    [
        new(30, 30), new(45, 55), new(62, 78), new(85, 95), new(100, 100),
    ];

    [Fact]
    public void 空曲线_返回下限()
    {
        Assert.Equal(30, CurveInterpolator.InterpSmooth(null, 70, 30, 100));
        Assert.Equal(30, CurveInterpolator.InterpSmooth([], 70, 30, 100));
        Assert.Equal(35, CurveInterpolator.InterpSmooth([], 70, 35, 90));
    }

    [Fact]
    public void 低于首点_返回首点转速()
    {
        Assert.Equal(30, CurveInterpolator.InterpSmooth(Curve, 10, 30, 100));
    }

    [Fact]
    public void 高于末点_返回末点转速()
    {
        Assert.Equal(100, CurveInterpolator.InterpSmooth(Curve, 115, 30, 100));
    }

    [Fact]
    public void 结果钳在配置的minmax内()
    {
        Assert.Equal(40, CurveInterpolator.InterpSmooth(Curve, 62, 40, 40));
    }

    [Fact]
    public void 控制点处取到该点转速()
    {
        foreach (var point in Curve)
            Assert.Equal(point.D, CurveInterpolator.InterpSmooth(Curve, point.T, 30, 100));
    }

    [Fact]
    public void 全温区单调不倒降()
    {
        var previous = int.MinValue;
        for (double temp = 20; temp <= 110; temp += 0.5)
        {
            var duty = CurveInterpolator.InterpSmooth(Curve, temp, 30, 100);
            Assert.True(duty >= previous, $"{temp}°C 处转速 {duty} 低于上一拍 {previous}");
            previous = duty;
        }
    }

    [Fact]
    public void 每段结果不冲出相邻两点()
    {
        for (double temp = 30; temp <= 100; temp += 0.5)
        {
            var duty = CurveInterpolator.InterpSmooth(Curve, temp, 30, 100);
            var (lo, hi) = Bracket(Curve, temp);
            Assert.True(duty >= lo && duty <= hi, $"{temp}°C 处转速 {duty} 冲出 [{lo},{hi}]");
        }
    }

    [Fact]
    public void 不等距点_仍单调不过冲()
    {
        // 加点插在最大跨度中间，实际曲线就是这种疏密不均的形状。
        CurvePoint[] uneven = [new(30, 30), new(34, 32), new(70, 80), new(72, 82), new(100, 100)];
        var previous = int.MinValue;
        for (double temp = 20; temp <= 110; temp += 0.5)
        {
            var duty = CurveInterpolator.InterpSmooth(uneven, temp, 30, 100);
            Assert.True(duty >= previous, $"{temp}°C 处转速倒降");
            var (lo, hi) = Bracket(uneven, temp);
            Assert.True(duty >= lo && duty <= hi, $"{temp}°C 处转速冲出 [{lo},{hi}]");
            previous = duty;
        }
    }

    [Fact]
    public void 两点曲线_可正常插值()
    {
        CurvePoint[] two = [new(40, 40), new(80, 90)];
        Assert.Equal(40, CurveInterpolator.InterpSmooth(two, 20, 30, 100));
        Assert.Equal(90, CurveInterpolator.InterpSmooth(two, 100, 30, 100));
        Assert.Equal(65, CurveInterpolator.InterpSmooth(two, 60, 30, 100));
    }

    [Fact]
    public void 同温点不崩()
    {
        // Normalize 只排序不去重，导入的档案可能带同温点；跨距为零要有兜底。
        CurvePoint[] same = [new(30, 30), new(60, 60), new(60, 70), new(100, 100)];
        var duty = CurveInterpolator.InterpSmooth(same, 60, 30, 100);
        Assert.True(duty is >= 30 and <= 100);
    }

    [Fact]
    public void 温度不是有限数时回下限而不是末点满速()
    {
        // NaN / 无穷与所有比较都为 false，旧实现会落到循环外的"末点转速"，
        // 把无效温度当成 100 ℃ 直接拉满风扇。
        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity })
        {
            Assert.Equal(30, CurveInterpolator.Interp(Curve, bad, 30, 100));
            Assert.Equal(30, CurveInterpolator.InterpSmooth(Curve, bad, 30, 100));
        }
    }

    private static (int Lo, int Hi) Bracket(IReadOnlyList<CurvePoint> pts, double temp)
    {
        var sorted = pts.OrderBy(p => p.T).ToList();
        if (temp <= sorted[0].T) return (sorted[0].D, sorted[0].D);
        if (temp >= sorted[^1].T) return (sorted[^1].D, sorted[^1].D);
        for (var i = 0; i + 1 < sorted.Count; i++)
        {
            if (sorted[i].T <= temp && temp <= sorted[i + 1].T)
                return (Math.Min(sorted[i].D, sorted[i + 1].D), Math.Max(sorted[i].D, sorted[i + 1].D));
        }
        return (sorted[^1].D, sorted[^1].D);
    }
}
