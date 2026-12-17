namespace QControl.Core.Power;

/// <summary>Endpoints only. Equal observations do not rule out changes between samples.</summary>
public readonly record struct DragonRangeEnvironment(string? Mode, double? Apmd, Guid? Plan, bool? Ac,
                                                      bool FanAlert, double? RescueTime, double? ModeWriteTime = null)
{
    public bool? SameAs(DragonRangeEnvironment other)
    {
        // A successful re-application of the same APMD also notifies NPCF on DP118.
        if (ModeWriteTime != other.ModeWriteTime || FanAlert != other.FanAlert || RescueTime != other.RescueTime
            || Mode != null && other.Mode != null && Mode != other.Mode
            || Apmd.HasValue && other.Apmd.HasValue && Apmd != other.Apmd
            || Plan.HasValue && other.Plan.HasValue && Plan != other.Plan
            || Ac.HasValue && other.Ac.HasValue && Ac != other.Ac)
            return false;
        return this == other && Mode != null && Apmd.HasValue && Plan.HasValue && Ac.HasValue ? true : null;
    }

    public string Describe()
    {
        var mode = Mode switch { "office" => "办公", "game" => "游戏", "beast" => "狂暴", _ => "档位未知" };
        var plan = Plan?.ToString()[..8] ?? "未知";
        var supply = Ac switch { true => "插电", false => "电池", _ => "供电未知" };
        return $"{mode} · APMD {Apmd?.ToString("0") ?? "未知"} · 计划 {plan} · {supply}"
               + (FanAlert ? " · 风扇告警" : "");
    }
}

/// <summary>High halves of the same three PM table words. Never use these as limits.</summary>
public readonly record struct DragonRangePowerValues(float? Stapm, float? Fast, float? Slow)
{
    public static DragonRangePowerValues Decode(ulong version, ReadOnlySpan<ulong> words)
    {
        if (version != DragonRangePpt.Version || words.Length < 3)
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
    public const int MinW = 15, MaxW = 95;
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
        if (version != Version || words.Length < 3)
            throw new InvalidDataException($"不支持的功耗表或数据不完整（0x{version:X8}）。");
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

    public string Describe() => $"Slow {Slow:0.##} W / Fast {Fast:0.##} W / STAPM {Stapm:0.##} W";

    // Compare against this operation's actual baseline. Factory limits depend on mode and platform.
    public static string? DescribeReversion(DragonRangePpt before, int fast, int slow,
                                            IEnumerable<DragonRangePpt> samples)
    {
        if (!before.ValidBaseline || !ValidRequest(fast, slow) || before.Matches(fast, slow)) return null;
        var reached = false;
        foreach (var sample in samples)
        {
            if (!sample.ValidBaseline || Math.Abs(sample.Stapm - before.Stapm) >= 0.01f) return null;
            if (sample.Matches(fast, slow)) { reached = true; continue; }
            if (!reached) continue;
            if (sample.SameLimits(before)) return "已回到写入前的三项限值。";
            if (Math.Abs(sample.Slow - before.Slow) < 0.01f && Math.Abs(sample.Fast - fast) < 0.05f)
                return "Slow 已回到写入前的值，Fast 仍为目标值。";
            if (Math.Abs(sample.Fast - before.Fast) < 0.01f && Math.Abs(sample.Slow - slow) < 0.05f)
                return "Fast 已回到写入前的值，Slow 仍为目标值。";
            return null;
        }
        return null;
    }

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
