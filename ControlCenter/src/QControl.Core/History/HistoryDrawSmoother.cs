namespace QControl.Core.History;

/// <summary>
/// 历史曲线**绘图专用**的轻平滑：按绝对时间分桶取均值，再对桶均值做一次指数平滑。
///
/// ⚠️ 只用于画布上的线。悬停提示、`/api/history`、导出 CSV 仍走原始采样 ——
///    平滑后的值是为了好看，不是新的读数；用户点开某一点看到的必须是真值。
///
/// 为什么需要（2026-12-19 用户报「全是参差不齐的」）：
///    CPU 温度走 DTS（500 ms 级）、功耗走 MSR/EC，0.5 秒一拍的原始值本来就有毛刺；
///    1200 秒窗下此前每 2 秒桶只画「桶里最后一个点」，单拍尖峰会被完整画成一根针。
///    实测原始相邻差 CPU 温度 p95 6℃ / 最大 17℃、CPU 功耗 p95 19.6 W / 最大 57.7 W。
///    桶内取均值再轻平滑后，同样数据 p95 降到约 1.3℃ / 5.6 W，趋势仍在、针尖没了。
///
/// 三条不能破的规矩：
///   · 桶边界钉在绝对时间（floor(T/桶宽)），不随缓冲裁剪漂移 —— 继承 12-18 的乱跳修复；
///   · 某条线在桶内有 null（独显直连没 GPU 温度、EC 暂时读不到转速）⇒ 那一段按原始点逐点画，
///     断线语义必须保住；其他完整的线仍然可以画平滑值，不能因为一路缺数据就把整张图打回毛刺；
///   · 时间倒退 / 时间戳全相同时原样返回，不试图在坏时间轴上造平滑。
///
/// 为什么放 Core：分桶、缺值、EMA 都是可单测的纯逻辑；测试工程只引用 Core（App 是 WPF，
/// 测试引不了），放 App 就等于这段逻辑没人钉得住。
/// </summary>
public static class HistoryDrawSmoother
{
    /// <summary>EMA 系数。0.35 = 约 2~3 桶的视觉滞后，既压住单拍尖峰又不至于把负载阶跃抹平。</summary>
    public const double Alpha = 0.35;

    // 与 HistoryChart 原来的抽样档位一致：钉死档位，桶边界才不随窗口长度漂移。
    private static readonly double[] BucketSteps = [0.5, 1, 2, 3, 5, 10, 15, 30, 60, 120];

    /// <summary>
    /// 返回绘图用的一串点。<paramref name="maxDraw"/> 是画布横向最多画几个点（由像素宽度算），
    /// 用来决定桶宽；返回值可能与输入等长（缺数据段），也可能更短（完整段一桶一点）。
    /// </summary>
    public static IReadOnlyList<HistorySample> Smooth(IReadOnlyList<HistorySample> source, int maxDraw)
        => Smooth(source, maxDraw, new List<HistorySample>());

    /// <summary>复用图表自己的输出缓冲。退化时间轴直接返回输入，调用方应使用返回值。</summary>
    public static IReadOnlyList<HistorySample> Smooth(IReadOnlyList<HistorySample> source, int maxDraw,
                                                       List<HistorySample> result)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(result);
        if (ReferenceEquals(source, result)) throw new ArgumentException("输入与绘图缓冲不能相同", nameof(result));
        result.Clear();
        var n = source.Count;
        if (n <= 2) return source;

        var t0 = source[0].T;
        var span = source[^1].T - t0;
        if (!double.IsFinite(span) || span <= 0) return source;

        var cap = Math.Max(1, maxDraw);
        var avg = span / (n - 1);
        var bucket = BucketSteps[^1];
        foreach (var b in BucketSteps)
        {
            if (b < avg || span / b > cap) continue;
            bucket = b;
            break;
        }

        result.EnsureCapacity(Math.Min(n, cap));
        // 只对画布上的六条线做 EMA；两路占用率只是随桶带过去，不参与断线判定
        // （旧档没有占用率，不能因为它全 null 就把整张图打回逐点画）。
        Span<double?> prev = stackalloc double?[6];
        prev.Clear();
        var start = 0;
        for (var i = 1; i <= n; i++)
        {
            // 桶边界按绝对时间：缓冲每次丢最老点也不会让后面所有桶整体挪一格。
            if (i < n && (long)Math.Floor(source[i].T / bucket) == (long)Math.Floor(source[start].T / bucket))
                continue;
            AddBucket(result, source, start, i, prev);
            start = i;
        }
        return result;
    }

    /// <summary>
    /// 一桶：完整的线画 EMA 后的桶均值；有 null 的线按原始点逐点画（保住断线）。
    /// 桶内某线不完整时，完整的线在这些原始点上重复同一个平滑值 —— 横向坐标仍按真实时间，
    /// 不会把缺数据那一段错当成连续；只是那一小段上看不出完整线的细节，代价可以接受。
    /// </summary>
    private static void AddBucket(List<HistorySample> dst, IReadOnlyList<HistorySample> src,
                                  int start, int end, Span<double?> prev)
    {
        if (end <= start) return;
        var count = end - start;
        // 每条线独立演进，更新后的 prev 同时就是本桶均值，null 表示该线有断点。
        var means = prev;
        var complete = true;

        for (var s = 0; s < 6; s++)
        {
            var sum = 0.0;
            var ok = true;
            for (var i = start; i < end; i++)
            {
                var v = Value(src[i], s);
                if (v is null) { ok = false; break; }
                sum += v.Value;
            }
            if (!ok)
            {
                // 断过之后再接上，从新桶的均值重新起算，别拿断线前的值继续拖尾。
                prev[s] = null;
                complete = false;
                continue;
            }

            var mean = sum / count;
            means[s] = prev[s] is { } p ? p + Alpha * (mean - p) : mean;
        }

        if (complete)
        {
            var usage = UsageMean(src, start, end);
            dst.Add(new HistorySample(src[end - 1].T,
                means[0], means[1], means[2], means[3], means[4], means[5],
                usage.Cpu, usage.Gpu));
            return;
        }

        for (var i = start; i < end; i++)
        {
            var row = src[i];
            dst.Add(new HistorySample(row.T,
                means[0] ?? row.CpuT, means[1] ?? row.GpuT,
                means[2] ?? row.CpuP, means[3] ?? row.GpuP,
                means[4] ?? row.Fan, means[5] ?? row.Fan2,
                row.CpuUsage, row.GpuUsage));
        }
    }

    // 占用率不带进 EMA、不参与断线判定，但必须随桶带过去，别把调用方拿到的点悄悄清成 null。
    private static (double? Cpu, double? Gpu) UsageMean(IReadOnlyList<HistorySample> src, int start, int end)
    {
        double cpu = 0, gpu = 0;
        var cpuCount = 0;
        var gpuCount = 0;
        for (var i = start; i < end; i++)
        {
            if (src[i].CpuUsage is { } c) { cpu += c; cpuCount++; }
            if (src[i].GpuUsage is { } g) { gpu += g; gpuCount++; }
        }
        return (cpuCount > 0 ? cpu / cpuCount : null, gpuCount > 0 ? gpu / gpuCount : null);
    }

    // 顺序与 HistorySample 构造参数一致：CpuT / GpuT / CpuP / GpuP / Fan / Fan2。
    // 与 HistoryChart 的 SeriesList 顺序不同（那边按图例），别把下标串过去。
    private static double? Value(HistorySample s, int i) => i switch
    {
        0 => s.CpuT,
        1 => s.GpuT,
        2 => s.CpuP,
        3 => s.GpuP,
        4 => s.Fan,
        5 => s.Fan2,
        _ => null,
    };
}
