namespace QControl.Hal.Sys;

/// <summary>一次 EC 往返的只读轨迹（成功与失败都记）。</summary>
public readonly record struct EcOp(long AtMs, string Label, string Result, int Ms)
{
    public string Text()
    {
        var stamp = DateTimeOffset.FromUnixTimeMilliseconds(AtMs).ToLocalTime()
            .ToString("yyyy-MM-dd HH:mm:ss.fff");
        var spent = Ms > 0 ? $" · {Ms} ms" : "";
        return $"{stamp} · {Label} · {Result}{spent}";
    }
}

/// <summary>
/// 进程内最近 256 条 EC 往返明细，供 ACPI 事件发生时截取 ±5 秒上下文。
///
/// <para>
/// 纯内存环形缓冲，不碰硬件、不发起任何 EC 请求。记录的都是本程序自己已经发出去的
/// 命令（结果或异常类型），用途是「ACPI 13/15 附近我们做过什么」的回放；
/// 时间相近不能证明事件由哪条命令引起。
/// </para>
/// </summary>
public static class EcOpTrace
{
    private const int Capacity = 256;
    private static readonly object Gate = new();
    private static readonly Queue<EcOp> Ops = new(Capacity);

    public static void Record(string label, string result, double milliseconds)
    {
        var op = new EcOp(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), label, result,
            (int)Math.Round(milliseconds));
        lock (Gate)
        {
            if (Ops.Count >= Capacity) Ops.Dequeue();
            Ops.Enqueue(op);
        }
    }

    /// <summary>取事件时刻前后 <paramref name="seconds"/> 秒内最近 <paramref name="max"/> 条操作。</summary>
    public static IReadOnlyList<EcOp> Around(DateTime utcEventTime, int seconds = 5, int max = 8)
    {
        var center = new DateTimeOffset(utcEventTime).ToUnixTimeMilliseconds();
        var from = center - seconds * 1000L;
        var to = center + seconds * 1000L;
        lock (Gate)
        {
            return Ops.Where(o => o.AtMs >= from && o.AtMs <= to)
                .TakeLast(max)
                .ToArray();
        }
    }
}
