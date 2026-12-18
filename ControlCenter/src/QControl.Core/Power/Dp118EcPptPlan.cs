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

    public static IReadOnlyList<Dp118EcPowerWrite> Plan(Dp118EcPowerBytes current, int spl, int sPPT, int fPPT)
    {
        if (!ValidPlanTarget(spl, sPPT, fPPT))
            throw new ArgumentOutOfRangeException(nameof(spl),
                $"目标 SPL/sPPT 必须为 0/{MinW}–{MaxW} W（0 仅作恢复哨兵），fPPT {MinW}–{MaxFpptW} W，且 sPPT ≤ fPPT。");
        if (current.Nspt > current.Nfpt)
            throw new InvalidDataException("当前 EC Slow/Fast 字节不是有效的 sPPT ≤ fPPT。");

        var writes = new List<Dp118EcPowerWrite>();
        void Add(Dp118EcPowerField field, int watts)
        {
            if (current[field] != watts) writes.Add(new(field, watts));
        }

        if (sPPT != current.Nspt && fPPT != current.Nfpt)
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
        else if (sPPT != current.Nspt) Add(Dp118EcPowerField.Nspt, sPPT);
        else if (fPPT != current.Nfpt) Add(Dp118EcPowerField.Nfpt, fPPT);

        Add(Dp118EcPowerField.Nspl, spl);
        return writes;
    }
}
