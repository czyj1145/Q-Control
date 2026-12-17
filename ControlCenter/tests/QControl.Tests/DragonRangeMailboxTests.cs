using QControl.Core.Power;

namespace QControl.Tests;

public class DragonRangeMailboxTests
{
    [Fact]
    public void PsmuReadIsSeparateAndFailsClosedWhenBusy()
    {
        var calls = new List<uint>();
        var words = new Queue<uint>([1, 3, 0, 0, 3, 1]);
        var value = DragonRangeMailbox.ObservePsmu(a => { calls.Add(a); return words.Dequeue(); });
        Assert.Equal(new DragonRangeMailbox(3, 0), value);
        Assert.Equal(new uint[] { 0x3B10570, 0x3B10524, 0x3B10A40, 0x3B10A40, 0x3B10524, 0x3B10570 }, calls);
        var n = 0;
        Assert.Throws<IOException>(() => DragonRangeMailbox.ObservePsmu(_ => { n++; return 0; }));
        Assert.Equal(1, n);
    }

    [Fact]
    public void OfficeComparisonOnlyChangesSlow()
    {
        var commands = PptCommand.Plan(new(45.000004f, 45.000004f, 45.000004f), 45, 40);
        Assert.Equal(new PptCommand(PptWindow.Slow, 40), Assert.Single(commands));
        Assert.Equal(40000u, commands[0].Milliwatts);
    }

    [Fact]
    public void SnapshotUsesOnlyTheThreeFixedRegisters()
    {
        var calls = new List<uint>();
        var words = new Queue<uint>([1, 0x3E, 102000, 102000, 0x3E, 1]);
        var value = DragonRangeMailbox.Observe(a => { calls.Add(a); return words.Dequeue(); });
        Assert.Equal(new DragonRangeMailbox(0x3E, 102000), value);
        Assert.Equal(new uint[] { 0x3B1057C, 0x3B10530, 0x3B109C4, 0x3B109C4, 0x3B10530, 0x3B1057C }, calls);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 255)]
    [InlineData(3, 55000)]
    [InlineData(4, 0x5F)]
    [InlineData(5, 0)]
    public void BusyOrInconsistentReadsAbortWithoutRetry(int index, uint bad)
    {
        uint[] values = [1, 0x3E, 45000, 45000, 0x3E, 1];
        values[index] = bad;
        int n = 0;
        Assert.Throws<IOException>(() => DragonRangeMailbox.Observe(_ => values[n++]));
        Assert.Equal(index + 1, n);
    }
}
