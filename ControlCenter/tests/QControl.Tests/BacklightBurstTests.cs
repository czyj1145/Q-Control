using QControl.Core.Ec;

namespace QControl.Tests;

public class BacklightBurstTests
{
    [Fact]
    public void OtherThreadCannotClaimOrInheritLightTiming()
    {
        var channel = new object();
        using var batch = new EcWriteBurst(channel, 0.02);
        double? other = 0;
        var thread = new Thread(() => other = EcWriteBurst.GapFor(channel, 0x0205));
        thread.Start();
        thread.Join();
        Assert.Null(other);
        Assert.Equal(0.02, EcWriteBurst.GapFor(channel, 0x0100));
        Assert.Null(EcWriteBurst.GapFor(channel, 0x0205));
        Assert.Null(EcWriteBurst.GapFor(new object(), 0x0100));
    }

    [Fact]
    public void NestedScopesAndExceptionsRestoreTiming()
    {
        var channel = new object();
        using (new EcWriteBurst(channel, 0.02))
        {
            Assert.Equal(0.02, EcWriteBurst.GapFor(channel, 0x0100));
            Assert.Throws<InvalidOperationException>((Action)(() =>
            {
                using var nested = new EcWriteBurst(channel, 0);
                Assert.Equal(0.001, EcWriteBurst.GapFor(channel, 0x0100));
                throw new InvalidOperationException();
            }));
            Assert.Equal(0.02, EcWriteBurst.GapFor(channel, 0x0100));
        }
        Assert.Null(EcWriteBurst.GapFor(channel, 0x0100));
    }
}
