using QControl.Core.Power;

namespace QControl.Tests;

public sealed class DragonRangePptTests
{
    [Theory]
    [InlineData(35,30,true)]
    [InlineData(95,95,true)]
    [InlineData(29,30,false)]
    [InlineData(30,14,false)]
    [InlineData(96,30,false)]
    public void RejectInsteadOfClamping(int fast,int slow,bool expected)
        => Assert.Equal(expected, DragonRangePpt.ValidRequest(fast,slow));

    [Fact]
    public void DecodeKnownDragonRangeFields()
    {
        var words = new ulong[]
        {
            Pack(45,29.8f), Pack(45,41.6f), Pack(45,41.5f)
        };
        Assert.Equal(new DragonRangePpt(45,45,45),
            DragonRangePpt.Decode(DragonRangePpt.Version,words));
    }

    [Fact]
    public void OfficeReversionSeparatesMeasuredPowerFromFactoryLimits()
    {
        ulong[] words = [Pack(45.000004f,29.988352f), Pack(45.000004f,29.12644f), Pack(45.000004f,29.328823f)];
        var limits = DragonRangePpt.Decode(DragonRangePpt.Version, words);
        var power = DragonRangePowerValues.Decode(DragonRangePpt.Version, words);
        Assert.True(limits.SameLimits(new(45,45,45)));
        Assert.Equal(new DragonRangePowerValues(29.988352f,29.12644f,29.328823f), power);
        Assert.False(DragonRangePpt.Evaluate(35,30,[new(30,35,30),limits]).Ok);
    }

    [Fact]
    public void BadTelemetryCannotBecomeASettingOrBreakLimitReadback()
    {
        ulong[] words = [Pack(55,float.NaN),Pack(102,float.PositiveInfinity),Pack(65,-1)];
        Assert.Equal(default(DragonRangePowerValues), DragonRangePowerValues.Decode(DragonRangePpt.Version, words));
        Assert.True(DragonRangePpt.Decode(DragonRangePpt.Version, words).SameLimits(new(55,102,65)));
        Assert.Throws<InvalidDataException>(() => DragonRangePowerValues.Decode(0, words));
        Assert.Throws<InvalidDataException>(() => DragonRangePowerValues.Decode(DragonRangePpt.Version, new ulong[2]));
    }

    [Fact]
    public void RejectUnknownTableAndUnreasonableData()
    {
        Assert.Throws<InvalidDataException>(()=>DragonRangePpt.Decode(0x540208,new ulong[3]));
        Assert.Throws<InvalidDataException>(()=>DragonRangePpt.Decode(DragonRangePpt.Version,new ulong[2]));
        Assert.Throws<InvalidDataException>(()=>DragonRangePpt.Decode(DragonRangePpt.Version,new ulong[]{Pack(0,0),0,0}));
    }

    [Fact]
    public void RequireTwoStableMatchingReads()
    {
        var match=new DragonRangePpt(45,35,30);
        Assert.True(DragonRangePpt.Evaluate(35,30,new[]{match,match}).Ok);
        var overridden=new DragonRangePpt(45,65,65);
        var r=DragonRangePpt.Evaluate(35,30,new[]{match,overridden});
        Assert.False(r.Ok);
        Assert.Contains("随后限值发生变化",r.Message);
        Assert.Contains("Slow 65 W",r.Message);
    }

    [Fact]
    public void RejectSingleMatchingReadAndNeverExceed95()
    {
        var match=new DragonRangePpt(45,35,30);
        var wrong=new DragonRangePpt(45,65,65);
        Assert.Contains("仅末次匹配",DragonRangePpt.Evaluate(35,30,new[]{wrong,match}).Message);
        Assert.False(DragonRangePpt.Evaluate(100,30,new[]{match,match}).Ok);
    }

    [Fact]
    public void GameBaselineIsReadableButCannotBeReplayed()
    {
        var baseline = DragonRangePpt.Decode(DragonRangePpt.Version,
            [Pack(55.000004f,32.27f), Pack(102.00001f,30.92f), Pack(65,30.55f)]);
        Assert.True(baseline.SameLimits(new(55,102,65)));
        var sent = new List<PptCommand>();
        PptCommand.Apply(baseline, 75, 55, sent.Add);
        Assert.Equal(new PptCommand[] { new(PptWindow.Slow,55), new(PptWindow.Fast,75) }, sent);
        Assert.Equal(new uint[] { 55000, 75000 }, sent.Select(c => c.Milliwatts));
        Assert.Throws<ArgumentOutOfRangeException>(() => PptCommand.Apply(new(55,75,55),102,65,sent.Add));
        Assert.Equal(2, sent.Count);
    }

    [Theory]
    [InlineData(14)]
    [InlineData(96)]
    [InlineData(102)]
    [InlineData(int.MaxValue)]
    public void FinalConversionGuardsEachWindow(int watts)
    {
        foreach (var w in Enum.GetValues<PptWindow>())
            Assert.Throws<InvalidDataException>(() => new PptCommand(w, watts).Milliwatts);
        Assert.Equal(95000u, new PptCommand(PptWindow.Fast, 95).Milliwatts);
        Assert.Throws<InvalidDataException>(() => new PptCommand((PptWindow)42, 55).Milliwatts);
    }

    [Fact]
    public void DoNotSendAnotherCommandAfterFailureOrAttemptRestore()
    {
        foreach (int failAt in new[] { 1, 2 })
        {
            var sent = new List<PptCommand>();
            Assert.Throws<IOException>(() => PptCommand.Apply(new(55,102,65),75,55,c =>
            {
                sent.Add(c);
                if (sent.Count == failAt) throw new TimeoutException();
            }));
            Assert.Equal(failAt, sent.Count);
            Assert.Equal(PptWindow.Slow, sent[0].Window);
        }
    }

    [Fact]
    public void SkipUnchangedLimitsAndOrderCrossingWrites()
    {
        Assert.Empty(PptCommand.Plan(new(55,75,55),75,55));
        Assert.Equal(PptWindow.Fast, Assert.Single(PptCommand.Plan(new(55,102,55),75,55)).Window);
        Assert.Equal(PptWindow.Slow, Assert.Single(PptCommand.Plan(new(55,75,65),75,55)).Window);
        Assert.Equal(PptWindow.Fast, PptCommand.Plan(new(45,45,45),75,55)[0].Window);
        Assert.Equal(PptWindow.Slow, PptCommand.Plan(new(55,102,65),35,30)[0].Window);
        Assert.Throws<InvalidDataException>(() => PptCommand.Plan(new(55,40,65),75,55));
        Assert.Throws<InvalidDataException>(() => PptCommand.Plan(new(float.NaN,102,65),75,55));
        Assert.Throws<InvalidDataException>(() => PptCommand.Plan(new(55,float.PositiveInfinity,65),75,55));
    }

    [Fact]
    public void DoNotClaimSuccessOnReversionOrPartialMatch()
    {
        var original = new DragonRangePpt(55,102,65);
        var match = new DragonRangePpt(55,75,55);
        Assert.False(DragonRangePpt.Evaluate(75,55,[match,original,match,match]).Ok);
        Assert.False(DragonRangePpt.Evaluate(75,55,[match,new(55,102,55)]).Ok);
        Assert.Contains("来源未确定", DragonRangePpt.Evaluate(75,55,[match,original]).Message);
        Assert.Contains("未观察到", DragonRangePpt.Evaluate(75,55,[original,original]).Message);
    }

    [Fact]
    public void TrialOnlyResetsCompleteGameTupleWithinBudget()
    {
        var trial = new DragonRangeGameTrial();
        var sent = new List<PptCommand>();
        trial.Apply(DragonRangeGameTrial.Target, () => 0, sent.Add);
        Assert.Empty(sent);
        foreach (var other in new DragonRangePpt[] { new(55,102,55), new(55,75,65), new(45,102,65), new(45,45,45) })
            Assert.Throws<InvalidDataException>(() => trial.Apply(other, () => 0, sent.Add));
        Assert.Throws<TimeoutException>(() => trial.Apply(DragonRangeGameTrial.Factory, () => 45000, sent.Add));
        Assert.Empty(sent);
        for (int i = 0; i < 50; i++) trial.Apply(DragonRangeGameTrial.Factory, () => i * 800, sent.Add);
        Assert.Throws<InvalidOperationException>(() => trial.Apply(DragonRangeGameTrial.Factory, () => 42000, sent.Add));
        Assert.Equal(100, sent.Count);
        Assert.All(sent, c => Assert.Equal(c.Window == PptWindow.Slow ? 55000u : 75000u, c.Milliwatts));
    }

    [Fact]
    public void TrialDeadlineAlsoBlocksSecondCommand()
    {
        var trial = new DragonRangeGameTrial();
        var sent = new List<PptCommand>();
        Assert.Throws<IOException>(() => trial.Apply(DragonRangeGameTrial.Factory,
            () => sent.Count == 0 ? 44999 : 45000, sent.Add));
        Assert.Equal(PptWindow.Slow, Assert.Single(sent).Window);
    }

    [Fact]
    public void ResumedTrialKeepsTheOriginalPairAndTimeBudgets()
    {
        var trial = new DragonRangeGameTrial(priorAttempts: 4, priorElapsedMs: 3382);
        var sent = new List<PptCommand>();
        Assert.Throws<TimeoutException>(() => trial.Apply(DragonRangeGameTrial.Factory, () => 41618, sent.Add));
        for (int i = 0; i < 46; i++) trial.Apply(DragonRangeGameTrial.Factory, () => i * 800, sent.Add);
        Assert.Equal(50, trial.Attempts);
        Assert.Throws<InvalidOperationException>(() => trial.Apply(DragonRangeGameTrial.Factory, () => 40000, sent.Add));
        Assert.Equal(92, sent.Count);
        Assert.All(sent, c => Assert.InRange(c.Watts, 55, 75));
    }

    [Fact]
    public void TrialBudgetRejectsInvalidResumeState()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new DragonRangeGameTrial(51, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DragonRangeGameTrial(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new DragonRangeGameTrial(4, 45000));
    }

    [Fact]
    public void IdentifyFirstObservedReturnWithoutAssumingTheWriter()
    {
        var before = new DragonRangePpt(55, 102, 65);
        var target = new DragonRangePpt(55, 75, 55);
        string? Classify(params DragonRangePpt[] values)
            => DragonRangePpt.DescribeReversion(before, 75, 55, values);
        Assert.Contains("三项", Classify(target, before));
        Assert.StartsWith("Slow", Classify(target, new(55, 75, 65), before));
        Assert.StartsWith("Fast", Classify(target, new(55, 102, 55)));
        Assert.Null(Classify(before, before));
        Assert.Null(Classify(before, target, target));
        Assert.Null(Classify(target, new(45, 102, 65)));
        Assert.Null(Classify(target, new(55, 85, 60), before));
    }

    [Fact]
    public void ReapplyingTheSameModeInvalidatesTheObservation()
    {
        var before = new DragonRangeEnvironment("game", 1, Guid.NewGuid(), true, false, null);
        var replay = before with { ModeWriteTime = 12.5 };
        Assert.False(before.SameAs(replay));
        Assert.True(replay.SameAs(replay));
        Assert.False(replay.SameAs(replay with { ModeWriteTime = 13.0 }));
    }

    [Fact]
    public void CompareObservedOemEnvironmentWithoutTreatingMissingDataAsStable()
    {
        var game = new DragonRangeEnvironment("game", 1, Guid.Parse("653fbb7f-248b-41d0-aa49-03fabbfd5e8e"), true, false, null);
        Assert.True(game.SameAs(game));
        Assert.Contains("653fbb7f", game.Describe());
        Assert.False(game.SameAs(game with { Apmd = 2 }));
        Assert.False(game.SameAs(game with { Mode = "beast" }));
        Assert.False(game.SameAs(game with { RescueTime = 1 }));
        Assert.False(game.SameAs(game with { FanAlert = true }));
        Assert.False(game.SameAs(game with { Plan = Guid.Empty }));
        Assert.False(game.SameAs(game with { Mode = null, Ac = false }));
        Assert.Null(game.SameAs(game with { Plan = null }));
        Assert.Null(default(DragonRangeEnvironment).SameAs(default));
        Assert.Contains("未知", default(DragonRangeEnvironment).Describe());
    }

    private static ulong Pack(float limit,float measured)
        => BitConverter.SingleToUInt32Bits(limit)
           | ((ulong)BitConverter.SingleToUInt32Bits(measured) << 32);
}
