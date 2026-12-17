namespace QControl.Core.Power;

/// <summary>One double-checked observation, never a transaction log or proof of the sender.</summary>
public readonly record struct DragonRangeMailbox(uint Message, uint Argument)
{
    public const uint MessageRegister = 0x3B10530, ResponseRegister = 0x3B1057C, ArgumentRegister = 0x3B109C4;

    public static DragonRangeMailbox Observe(Func<uint, uint> read)
        => Observe(read, MessageRegister, ResponseRegister, ArgumentRegister, "MP1");

    // PawnIO RyzenSMU 0.2.12, DragonRange k_addridx = 0. PM table transfers use message 3.
    public static DragonRangeMailbox ObservePsmu(Func<uint, uint> read)
        => Observe(read, 0x3B10524, 0x3B10570, 0x3B10A40, "PSMU");

    private static DragonRangeMailbox Observe(Func<uint, uint> read, uint cmd, uint rsp, uint arg, string name)
    {
        void RequireIdle()
        {
            uint response = read(rsp);
            if (response != 1) throw new IOException($"{name} busy or unexpected response 0x{response:X8}.");
        }
        RequireIdle();
        var message = read(cmd);
        var argument = read(arg);
        if (argument != read(arg) || message != read(cmd))
            throw new IOException($"{name} changed during observation.");
        RequireIdle();
        return new(message, argument);
    }
}
