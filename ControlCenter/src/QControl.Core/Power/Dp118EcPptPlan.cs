namespace QControl.Core.Power;

/// <summary>DP118 DSDT ERAM byte fields. Values are whole watts (0 is only an observed NSPL sentinel).</summary>
public enum Dp118EcPowerField : byte { Nspl = 0x29, Nspt = 0x2A, Nfpt = 0x2B }

public readonly record struct Dp118EcPowerBytes(byte Nspl, byte Nspt, byte Nfpt)
{
    public int Spl => Nspl;
    public int Sppt => Nspt;
    public int Fppt => Nfpt;

    public int this[Dp118EcPowerField field] => field switch
    {
        Dp118EcPowerField.Nspl => Nspl, Dp118EcPowerField.Nspt => Nspt, Dp118EcPowerField.Nfpt => Nfpt,
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };
}

public readonly record struct Dp118EcPowerWrite(Dp118EcPowerField Field, int Watts);

/// <summary>
/// Orders host writes so the intermediate EC byte pair never has Slow &gt; Fast.
/// The EC applies a field shortly after WR_EC; callers must wait for SMU readback
/// between commands. This type only plans and never touches hardware.
/// </summary>
public static class Dp118EcPptPlan
{
    public const int MinW = 15, MaxW = 95;

    // fPPT may legitimately exceed sPPT/SPL: the OEM game profile reports fPPT 102 W.
    // The UI, AmdCpuProfile.Valid and the EC writer (EcRamPort.WriteDp118PptByte) all
    // accept fPPT up to HardFpptMaxW; the plan validator must use the same bound, otherwise
    // a 96-120 W fPPT passes validation but throws here and can never be written.
    public const int MaxFpptW = AmdCpuProfile.HardFpptMaxW;

    public static bool ValidRequest(int spl, int sPPT, int fPPT)
        => spl is >= MinW and <= MaxW && sPPT is >= MinW and <= MaxW && fPPT is >= MinW and <= MaxFpptW
           && sPPT <= fPPT;

    // Zero is accepted only as the original NSPL sentinel during restoration, never for a new request.
    public static bool ValidPlanTarget(int spl, int sPPT, int fPPT)
        => (spl == 0 || spl is >= MinW and <= MaxW) && sPPT is >= MinW and <= MaxW
           && fPPT is >= MinW and <= MaxFpptW && sPPT <= fPPT;

    public static bool Matches(Dp118EcPowerBytes value, int spl, int sPPT, int fPPT)
        => value.Nspl == spl && value.Nspt == sPPT && value.Nfpt == fPPT;

    /// <summary>
    /// Orders host writes so the intermediate EC byte pair never has Slow &gt; Fast.
    /// <paramref name="current"/> must hold the effective values (EC 0 substituted with the
    /// firmware default read back from SMU) for ordering safety; <paramref name="rawCurrent"/>
    /// is the actual EC byte triple. When raw bytes are supplied, fields whose EC byte is 0
    /// (no override) are written even if the target equals the effective firmware value, so
    /// an explicit apply pins the config instead of leaving it following firmware per mode.
    /// </summary>
    public static IReadOnlyList<Dp118EcPowerWrite> Plan(
        Dp118EcPowerBytes current, int spl, int sPPT, int fPPT,
        Dp118EcPowerBytes? rawCurrent = null)
    {
        if (!ValidPlanTarget(spl, sPPT, fPPT))
            throw new ArgumentOutOfRangeException(nameof(spl),
                $"目标 SPL/sPPT 必须为 0/{MinW}–{MaxW} W（0 仅作恢复哨兵），fPPT {MinW}–{MaxFpptW} W，且 sPPT ≤ fPPT。");
        if (current.Nspt > current.Nfpt)
            throw new InvalidDataException("当前 EC Slow/Fast 字节不是有效的 sPPT ≤ fPPT。");

        var raw = rawCurrent ?? current;
        // 目标与原始 EC 字节比对决定要不要写：EC 0 = 跟随固件，并不等于「已经固定成目标值」。
        // 顺序安全仍用 current（firmware 默认已代入）判断，避免把 0 当成生效的 0 W。
        var setSppt = raw.Nspt != sPPT;
        var setFppt = raw.Nfpt != fPPT;

        var writes = new List<Dp118EcPowerWrite>();
        void Add(Dp118EcPowerField field, int watts)
        {
            if (raw[field] != watts) writes.Add(new(field, watts));
        }

        if (setSppt && setFppt)
        {
            if (sPPT > current.Nfpt)
            {
                Add(Dp118EcPowerField.Nfpt, fPPT); // raise Fast first
                Add(Dp118EcPowerField.Nspt, sPPT);
            }
            else
            {
                Add(Dp118EcPowerField.Nspt, sPPT); // lower Slow first
                Add(Dp118EcPowerField.Nfpt, fPPT);
            }
        }
        else if (setSppt) Add(Dp118EcPowerField.Nspt, sPPT);
        else if (setFppt) Add(Dp118EcPowerField.Nfpt, fPPT);

        Add(Dp118EcPowerField.Nspl, spl);
        return writes;
    }

    /// <summary>
    /// Orders EC override release writes (0 = hand the field back to firmware defaults).
    /// Firmware defaults depend on the performance mode and may sit below the current
    /// override (office defaults measured 45/45 W), so clearing Fast while an overridden Slow
    /// is higher would create an invalid Slow &gt; Fast intermediate pair. When both fields are
    /// overridden, lower Slow to <see cref="MinW"/> first, then clear Fast, then Slow, then SPL.
    /// </summary>
    public static IReadOnlyList<Dp118EcPowerWrite> PlanRelease(Dp118EcPowerBytes current)
    {
        var writes = new List<Dp118EcPowerWrite>();
        var slowOverridden = current.Nspt != 0;
        var fastOverridden = current.Nfpt != 0;
        if (slowOverridden && fastOverridden && current.Nspt != MinW)
            writes.Add(new(Dp118EcPowerField.Nspt, MinW));
        if (fastOverridden) writes.Add(new(Dp118EcPowerField.Nfpt, 0));
        if (slowOverridden) writes.Add(new(Dp118EcPowerField.Nspt, 0));
        if (current.Nspl != 0) writes.Add(new(Dp118EcPowerField.Nspl, 0));
        return writes;
    }
}
