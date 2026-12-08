using QControl.Core.Concurrency;

namespace QControl.App.Mem;

/// <summary>
/// 全进程唯一的「重维护」占位门：<see cref="MemTrim"/> 与 <see cref="GcWatchdog"/> 共用。
///
/// 为什么必须是**同一个实例**（2026-12-08 修）：两边原来各写了一份
/// `private static readonly SingleFlightGate Maintenance = new()`，注释写的是"共用"，
/// 实际却是两个门。`Due` / `IdleDue` 只互查对方的 `Busy` 标志，从"查到没在跑"到
/// "自己抢到门"之间有一个窗口 —— 两发 Aggressive 全堆回收可以同时进来，
/// 结果是一次多余的 STW 叠加（用户感知就是"偶尔卡一下"）。
///
/// 现在两边都只认这一个门：谁先抢到谁跑，另一发直接返回 (-1,-1)，不再叠加。
/// </summary>
internal static class MaintenanceGate
{
    public static readonly SingleFlightGate Shared = new();
}
