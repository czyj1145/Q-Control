namespace QControl.Core.Power;

/// <summary>Only the two documented Dragon Range PPT setters. No STAPM, thermal or current writes.</summary>
public enum PptWindow { Slow, Fast }

public readonly record struct PptCommand(PptWindow Window, int Watts)
{
    public uint Milliwatts => (Window is PptWindow.Slow or PptWindow.Fast
                               && Watts is >= DragonRangePpt.MinW and <= DragonRangePpt.MaxW)
        ? checked((uint)Watts * 1000u)
        : throw new InvalidDataException("只允许写入 15–95 W 的 Slow 或 Fast。");

    // Never allow even an intermediate pair to have a slow limit above the fast limit.
    // Skip unchanged limits, especially when an OEM has already reduced one of them.
    public static PptCommand[] Plan(DragonRangePpt from, int fast, int slow)
    {
        if (!DragonRangePpt.ValidRequest(fast, slow))
            throw new ArgumentOutOfRangeException(nameof(slow), "需满足 15 W ≤ Slow ≤ Fast ≤ 95 W。");
        if (!from.ValidBaseline)
            throw new InvalidDataException("SMU 当前功耗限值异常，已停止。");

        var longTerm = new PptCommand(PptWindow.Slow, slow);
        var burst = new PptCommand(PptWindow.Fast, fast);
        bool changeSlow = Math.Abs(from.Slow - slow) >= 0.001f;
        bool changeFast = Math.Abs(from.Fast - fast) >= 0.001f;
        if (!changeSlow) return changeFast ? [burst] : [];
        if (!changeFast) return [longTerm];
        return slow > from.Fast ? [burst, longTerm] : [longTerm, burst];
    }

    public static void Apply(DragonRangePpt from, int fast, int slow, Action<PptCommand> send)
    {
        var plan = Plan(from, fast, slow);
        for (int i = 0; i < plan.Length; ++i)
        {
            try { send(plan[i]); }
            catch (Exception error)
            {
                var status = i > 0 ? $"{plan[0].Window} 命令已接受，可能仅写入一项。" : "已停止后续设置。";
                throw new IOException($"{plan[i].Window} 未确认。{status}{error.Message}", error);
            }
        }
    }
}
