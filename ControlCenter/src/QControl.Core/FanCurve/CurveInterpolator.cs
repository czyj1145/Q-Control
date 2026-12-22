using QControl.Core.Model;

namespace QControl.Core.FanCurve;

/// <summary>曲线上的一个点。温度用 double，转速用 int（EC 只接受整数 duty）。</summary>
public readonly record struct CurvePoint(double T, int D);

/// <summary>
/// 风扇曲线的校验与插值 —— 纯函数，无状态。
///
/// 三件事：曲线归一化（排序去重加端点）、按温度插值、越界钳位。
/// 这段代码是散热安全的最后一道算术关卡，**一个字都不许"顺手优化"**：
/// 插值错了就是转速错了，转速错了就是过热或者噪音。
/// </summary>
public static class CurveInterpolator
{
    /// <summary>
    /// 曲线点温区的硬边界。超出即夹住 —— 不是拒绝，是夹住（与早先实现一致）。
    /// 曲线允许的温度范围比"读数是否可信"（1~115）窄，因为 20 以下/110 以上
    /// 没有调曲线的意义。
    /// </summary>
    public const double PointTempMin = 20;
    public const double PointTempMax = 110;

    /// <summary>
    /// 校验 + 规范化一条曲线：温度夹到 20~110、转速过 fan_duty 边界、按温度升序。
    /// </summary>
    /// <exception cref="ArgumentException">点不是 {t, d} 形状或数值非法。</exception>
    public static List<CurvePoint> Normalize(IEnumerable<CurvePoint>? points)
    {
        var outList = new List<CurvePoint>();
        if (points is null) return outList;

        foreach (var p in points)
        {
            if (double.IsNaN(p.T) || double.IsInfinity(p.T))
                throw new ArgumentException("曲线点必须是 {t, d} 对象");

            outList.Add(new CurvePoint(
                Math.Max(PointTempMin, Math.Min(PointTempMax, p.T)),
                // ⚠️ 这里用的是**全局 fan_duty 边界**（30~100），
                //    不是配置里的 min_duty/max_duty —— 两者不是一回事，别合并。
                Bounds.Clamp("fan_duty", p.D)));
        }

        outList.Sort((a, b) => a.T.CompareTo(b.T));
        return outList;
    }

    /// <summary>
    /// 线性插值求目标转速。
    ///
    /// 四个分支的顺序是有意义的，别重排：
    /// 空曲线 → 下限；温度在首点以下 → 首点转速；在末点以上 → 末点转速；
    /// 否则找到跨住 temp 的那一段做线性插值。
    /// </summary>
    public static int Interp(IReadOnlyList<CurvePoint>? curve, double temp, int minDuty, int maxDuty)
    {
        var pts = curve is null
            ? []
            : curve.OrderBy(p => p.T).ToList();

        if (pts.Count == 0 || !double.IsFinite(temp))
            return ClampDuty(minDuty, minDuty, maxDuty);

        if (temp <= pts[0].T)
            return ClampDuty(pts[0].D, minDuty, maxDuty);
        if (temp >= pts[^1].T)
            return ClampDuty(pts[^1].D, minDuty, maxDuty);

        for (var i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            if (a.T <= temp && temp <= b.T)
            {
                // 跨距为 0（两点同温）时按 1e-6 兜底，避免除零。
                // 与早先实现 `max(1e-6, b["t"] - a["t"])` 一致。
                var span = Math.Max(1e-6, b.T - a.T);
                var r = (temp - a.T) / span;
                return ClampDuty(a.D + (b.D - a.D) * r, minDuty, maxDuty);
            }
        }
        return ClampDuty(pts[^1].D, minDuty, maxDuty);
    }

    /// <summary>
    /// 单调三次 Hermite 插值求目标转速 —— 签名与边界语义和 <see cref="Interp"/> 完全一致，
    /// 但控制点之间的转速连续过渡，不会在控制点处留下转速变化率的折角。
    ///
    /// <para>
    /// 用在按温度实时算目标转速的路径上：曲线支持任意加点、温度间距不固定，线性插值
    /// 在控制点处导数是阶跃，风扇会在那一点"顿一下再变"。这里用单调切线让相邻段的斜率
    /// 接上，同时把值夹在相邻两点之间 —— 温度升转速绝不倒降，也不会冲出控制点区间。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 段长用两点的**实际温度跨度**，不是固定十度 —— 点是可增减、不等距的。
    /// </para>
    /// </summary>
    public static int InterpSmooth(IReadOnlyList<CurvePoint>? curve, double temp, int minDuty, int maxDuty)
    {
        var pts = curve is null
            ? []
            : curve.OrderBy(p => p.T).ToList();

        if (pts.Count == 0 || !double.IsFinite(temp))
            return ClampDuty(minDuty, minDuty, maxDuty);

        if (temp <= pts[0].T)
            return ClampDuty(pts[0].D, minDuty, maxDuty);
        if (temp >= pts[^1].T)
            return ClampDuty(pts[^1].D, minDuty, maxDuty);

        for (var i = 0; i + 1 < pts.Count; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            if (a.T <= temp && temp <= b.T)
            {
                var span = Math.Max(1e-6, b.T - a.T);
                var t = (temp - a.T) / span;
                var tangents = MonotoneTangents(pts);

                var t2 = t * t;
                var t3 = t2 * t;
                var value = (2 * t3 - 3 * t2 + 1) * a.D
                          + (t3 - 2 * t2 + t) * span * tangents[i]
                          + (-2 * t3 + 3 * t2) * b.D
                          + (t3 - t2) * span * tangents[i + 1];

                // 不过冲：夹在相邻两点之间。温度升转速不倒降，也不会冲出这段。
                value = Math.Clamp(value, Math.Min(a.D, b.D), Math.Max(a.D, b.D));
                return ClampDuty(value, minDuty, maxDuty);
            }
        }
        return ClampDuty(pts[^1].D, minDuty, maxDuty);
    }

    /// <summary>
    /// 单调三次插值的切线：同号段用调和平均接上斜率，异号（局部折返）或跨距为零时取零，
    /// 避免在控制点附近冲出区间。
    /// </summary>
    private static double[] MonotoneTangents(IReadOnlyList<CurvePoint> pts)
    {
        var count = pts.Count;
        var secants = new double[count - 1];
        for (var i = 0; i < secants.Length; i++)
        {
            var span = pts[i + 1].T - pts[i].T;
            secants[i] = span > 0 ? (pts[i + 1].D - pts[i].D) / span : 0;
        }

        var tangents = new double[count];
        tangents[0] = secants[0];
        tangents[count - 1] = secants[^1];
        for (var i = 1; i < count - 1; i++)
        {
            var before = secants[i - 1];
            var after = secants[i];
            tangents[i] = before * after > 0
                ? 2 * before * after / (before + after)
                : 0;
        }
        return tangents;
    }

    /// <summary>
    /// 按**配置的** min/max 钳制 duty（不是全局 30~100）。
    /// 舍入用银行家舍入（.NET 的 `MidpointRounding.ToEven`）。
    /// </summary>
    public static int ClampDuty(double value, int minDuty, int maxDuty)
        => Math.Max(minDuty, Math.Min(maxDuty, (int)Math.Round(value, MidpointRounding.ToEven)));
}
