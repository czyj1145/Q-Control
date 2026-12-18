namespace QControl.Core.Logs;

/// <summary>
/// 自动记录的温度触发判据：连续高于阈值 <see cref="HoldMs"/> 才算"到了阈值"。
///
/// 为什么需要（2026-12-18）：<c>ec.cpu_temp</c> 给界面/日志用的是 CPU 内部 DTS
/// （PawnIO 读 MSR 0x1B1，每 0.5 秒现读），轻载下会偶发单拍跳到 90 ℃以上，
/// 前后一秒只有 60~70 ℃。旧逻辑"一拍 ≥ 阈值就开录"于是整天产出
/// `capture-*.log`：段头写「自动：CPU 91°C ≥ 90°C」，里面 20 秒全是 58~68 ℃（TjMax 100℃ 的机器）。
/// 这里要求连续多拍都在阈值上方才放行，单拍毛刺不再触发；真烤机（持续 95 ℃+）
/// 最多晚 2 秒开录，仍会录到整段高温。
/// </summary>
public static class AutoCaptureGate
{
    /// <summary>连续高于阈值的最短时长（毫秒）。AutoCheck 约 1 秒一拍 ⇒ 要 3 拍都热。</summary>
    public const int HoldMs = 2_000;

    /// <summary>
    /// 推进"连续高于阈值"计时。
    /// </summary>
    /// <param name="hotSinceMs">上一拍记下的起点；null = 上一拍不热（计时未开始）。</param>
    /// <param name="hot">这一拍是否 ≥ 阈值。</param>
    /// <param name="nowMs">这一拍的时刻（单调时钟毫秒）。</param>
    /// <param name="nextSinceMs">给下一拍传回的起点；不热时为 null。</param>
    /// <returns>true = 已连续达到 <see cref="HoldMs"/>，可以开录。</returns>
    public static bool Feed(long? hotSinceMs, bool hot, long nowMs, out long? nextSinceMs)
    {
        if (!hot)
        {
            nextSinceMs = null;
            return false;
        }

        // 时间倒退（调用方传错时钟 / 起点损坏）按重新起算，不能当成"早就在热"。
        if (hotSinceMs is null || nowMs < hotSinceMs.Value)
        {
            nextSinceMs = nowMs;
            return false;
        }

        nextSinceMs = hotSinceMs;
        return nowMs - hotSinceMs.Value >= HoldMs;
    }
}
