namespace QControl.Core.Ec;

/// <summary>ACPI RD_EC only. No command, address or bank is inferred from an EC chip name.</summary>
public sealed class EcRamReader(Func<byte> status, Action beginRead, Action<byte> sendAddress,
                                 Func<byte> receive, Func<long> milliseconds)
{
    private const byte Obf = 1, Ibf = 2, BurstOrEvent = 0x70;
    private const int TimeoutMs = 20;

    public byte ReadByte(byte address)
    {
        // A previous client's reply belongs to that client. Never drain the output port.
        // Bit 3 is CMD, not BURST. Bit 4 is BURST.
        var s = status();
        if ((s & (Obf | Ibf | BurstOrEvent)) != 0)
            throw new IOException($"EC 忙或有待处理事件（0x{s:X2}），未发送读命令（地址 0x{address:X2}）。");
        beginRead();
        Wait(false);
        sendAddress(address);
        Wait(true);
        return receive();

        void Wait(bool reply)
        {
            var start = milliseconds();
            while (true)
            {
                var current = status();
                if ((current & BurstOrEvent) != 0 || !reply && (current & Obf) != 0)
                    throw new IOException($"EC 事务异常（0x{current:X2}，地址 0x{address:X2}），停止读取。");
                if ((current & Ibf) == 0 && (!reply || (current & Obf) != 0)) return;
                var elapsed = milliseconds() - start;
                if (elapsed >= TimeoutMs)
                    throw new TimeoutException($"EC {(reply ? "返回数据" : "接收读命令")}超时"
                        + $"（地址 0x{address:X2}，状态 0x{current:X2}，阶段等待 {elapsed} ms）。");
                Thread.SpinWait(32);
            }
        }
    }

    // DP118 DSDT: ERAM byte fields. APMD must agree with the office profile at both ends.
    public (byte Apmd, byte Nspl, byte Nspt, byte Nfpt) ReadDp118Office()
    {
        var first = ReadByte(0x95);
        if (first != 2) throw new InvalidDataException($"首个 APMD 为 0x{first:X2}，未确认办公档。");
        var nspl = ReadByte(0x29);
        var nspt = ReadByte(0x2A);
        var nfpt = ReadByte(0x2B);
        if (ReadByte(0x95) != first) throw new InvalidDataException("APMD 首尾不一致，丢弃读数。");
        return (first, nspl, nspt, nfpt);
    }

    // The same five-point read is used by an explicit restore in the other APMD modes.
    // This reader only observes; callers decide which mode may be changed.
    public (byte Apmd, byte Nspl, byte Nspt, byte Nfpt) ReadDp118Power()
    {
        var first = ReadByte(0x95);
        var nspl = ReadByte(0x29);
        var nspt = ReadByte(0x2A);
        var nfpt = ReadByte(0x2B);
        if (ReadByte(0x95) != first) throw new InvalidDataException("APMD 首尾不一致，丢弃读数。");
        return (first, nspl, nspt, nfpt);
    }
}
