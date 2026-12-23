namespace QControl.App.Mem;

internal static class HeapPolicy
{
    private const long MiB = 1024 * 1024;

    // 给短命对象留出复用空间，避免每次第 0 代回收后立刻触发全堆压缩。
    internal static bool Compact(bool open, long slack, long elapsedMs) =>
        open ? slack > 16 * MiB && elapsedMs >= 120_000
             : slack > 6 * MiB && elapsedMs >= 30_000;

    internal static bool CollectYoung(bool open, long growth, long elapsedMs) =>
        !open && growth >= 2 * MiB && elapsedMs >= 20_000;
}
