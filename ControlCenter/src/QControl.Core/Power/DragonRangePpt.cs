namespace QControl.Core.Power;

/// <summary>High halves of the same three PM table words. Never use these as limits.</summary>
public readonly record struct DragonRangePowerValues(float? Stapm, float? Fast, float? Slow)
{
    public static DragonRangePowerValues Decode(ulong version, ReadOnlySpan<ulong> words)
    {
        if (version != DragonRangePpt.Version)
            throw new InvalidDataException("无法解析该功耗表的测量值。");
        return DecodeWords(words);
    }

    /// <summary>同一张表的高 32 位测量值；与限值同一套布局。</summary>
    public static DragonRangePowerValues DecodeWords(ReadOnlySpan<ulong> words)
    {
        if (words.Length < 3)
            throw new InvalidDataException("无法解析该功耗表的测量值。");
        static float? Watts(ulong word)
        {
            var value = BitConverter.UInt32BitsToSingle((uint)(word >> 32));
            return value is >= 0 and <= 300 ? value : null;
        }
        return new(Watts(words[0]), Watts(words[1]), Watts(words[2]));
    }
}

/// <summary>R16 Pro DP118 / 8745HX only. Each QWORD is a limit and a measured float in watts.</summary>
public readonly record struct DragonRangePpt(float Stapm, float Fast, float Slow)
{
    // fPPT(Fast) 与 SPL/sPPT 一样受同一套目标区间约束：Fast 允许到 120 W（固件游戏档 102 W），
    // 与 AmdCpuProfile / Dp118EcPptPlan / EC 写入口保持一致。
    public const int MinW = 15, MaxW = AmdCpuProfile.HardFpptMaxW;
    public const ulong Version = 0x540108;

    // The OEM game profile reports 55 / 102 / 65 W. Reading a firmware value
    // never grants permission to send that value back to the mailbox.
    private static bool Plausible(float watts) => watts is >= 1 and <= 300;
    public bool ValidBaseline => Plausible(Stapm) && Plausible(Fast) && Plausible(Slow)
                                 && Slow <= Fast + 0.001f;

    public static bool ValidRequest(int fast, int slow)
        => slow >= MinW && slow <= fast && fast <= MaxW;

    public static DragonRangePpt Decode(ulong version, ReadOnlySpan<ulong> words)
    {
        if (version != Version)
            throw new InvalidDataException($"不支持的功耗表或数据不完整（0x{version:X8}）。");
        return DecodeWords(words);
    }

    /// <summary>按同一张表的前三个 QWORD 解码；协议表按 code name / PM 表版本放行后调用。</summary>
    public static DragonRangePpt DecodeWords(ReadOnlySpan<ulong> words)
    {
        if (words.Length < 3)
            throw new InvalidDataException("功耗表数据不完整。");
        static float Limit(ulong pair)
        {
            var watts = BitConverter.UInt32BitsToSingle(unchecked((uint)pair));
            if (!Plausible(watts))
                throw new InvalidDataException("功耗表限值异常。");
            return watts;
        }
        return new(Limit(words[0]), Limit(words[1]), Limit(words[2]));
    }

    public bool SameLimits(DragonRangePpt other)
        => Math.Abs(Stapm - other.Stapm) < 0.01f && Math.Abs(Fast - other.Fast) < 0.01f
           && Math.Abs(Slow - other.Slow) < 0.01f;

    public bool Matches(int fast, int slow)
        => Math.Abs(Fast - fast) < 0.05f && Math.Abs(Slow - slow) < 0.05f;

    public bool Matches(int stapm, int slow, int fast)
        => Math.Abs(Stapm - stapm) < 0.05f && Math.Abs(Slow - slow) < 0.05f && Math.Abs(Fast - fast) < 0.05f;

    public string Describe() => $"Slow {Slow:0.##} W / Fast {Fast:0.##} W / STAPM {Stapm:0.##} W";

    public static (bool Ok, string Message) Evaluate(int fast, int slow, IReadOnlyList<DragonRangePpt> samples)
    {
        if (!ValidRequest(fast, slow) || samples.Count < 2 || samples.Any(x => !x.ValidBaseline))
            return (false, "请求或读回数据不完整。");
        var last = samples[^1];
        var detail = $"请求 Slow {slow} W / Fast {fast} W。末次读回 {last.Describe()}。";
        if (!last.Matches(fast, slow))
        {
            var reason = samples.Any(x => x.Matches(fast, slow))
                ? "曾读到目标值，随后限值发生变化。可能有其他控制源覆盖，来源未确定。"
                : "未观察到两项同时达到目标值，无法区分未生效和首次采样前已被覆盖。";
            return (false, detail + reason);
        }
        if (!samples[^2].Matches(fast, slow))
            return (false, detail + "仅末次匹配，尚未确认稳定。");
        if (samples.SkipWhile(x => !x.Matches(fast, slow)).Any(x => !x.Matches(fast, slow)))
            return (false, detail + "采样期间限值有回变，不能确认持续生效。");
        return (true, detail + "末两次读回匹配。实际限功耗效果需在负载下验证。");
    }
}
