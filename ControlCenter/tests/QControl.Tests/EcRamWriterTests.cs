using QControl.Core.Ec;

namespace QControl.Tests;

public class EcRamWriterTests
{
    [Fact]
    public void WritesCommandThenAddressThenValueAndWaitsForEachInputBuffer()
    {
        var calls = new List<string>();
        // Entry is idle. IBF is briefly set after the command, address and value writes.
        var states = new Queue<byte>([0, 2, 0, 2, 0, 2, 0]);
        var writer = new EcRamWriter(states.Dequeue, () => calls.Add("WR"), value => calls.Add($"{value:X2}"), () => 0);

        writer.WriteByte(0x2A, 0x1E);

        Assert.Equal("WR 2A 1E", string.Join(" ", calls));
        Assert.Empty(states);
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
    public void BusyOrPendingDataOnEntryDoesNotIssueWrite(byte status)
    {
        int operations = 0;
        var writer = new EcRamWriter(() => status, () => operations++, _ => operations++, () => 0);

        Assert.Throws<IOException>(() => writer.WriteByte(0x2A, 0x1E));

        Assert.Equal(0, operations);
    }

    [Fact]
    public void ReadyInputAfterSchedulerDelayDoesNotAbortTheWrite()
    {
        long now = 0;
        var sent = new List<byte>();
        var writer = new EcRamWriter(() => 0, () => now += 25,
            value => { now += 25; sent.Add(value); }, () => now);

        writer.WriteByte(0x2A, 65);

        Assert.Equal(new byte[] { 0x2A, 65 }, sent);
    }

    [Fact]
    public void EveryWritePhaseHasItsOwnTimeoutBudget()
    {
        long now = 0;
        int polls = 0;
        var sent = new List<byte>();
        byte Status()
        {
            polls++;
            if (polls == 1) return 0;
            now += 10;
            return (byte)(polls % 2 == 0 ? 2 : 0);
        }
        var writer = new EcRamWriter(Status, () => { }, sent.Add, () => now);

        writer.WriteByte(0x2A, 65);

        Assert.Equal(new byte[] { 0x2A, 65 }, sent);
        Assert.Equal(7, polls);
    }

    [Fact]
    public void DelayedPollStillRejectsUnexpectedReply()
    {
        long now = 0;
        var states = new Queue<byte>([0, 1]);
        var writer = new EcRamWriter(states.Dequeue, () => now = 25,
            _ => throw new Exception("Data must not be sent"), () => now);

        Assert.Throws<IOException>(() => writer.WriteByte(0x2A, 65));
        Assert.Empty(states);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public void TimeoutStopsWithoutRetryOrExtraWrite(int expectedSends)
    {
        int commands = 0, sends = 0, time = 0;
        var writer = new EcRamWriter(() => (byte)(commands > 0 && sends >= expectedSends ? 2 : 0),
            () => commands++, _ => sends++, () => time++);

        var error = Assert.Throws<TimeoutException>(() => writer.WriteByte(0x2A, 0x1E));

        Assert.Equal(1, commands);
        Assert.Equal(expectedSends, sends);
        Assert.True(time >= 20);
        Assert.Contains("地址 0x2A", error.Message);
        Assert.Contains("状态 0x02", error.Message);
    }

    [Theory]
    [InlineData("0,1", 0)]
    [InlineData("0,16", 0)]
    [InlineData("0,2,0,1", 1)]
    [InlineData("0,2,0,16", 1)]
    [InlineData("0,2,0,2,0,1", 2)]
    [InlineData("0,2,0,2,0,16", 2)]
    public void OutputOrBurstDuringTransactionAbortsWithoutConsumingReply(string layout, int expectedSends)
    {
        int commands = 0, sends = 0;
        var states = new Queue<byte>(layout.Split(',').Select(byte.Parse));
        var writer = new EcRamWriter(states.Dequeue, () => commands++, _ => sends++, () => 0);

        Assert.Throws<IOException>(() => writer.WriteByte(0x2A, 0x1E));

        Assert.Equal(1, commands);
        Assert.Equal(expectedSends, sends);
        Assert.Empty(states);
    }
}
