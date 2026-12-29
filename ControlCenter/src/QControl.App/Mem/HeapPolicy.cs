namespace QControl.App.Mem;

internal static class HeapPolicy
{
    private const long MiB = 1024 * 1024;

    // 给短命对象留出复用空间，避免每次第 0 代回收后立刻触发全堆压缩。
    internal static bool Compact(bool open, long slack, long elapsedMs, long committed = 0, long baseline = 0) =>
        (slack > 6 * MiB && elapsedMs >= (open ? 120_000 : 30_000)) ||
        // 长寿命代中尚未清理的对象不计入空闲段。以回收后实际提交量为下限，避免反复压缩活对象。
        (elapsedMs >= 120_000 && committed >= Math.Max(12 * MiB, baseline + 6 * MiB));

    internal static bool CollectYoung(bool open, long growth, long elapsedMs) =>
        !open && growth >= 2 * MiB && elapsedMs >= 20_000;
}
