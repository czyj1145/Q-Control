namespace QControl.Core.Power;

/// <summary>One bounded game-profile trial. Never copy a measured limit into a setter.</summary>
public sealed class DragonRangeGameTrial
{
    public static readonly DragonRangePpt Factory = new(55, 102, 65);
    public static readonly DragonRangePpt Target = new(55, 75, 55);
    public const int MaxPairs = 50;
    public const int DurationMs = 45_000;
    private readonly long _priorElapsed;
    public int Attempts { get; private set; }

    public DragonRangeGameTrial(int priorAttempts = 0, long priorElapsedMs = 0)
    {
        if (priorAttempts is < 0 or > MaxPairs || priorElapsedMs is < 0 or >= DurationMs)
            throw new ArgumentOutOfRangeException(nameof(priorAttempts));
        Attempts = priorAttempts;
        _priorElapsed = priorElapsedMs;
    }

    public bool NeedsWrite(DragonRangePpt live, long elapsedMs)
    {
        if (_priorElapsed + elapsedMs < 0 || _priorElapsed + elapsedMs >= DurationMs)
            throw new TimeoutException("限时验证已到期。");
        if (Target.SameLimits(live)) return false;
        if (!Factory.SameLimits(live))
            throw new InvalidDataException($"检测到其他平台限值，停止验证。{live.Describe()}");
        return true;
    }

    public void Apply(DragonRangePpt live, Func<long> elapsedMs, Action<PptCommand> send)
    {
        if (!NeedsWrite(live, elapsedMs())) return;
        if (Attempts >= MaxPairs) throw new InvalidOperationException("已达到验证写入次数上限。");
        Attempts++;
        PptCommand.Apply(live, fast: 75, slow: 55, command =>
        {
            if (_priorElapsed + elapsedMs() >= DurationMs) throw new TimeoutException("限时验证已到期。");
            send(command);
        });
    }
}
