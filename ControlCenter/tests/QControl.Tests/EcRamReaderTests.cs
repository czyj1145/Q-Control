using QControl.Core.Ec;

namespace QControl.Tests;

public class EcRamReaderTests
{
    [Theory]
    [InlineData(0, 0, 0)] // DP118 office log, 2026-12-16. All five replies must still be consumed.
    [InlineData(17, 65, 102)] // Distinct synthetic values catch swapped or ignored fields.
    public void OfficeUsesExactlyFiveReadsInCommandThenAddressOrder(byte nspl, byte nspt, byte nfpt)
    {
        var calls = new List<string>();
        // CMD alone is not a burst. Model a short IBF delay in both phases.
        var states = new Queue<byte>(Enumerable.Repeat(new byte[] { 8, 10, 8, 2, 1 }, 5).SelectMany(x => x));
        var values = new Queue<byte>([2, nspl, nspt, nfpt, 2]);
        var reader = new EcRamReader(states.Dequeue, () => calls.Add("RD"), a => calls.Add($"{a:X2}"),
            () => { calls.Add("IN"); return values.Dequeue(); }, () => 0);
        Assert.Equal(((byte)2, nspl, nspt, nfpt), reader.ReadDp118Office());
        Assert.Equal("RD 95 IN RD 29 IN RD 2A IN RD 2B IN RD 95 IN", string.Join(" ", calls));
        Assert.Empty(states);
        Assert.Empty(values);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    [InlineData(0x18)]
    [InlineData(0x12)]
    [InlineData(32)]
    [InlineData(64)]
    [InlineData(255)]
    public void BusyOrPendingDataOnEntryDoesNotTouchDataOrIssueCommands(byte status)
    {
        int operations = 0;
        var reader = new EcRamReader(() => status, () => operations++, _ => operations++,
            () => { operations++; return 0; }, () => 0);
        Assert.Throws<IOException>(() => reader.ReadDp118Office());
        Assert.Equal(0, operations);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TimeoutStopsWithoutRetryOrExtraCommand(bool beforeAddress)
    {
        int commands = 0, addresses = 0, time = 0;
        var reader = new EcRamReader(() => (byte)(commands > 0 && beforeAddress ? 2 : 0),
            () => commands++, _ => addresses++, () => throw new Exception(), () => time++);
        var error = Assert.Throws<TimeoutException>(() => reader.ReadDp118Office());
        Assert.Equal(1, commands);
        Assert.Equal(beforeAddress ? 0 : 1, addresses);
        Assert.Contains("地址 0x95", error.Message);
        Assert.Contains("状态 0x", error.Message);
    }

    [Theory]
    [InlineData(1, 2, 1)]
    [InlineData(2, 1, 5)]
    public void CannotReportMixedOrWrongProfile(byte first, byte last, int expectedReads)
    {
        int n = 0;
        var reader = new EcRamReader(() => (byte)(n++ % 3 == 2 ? 1 : 0), () => { }, _ => { },
            () => n == 3 ? first : last, () => 0);
        Assert.Throws<InvalidDataException>(() => reader.ReadDp118Office());
        Assert.Equal(expectedReads * 3, n);
    }

    [Fact]
    public void UnexpectedReplyBeforeAddressIsNotConsumed()
    {
        var states = new Queue<byte>([0, 1]);
        var reader = new EcRamReader(states.Dequeue, () => { }, _ => throw new Exception(),
            () => throw new Exception(), () => 0);
        Assert.Throws<IOException>(() => reader.ReadDp118Office());
    }

    [Fact]
    public void ReadyReplyAfterSchedulerDelayIsStillConsumed()
    {
        long now = 0;
        int receives = 0;
        var states = new Queue<byte>([0, 0, 1]);
        var reader = new EcRamReader(states.Dequeue, () => now += 25, _ => now += 25,
            () => { receives++; return 45; }, () => now);

        Assert.Equal((byte)45, reader.ReadByte(0x29));
        Assert.Equal(1, receives);
        Assert.Empty(states);
    }

    [Fact]
    public void ReplyHasItsOwnTimeoutBudget()
    {
        long now = 0;
        int polls = 0;
        byte Status()
        {
            polls++;
            if (polls == 1) return 0;
            now += 10;
            return polls switch { 2 => 2, 3 => 0, 4 => 0, _ => 1 };
        }
        var reader = new EcRamReader(Status, () => { }, _ => { }, () => 65, () => now);

        Assert.Equal((byte)65, reader.ReadByte(0x2A));
        Assert.Equal(5, polls);
    }

    [Fact]
    public void DelayedPollStillRejectsUnexpectedEvent()
    {
        long now = 0;
        var states = new Queue<byte>([0, 0x20]);
        var reader = new EcRamReader(states.Dequeue, () => now = 25,
            _ => throw new Exception("Address must not be sent"),
            () => throw new Exception("Reply must not be consumed"), () => now);

        Assert.Throws<IOException>(() => reader.ReadByte(0x29));
        Assert.Empty(states);
    }

    [Fact]
    public void AnyModeReadUsesTheSameFivePointsWithoutAssumingOffice()
    {
        var states = new Queue<byte>(Enumerable.Repeat(new byte[] { 8, 10, 8, 2, 1 }, 5).SelectMany(x => x));
        var values = new Queue<byte>([0, 0, 34, 34, 0]);
        var reader = new EcRamReader(states.Dequeue, () => { }, _ => { }, () => values.Dequeue(), () => 0);

        Assert.Equal(((byte)0, (byte)0, (byte)34, (byte)34), reader.ReadDp118Power());
        Assert.Empty(states);
        Assert.Empty(values);
    }
}
