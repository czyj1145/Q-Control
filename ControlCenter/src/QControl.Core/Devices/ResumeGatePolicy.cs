namespace QControl.Core.Devices;

/// <summary>
/// 「结束会话的请求过后，这个进程还该不该自己把闸门抬起来」的唯一判据 —— 纯逻辑，可单测。
///
/// <para>
/// 为什么要有兜底：`WM_QUERYENDSESSION` 一到我们就落闸门（EC 通信全停、采样线程收尾），
/// 可这次结束**不一定成** —— 休眠被取消、别的程序拦了、或者恢复时的电源广播丢了。
/// 那时进程还活着、闸门却落着：界面能开、所有功能失效，只有退出重开才能恢复
/// （2026-12-14 用户报的"长睡眠之后"形态）。
/// </para>
///
/// <para>
/// ⚠️ 等待窗口**不能短**（这里 5 分钟；最初写过 60 秒，那是个 bug）：
/// `QUERYENDSESSION` 只是**询问**阶段，我们同意之后 Windows 还要等别的进程，
/// 真到 `ENDSESSION` 可能很久 —— 用户现场本来就是"关机要长按电源 30 秒"。
/// 窗口短了就会把"正在关机"误判成"没结束"：抬闸门、重开采样线程，采样线程接着读 EC，
/// 把正在等的 ACPI 事务链又占住 ⇒ 关机更卡。兜底反而制造了它要避免的症状。
/// 睡眠 / 休眠不受影响：进程在计时里被冻结，醒来那一拍计时早已过期，会立刻触发。
/// </para>
///
/// <para>
/// ⚠️ 这一条是**判据**不是**动作**：抬闸门、重起循环仍由 `AppState.ResumeFromSleep` 做。
/// 抽出来是为了能被单测钉住 —— 它原来的形态埋在 `AppState` 里（要 EC / 硬件才能构造），
/// 阈值写错、条件写反，1672 条单测一条都不会红。
/// </para>
/// </summary>
public static class ResumeGatePolicy
{
    /// <summary>兜底等待窗口：结束请求之后要等这么久、进程还在，才认为"这次结束没成"。</summary>
    public const int WaitMs = 5 * 60_000;

    /// <summary>该不该抬闸门。</summary>
    /// <param name="shuttingDown">闸门现在落着（`_shuttingDown`）。</param>
    /// <param name="disposed">
    /// 已经走过退出收尾（EC / 传感器句柄都关了）。这时抬闸门只会起一堆手里拿着已关闭句柄的线程，
    /// 还会把用户点「退出」的意图作废。
    /// </param>
    /// <param name="elapsedMs">从落下闸门到现在过了多久（`TickCount64` 差值；负数按"还没到"处理）。</param>
    public static bool ShouldResume(bool shuttingDown, bool disposed, long elapsedMs)
        => shuttingDown && !disposed && elapsedMs >= WaitMs;
}
