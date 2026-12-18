using QControl.Core.Power;

namespace QControl.Tests;

public sealed class DragonRangePptTests
{
    [Theory]
    [InlineData(35, 30, true)]
    [InlineData(95, 95, true)]
    [InlineData(120, 95, true)]
    [InlineData(29, 30, false)]
    [InlineData(30, 14, false)]
    [InlineData(121, 30, false)]
    public void RejectInsteadOfClamping(int fast, int slow, bool expected)
        => Assert.Equal(expected, DragonRangePpt.ValidRequest(fast, slow));

    [Fact]
    public void DecodeKnownDragonRangeFields()
    {
        var words = new ulong[]
        {
            Pack(45, 29.8f), Pack(45, 41.6f), Pack(45, 41.5f)
        };
        Assert.Equal(new DragonRangePpt(45, 45, 45),
            DragonRangePpt.Decode(DragonRangePpt.Version, words));
    }

    [Fact]
    public void OfficeReversionSeparatesMeasuredPowerFromFactoryLimits()
    {
        ulong[] words = [Pack(45.000004f, 29.988352f), Pack(45.000004f, 29.12644f), Pack(45.000004f, 29.328823f)];
        var limits = DragonRangePpt.Decode(DragonRangePpt.Version, words);
        var power = DragonRangePowerValues.Decode(DragonRangePpt.Version, words);
        Assert.True(limits.SameLimits(new(45, 45, 45)));
        Assert.Equal(new DragonRangePowerValues(29.988352f, 29.12644f, 29.328823f), power);
        Assert.False(DragonRangePpt.Evaluate(35, 30, [new(30, 35, 30), limits]).Ok);
    }

    [Fact]
    public void BadTelemetryCannotBecomeASettingOrBreakLimitReadback()
    {
        ulong[] words = [Pack(55, float.NaN), Pack(102, float.PositiveInfinity), Pack(65, -1)];
        Assert.Equal(default(DragonRangePowerValues), DragonRangePowerValues.Decode(DragonRangePpt.Version, words));
        Assert.True(DragonRangePpt.Decode(DragonRangePpt.Version, words).SameLimits(new(55, 102, 65)));
        Assert.Throws<InvalidDataException>(() => DragonRangePowerValues.Decode(0, words));
        Assert.Throws<InvalidDataException>(() => DragonRangePowerValues.Decode(DragonRangePpt.Version, new ulong[2]));
    }

    [Fact]
    public void RejectUnknownTableAndUnreasonableData()
    {
        Assert.Throws<InvalidDataException>(() => DragonRangePpt.Decode(0x540208, new ulong[3]));
        Assert.Throws<InvalidDataException>(() => DragonRangePpt.Decode(DragonRangePpt.Version, new ulong[2]));
        Assert.Throws<InvalidDataException>(() => DragonRangePpt.Decode(DragonRangePpt.Version, new ulong[] { Pack(0, 0), 0, 0 }));
    }

    [Fact]
    public void RequireTwoStableMatchingReads()
    {
        var match = new DragonRangePpt(45, 35, 30);
        Assert.True(DragonRangePpt.Evaluate(35, 30, new[] { match, match }).Ok);
        var overridden = new DragonRangePpt(45, 65, 65);
        var r = DragonRangePpt.Evaluate(35, 30, new[] { match, overridden });
        Assert.False(r.Ok);
        Assert.Contains("随后限值发生变化", r.Message);
        Assert.Contains("Slow 65 W", r.Message);
    }

    [Fact]
    public void RejectSingleMatchingReadAndNeverExceed120()
    {
        var match = new DragonRangePpt(45, 35, 30);
        var wrong = new DragonRangePpt(45, 65, 65);
        Assert.Contains("仅末次匹配", DragonRangePpt.Evaluate(35, 30, new[] { wrong, match }).Message);
        Assert.False(DragonRangePpt.Evaluate(121, 30, new[] { match, match }).Ok);
        Assert.True(DragonRangePpt.Evaluate(100, 30, new[] { new DragonRangePpt(45, 100, 30), new DragonRangePpt(45, 100, 30) }).Ok);
    }

    [Fact]
    public void GameBaselineIsReadable()
    {
        var baseline = DragonRangePpt.Decode(DragonRangePpt.Version,
            [Pack(55.000004f, 32.27f), Pack(102.00001f, 30.92f), Pack(65, 30.55f)]);
        Assert.True(baseline.SameLimits(new(55, 102, 65)));
        Assert.True(baseline.ValidBaseline);
        Assert.True(baseline.Matches(55, 65, 102));
        Assert.False(baseline.Matches(55, 65, 100));
    }

    [Fact]
    public void DoNotClaimSuccessOnReversionOrPartialMatch()
    {
        var original = new DragonRangePpt(55, 102, 65);
        var match = new DragonRangePpt(55, 75, 55);
        Assert.False(DragonRangePpt.Evaluate(75, 55, [match, original, match, match]).Ok);
        Assert.False(DragonRangePpt.Evaluate(75, 55, [match, new(55, 102, 55)]).Ok);
        Assert.Contains("来源未确定", DragonRangePpt.Evaluate(75, 55, [match, original]).Message);
        Assert.Contains("未观察到", DragonRangePpt.Evaluate(75, 55, [original, original]).Message);
    }

    private static ulong Pack(float limit, float measured)
        => BitConverter.SingleToUInt32Bits(limit)
           | ((ulong)BitConverter.SingleToUInt32Bits(measured) << 32);
}
