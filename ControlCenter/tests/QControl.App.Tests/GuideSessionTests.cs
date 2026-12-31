using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.App.Tests;

public class GuideSessionTests
{
    private const ushort SubPerf = (ushort)OemObservation.SubPerf;
    private const ushort SubBacklight = (ushort)OemObservation.SubBacklight;
    private const ushort SubFan = (ushort)OemObservation.SubFan;

    private static GuideSession Observing()
    {
        var s = new GuideSession();
        s.Start(DateTimeOffset.Now);
        return s;
    }

    private static JsonArray Steps(JsonObject snap) => snap["steps"]!.AsArray();

    // ================================================================ 空闲 / Warmup

    [Fact]
    public void 未开始时_标记计数与问卷都不接受()
    {
        var s = new GuideSession();
        var snap = s.Snapshot();

        Assert.False(s.Active);
        Assert.Equal(GuidePhase.Idle, s.Phase);
        Assert.False(s.Mark(false));
        Assert.False(s.Mark(true));
        Assert.Empty(s.Marks);
        Assert.False(s.Back());

        s.Note(SubPerf);
        s.AnswerHardware("fans", "3 把");

        Assert.Empty(s.HardwareAnswers);

        var after = s.Snapshot();
        Assert.False(after["active"]!.GetValue<bool>());
        Assert.Equal("idle", after["phase"]!.GetValue<string>());
        Assert.Equal(0, after["index"]!.GetValue<int>());
        Assert.Equal(AdoptGuide.Steps.Count, after["total"]!.GetValue<int>());
        Assert.Equal(-1, after["remaining"]!.GetValue<int>());
        Assert.False(after["hardware_only"]!.GetValue<bool>());
        Assert.False(after["finished"]!.GetValue<bool>());
        Assert.Null(after["title"]);
        Assert.Null(after["hint"]);
        Assert.Equal(0, after["frames"]!.GetValue<int>());
        Assert.Empty(after["hardware_answers"]!.AsObject());
        var steps = Steps(after);
        Assert.Equal(AdoptGuide.Steps.Count, steps.Count);
        for (var i = 0; i < steps.Count; i++)
        {
            Assert.Equal(AdoptGuide.Steps[i].Id, steps[i]!["id"]!.GetValue<string>());
            Assert.Equal(AdoptGuide.Steps[i].Title, steps[i]!["title"]!.GetValue<string>());
            Assert.Equal(0, steps[i]!["frames"]!.GetValue<int>());
            Assert.False(steps[i]!["done"]!.GetValue<bool>());
            Assert.False(steps[i]!["skipped"]!.GetValue<bool>());
            Assert.False(steps[i]!["current"]!.GetValue<bool>());
        }

        // Idle 下 End 仍是 Idle
        s.End();
        Assert.False(s.Active);
        Assert.Equal(GuidePhase.Idle, s.Phase);
    }

    [Fact]
    public void Warmup阶段_不允许标记与答问卷且不计写帧()
    {
        var before = DateTimeOffset.Now;
        var s = new GuideSession();
        s.BeginWarmup();
        var after = DateTimeOffset.Now;

        Assert.True(s.Active);
        Assert.Equal(GuidePhase.Warmup, s.Phase);
        Assert.InRange(s.Started, before, after);

        // 第二道闸：Warmup 段 Mark 一律拒绝
        Assert.False(s.Mark(false));
        Assert.False(s.Mark(true));
        Assert.Empty(s.Marks);
        Assert.False(s.Back());

        // 按实现：Note 只判 _active（不判 phase），而 BeginWarmup 已把 _active 置 true，
        // 所以这里只数当前步骤关心的子命令（0x0300 计入第 0 步，背光 0x0100 不计）。
        s.Note(SubPerf);
        s.Note(SubPerf);
        s.Note(SubPerf);
        s.Note(SubBacklight);

        // 与标记同一道闸：Warmup 段不收硬件问卷
        s.AnswerHardware("fans", "3 把");
        Assert.Empty(s.HardwareAnswers);

        // 还没开始观察：即使交了 deadline 也不报剩余时间
        s.SetDeadline(DateTimeOffset.UtcNow.AddSeconds(60));

        s.NoteStage("采样 EC 帧 7/16…");
        s.SetWaitingVendor(true);

        var snap = s.Snapshot();
        Assert.True(snap["active"]!.GetValue<bool>());
        Assert.Equal("warmup", snap["phase"]!.GetValue<string>());
        Assert.Equal("采样 EC 帧 7/16…", snap["stage"]!.GetValue<string>());
        Assert.True(snap["waiting_vendor"]!.GetValue<bool>());
        Assert.Equal(-1, snap["remaining"]!.GetValue<int>());
        Assert.Equal(0, snap["index"]!.GetValue<int>());
        Assert.Equal(AdoptGuide.Steps.Count, snap["total"]!.GetValue<int>());
        Assert.False(snap["hardware_only"]!.GetValue<bool>());
        Assert.False(snap["finished"]!.GetValue<bool>());
        Assert.Null(snap["title"]);
        Assert.Null(snap["hint"]);
        Assert.Equal(0, snap["frames"]!.GetValue<int>());
        Assert.Empty(snap["hardware_answers"]!.AsObject());
        // 当前步骤不是"观察中"（warmup），顶层 frames 报 0；steps[0].frames 记着 Note 数到的 3 条
        Assert.Equal(0, snap["frames"]!.GetValue<int>());
        Assert.Equal(3, Steps(snap)[0]!["frames"]!.GetValue<int>());
        Assert.All(Steps(snap).Skip(1), st => Assert.Equal(0, st!["frames"]!.GetValue<int>()));
        Assert.All(Steps(snap), st => Assert.False(st!["done"]!.GetValue<bool>()));
        Assert.All(Steps(snap), st => Assert.False(st!["skipped"]!.GetValue<bool>()));

        // NoteStage(null) 记成空串而不是 null
        s.NoteStage(null);
        Assert.Equal("", s.Snapshot()["stage"]!.GetValue<string>());
        s.SetWaitingVendor(false);
        Assert.False(s.Snapshot()["waiting_vendor"]!.GetValue<bool>());
    }

    // ================================================================ Start / 观察

    [Fact]
    public void Start后进入观察_快照字段与初始步骤()
    {
        var at = new DateTimeOffset(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(8));
        var s = new GuideSession();
        s.Start(at);
        s.NoteStage("warmup 阶段残留");
        s.SetWaitingVendor(true);

        Assert.True(s.Active);
        Assert.Equal(GuidePhase.Observing, s.Phase);
        Assert.Equal(at, s.Started);

        var snap = s.Snapshot();
        Assert.True(snap["active"]!.GetValue<bool>());
        Assert.Equal("observe", snap["phase"]!.GetValue<string>());
        Assert.True(snap.ContainsKey("stage"));
        Assert.Null(snap["stage"]);                              // 观察段不再显示 warmup 阶段
        Assert.False(snap["waiting_vendor"]!.GetValue<bool>());  // Start 会清掉等待原厂标志
        Assert.Equal(-1, snap["remaining"]!.GetValue<int>());    // 还没交 deadline
        Assert.Equal(0, snap["index"]!.GetValue<int>());
        Assert.Equal(AdoptGuide.Steps.Count, snap["total"]!.GetValue<int>());
        Assert.False(snap["hardware_only"]!.GetValue<bool>());
        Assert.False(snap["finished"]!.GetValue<bool>());
        Assert.Equal(AdoptGuide.Steps[0].Title, snap["title"]!.GetValue<string>());
        Assert.Equal(AdoptGuide.Steps[0].Hint, snap["hint"]!.GetValue<string>());
        Assert.Equal(0, snap["frames"]!.GetValue<int>());
        Assert.Empty(snap["hardware_answers"]!.AsObject());

        var steps = Steps(snap);
        Assert.Equal(AdoptGuide.Steps.Count, steps.Count);
        Assert.Equal(AdoptGuide.Steps[0].Id, steps[0]!["id"]!.GetValue<string>());
        Assert.True(steps[0]!["current"]!.GetValue<bool>());
        Assert.False(steps[0]!["done"]!.GetValue<bool>());
        Assert.False(steps[0]!["skipped"]!.GetValue<bool>());
        for (var i = 1; i < steps.Count; i++)
            Assert.False(steps[i]!["current"]!.GetValue<bool>());
    }

    [Fact]
    public void Note只数当前步骤关心的子命令()
    {
        var s = Observing();

        // 第 0 步（办公档）只认 0x0300
        s.Note(SubPerf);
        s.Note(SubPerf);
        s.Note(SubBacklight);  // 背光帧不计入性能档
        s.Note(SubFan);        // 原厂自动曲线周期帧不计入
        s.Note(0x0202);

        var snap = s.Snapshot();
        Assert.Equal(2, snap["frames"]!.GetValue<int>());
        Assert.Equal(2, Steps(snap)[0]!["frames"]!.GetValue<int>());

        // 标记第 0 步后进入第 1 步（游戏档），计数换到新步骤
        Assert.False(s.Mark(false));
        Assert.Equal(1, s.Snapshot()["index"]!.GetValue<int>());
        Assert.Equal(0, s.Snapshot()["frames"]!.GetValue<int>());

        s.Note(SubPerf);
        snap = s.Snapshot();
        Assert.Equal(1, snap["frames"]!.GetValue<int>());
        Assert.Equal(2, Steps(snap)[0]!["frames"]!.GetValue<int>()); // 上一步的计数保留
        Assert.Equal(1, Steps(snap)[1]!["frames"]!.GetValue<int>());
        Assert.True(Steps(snap)[1]!["current"]!.GetValue<bool>());
        Assert.False(Steps(snap)[0]!["current"]!.GetValue<bool>());

        // 第 2 步仍是性能命令
        Assert.False(s.Mark(false));
        s.Note(SubPerf);
        Assert.Equal(1, s.Snapshot()["frames"]!.GetValue<int>());

        // 第 3 步（键盘背光）只认 0x0100
        Assert.False(s.Mark(false));
        Assert.Equal(3, s.Snapshot()["index"]!.GetValue<int>());
        s.Note(SubPerf);
        Assert.Equal(0, s.Snapshot()["frames"]!.GetValue<int>());
        s.Note(SubBacklight);
        s.Note(SubBacklight);
        Assert.Equal(2, s.Snapshot()["frames"]!.GetValue<int>());
        Assert.Equal(2, Steps(s.Snapshot())[3]!["frames"]!.GetValue<int>());
    }

    [Fact]
    public void Mark走完所有步骤返回true且重复标记不再增加()
    {
        var s = Observing();
        var before = DateTimeOffset.Now;
        var expect = new[] { false, true, false, false };

        for (var i = 0; i < expect.Length; i++)
        {
            var done = s.Mark(expect[i]);
            Assert.Equal(i == expect.Length - 1, done);
            Assert.Equal(i + 1, s.Marks.Count);
        }
        var after = DateTimeOffset.Now;

        var marks = s.Marks;
        Assert.Equal(AdoptGuide.Steps.Count, marks.Count);
        for (var i = 0; i < marks.Count; i++)
        {
            Assert.Equal(AdoptGuide.Steps[i].Id, marks[i].Step);
            Assert.Equal(expect[i], marks[i].Skipped);
            Assert.InRange(marks[i].At, before, after);
        }

        var snap = s.Snapshot();
        Assert.Equal(AdoptGuide.Steps.Count, snap["index"]!.GetValue<int>());
        Assert.True(snap["finished"]!.GetValue<bool>());
        Assert.False(snap["hardware_only"]!.GetValue<bool>());
        Assert.Null(snap["title"]);
        Assert.Null(snap["hint"]);
        Assert.Equal(0, snap["frames"]!.GetValue<int>());
        var steps = Steps(snap);
        for (var i = 0; i < steps.Count; i++)
        {
            Assert.True(steps[i]!["done"]!.GetValue<bool>());
            Assert.Equal(expect[i], steps[i]!["skipped"]!.GetValue<bool>());
            Assert.False(steps[i]!["current"]!.GetValue<bool>());
        }

        // 走完之后再点标记：仍报"走完"，但不重复记标记
        Assert.True(s.Mark(false));
        Assert.Equal(AdoptGuide.Steps.Count, s.Marks.Count);
    }

    // ================================================================ Back

    [Fact]
    public void Back撤销最后标记并清零退回那一步的计数()
    {
        var s = new GuideSession();
        Assert.False(s.Back());          // 空闲

        s.Start(DateTimeOffset.Now);
        Assert.False(s.Back());          // 还没标过

        s.Note(SubPerf);
        s.Note(SubPerf);
        s.Note(SubPerf);
        Assert.False(s.Mark(false));     // 第 0 步标完 → 第 1 步
        s.Note(SubPerf);
        s.Note(SubPerf);

        var snap = s.Snapshot();
        Assert.Equal(1, snap["index"]!.GetValue<int>());
        Assert.Equal(2, snap["frames"]!.GetValue<int>());
        Assert.Equal(3, Steps(snap)[0]!["frames"]!.GetValue<int>());
        Assert.True(Steps(snap)[0]!["done"]!.GetValue<bool>());
        Assert.Equal(2, Steps(snap)[1]!["frames"]!.GetValue<int>());

        Assert.True(s.Back());
        Assert.Empty(s.Marks);

        snap = s.Snapshot();
        Assert.Equal(0, snap["index"]!.GetValue<int>());
        Assert.Equal(0, snap["frames"]!.GetValue<int>());          // 退回的那一步计数清零
        Assert.Equal(AdoptGuide.Steps[0].Title, snap["title"]!.GetValue<string>());
        Assert.Equal(AdoptGuide.Steps[0].Hint, snap["hint"]!.GetValue<string>());
        var steps = Steps(snap);
        Assert.Equal(0, steps[0]!["frames"]!.GetValue<int>());
        Assert.False(steps[0]!["done"]!.GetValue<bool>());
        Assert.False(steps[0]!["skipped"]!.GetValue<bool>());
        Assert.True(steps[0]!["current"]!.GetValue<bool>());
        Assert.Equal(2, steps[1]!["frames"]!.GetValue<int>());     // 下一步的计数还在
        Assert.False(steps[1]!["current"]!.GetValue<bool>());
        Assert.False(snapshotFinished(snap));

        // 退回后重新计数从 0 开始
        s.Note(SubPerf);
        Assert.Equal(1, s.Snapshot()["frames"]!.GetValue<int>());

        // 走到最后一步再退：清零的是最后一步
        for (var i = 0; i < AdoptGuide.Steps.Count - 1; i++) s.Mark(false);
        s.Note(SubBacklight);
        Assert.True(s.Mark(false));
        Assert.True(s.Snapshot()["finished"]!.GetValue<bool>());
        Assert.True(s.Back());
        snap = s.Snapshot();
        Assert.Equal(AdoptGuide.Steps.Count - 1, snap["index"]!.GetValue<int>());
        Assert.False(snap["finished"]!.GetValue<bool>());
        Assert.Equal(0, Steps(snap)[AdoptGuide.Steps.Count - 1]!["frames"]!.GetValue<int>());
        Assert.False(Steps(snap)[AdoptGuide.Steps.Count - 1]!["done"]!.GetValue<bool>());
        Assert.True(Steps(snap)[AdoptGuide.Steps.Count - 1]!["current"]!.GetValue<bool>());

        static bool snapshotFinished(JsonObject snap) => snap["finished"]!.GetValue<bool>();
    }

    // ================================================================ 硬件问卷

    [Fact]
    public void AnswerHardware_仅观察阶段接收且trim空串并保持问题顺序()
    {
        var s = new GuideSession();
        s.AnswerHardware("fans", "空闲阶段不收");
        Assert.Empty(s.HardwareAnswers);

        s.BeginWarmup();
        s.AnswerHardware("fans", "Warmup 阶段不收");
        Assert.Empty(s.HardwareAnswers);

        s.Start(DateTimeOffset.Now);
        s.AnswerHardware("gfx", "  3 档（集显 / 混合 / 独显直连）  ");
        s.AnswerHardware("fans", " 3 把 ");
        s.AnswerHardware("lights", null);        // null = 跳过，记空串
        s.AnswerHardware("vendor_fan", "   \t "); // 全空白 = 跳过，记空串
        s.AnswerHardware("keyboard", "没有分区（整块同色）");
        s.AnswerHardware("不在问卷里的键", "忽略");

        var answers = s.HardwareAnswers;
        var expectedOrder = AdoptGuide.HardwareQuestions
            .Select(q => q.Id)
            .Where(id => id is "fans" or "lights" or "keyboard" or "vendor_fan" or "gfx")
            .ToList();
        Assert.Equal(expectedOrder, answers.Select(p => p.Key).ToList());

        Assert.Equal("3 把", answers["fans"]!.GetValue<string>());
        Assert.Equal("", answers["lights"]!.GetValue<string>());
        Assert.Equal("没有分区（整块同色）", answers["keyboard"]!.GetValue<string>());
        Assert.Equal("", answers["vendor_fan"]!.GetValue<string>());
        Assert.Equal("3 档（集显 / 混合 / 独显直连）", answers["gfx"]!.GetValue<string>());
        Assert.False(answers.ContainsKey("keyboard_color"));   // 没答的不出现
        Assert.False(answers.ContainsKey("不在问卷里的键"));

        // 快照里的 hardware_answers 与当前答案一致
        var snapAnswers = s.Snapshot()["hardware_answers"]!.AsObject();
        Assert.Equal(answers.ToJsonString(), snapAnswers.ToJsonString());

        // 后答的覆盖先答的
        s.AnswerHardware("gfx", "没有切换");
        Assert.Equal("没有切换", s.HardwareAnswers["gfx"]!.GetValue<string>());

        // Open 新一轮会清掉上一轮的答案
        s.BeginWarmup();
        Assert.Empty(s.HardwareAnswers);
        s.AnswerHardware("gfx", "Warmup 不收");
        Assert.Empty(s.HardwareAnswers);
    }

    [Fact]
    public void BeginHardwareOnly_相位为观察且只显示问卷()
    {
        var s = Observing();
        s.Note(SubPerf);
        s.Mark(false);
        s.AnswerHardware("fans", "3 把");
        s.NoteStage("采样中");
        s.SetWaitingVendor(true);

        var before = DateTimeOffset.Now;
        s.BeginHardwareOnly();
        var after = DateTimeOffset.Now;

        Assert.True(s.Active);
        Assert.Equal(GuidePhase.Observing, s.Phase);
        Assert.InRange(s.Started, before, after);
        Assert.Empty(s.Marks);
        Assert.Empty(s.HardwareAnswers);

        var snap = s.Snapshot();
        Assert.True(snap["active"]!.GetValue<bool>());
        Assert.Equal("observe", snap["phase"]!.GetValue<string>());
        Assert.Null(snap["stage"]);
        Assert.False(snap["waiting_vendor"]!.GetValue<bool>());
        Assert.Equal(-1, snap["remaining"]!.GetValue<int>());
        Assert.Equal(0, snap["index"]!.GetValue<int>());
        Assert.Equal(AdoptGuide.Steps.Count, snap["total"]!.GetValue<int>());
        Assert.True(snap["hardware_only"]!.GetValue<bool>());
        Assert.True(snap["finished"]!.GetValue<bool>());
        Assert.Equal(0, snap["frames"]!.GetValue<int>());
        Assert.Empty(snap["hardware_answers"]!.AsObject());

        var steps = Steps(snap);
        Assert.All(steps, st => Assert.Equal(0, st!["frames"]!.GetValue<int>()));
        Assert.All(steps, st => Assert.False(st!["done"]!.GetValue<bool>()));
        Assert.All(steps, st => Assert.False(st!["skipped"]!.GetValue<bool>()));

        // 问卷轮没有标记可退
        Assert.False(s.Back());

        // 这一轮照旧收问卷
        s.AnswerHardware("fans", " 2 把 ");
        Assert.Equal("2 把", s.HardwareAnswers["fans"]!.GetValue<string>());
        Assert.Equal(s.HardwareAnswers.ToJsonString(),
                     s.Snapshot()["hardware_answers"]!.ToJsonString());

        // 正常 Start 接管后回到步骤模式
        s.Start(DateTimeOffset.Now);
        snap = s.Snapshot();
        Assert.False(snap["hardware_only"]!.GetValue<bool>());
        Assert.False(snap["finished"]!.GetValue<bool>());
        Assert.False(snap["remaining"]!.GetValue<int>() > 0);
    }

    // ================================================================ 倒计时 / End

    [Fact]
    public void SetDeadline后剩余秒数按截止时刻计算且不报负数()
    {
        var s = Observing();

        s.SetDeadline(DateTimeOffset.UtcNow.AddSeconds(90));
        var remaining = s.Snapshot()["remaining"]!.GetValue<int>();
        Assert.InRange(remaining, 85, 90);

        s.SetDeadline(DateTimeOffset.UtcNow.AddSeconds(30));
        Assert.InRange(s.Snapshot()["remaining"]!.GetValue<int>(), 27, 30);

        // 已经过期：落到 0，不报负数
        s.SetDeadline(DateTimeOffset.UtcNow.AddSeconds(-5));
        Assert.Equal(0, s.Snapshot()["remaining"]!.GetValue<int>());

        // 延长后再交一次，按新截止时刻算
        s.SetDeadline(DateTimeOffset.UtcNow.AddSeconds(120));
        Assert.InRange(s.Snapshot()["remaining"]!.GetValue<int>(), 115, 120);

        // 没在观察（结束）就不报剩余时间
        s.End();
        Assert.Equal(-1, s.Snapshot()["remaining"]!.GetValue<int>());
    }

    [Fact]
    public void End后回到idle并停止计数与标记()
    {
        var s = Observing();
        s.Note(SubPerf);
        s.Note(SubPerf);
        Assert.False(s.Mark(false));
        s.AnswerHardware("fans", "3 把");
        s.SetDeadline(DateTimeOffset.UtcNow.AddSeconds(60));
        s.NoteStage("x");
        s.SetWaitingVendor(true);

        s.End();

        Assert.False(s.Active);
        Assert.Equal(GuidePhase.Idle, s.Phase);
        Assert.False(s.Mark(false));
        Assert.False(s.Mark(true));
        Assert.False(s.Back());
        Assert.Single(s.Marks);

        // End 之后 Note 不再计数，AnswerHardware 不再接收
        s.Note(SubPerf);
        s.AnswerHardware("gfx", "结束之后不收");
        Assert.False(s.HardwareAnswers.ContainsKey("gfx"));
        Assert.Equal("3 把", s.HardwareAnswers["fans"]!.GetValue<string>());

        var snap = s.Snapshot();
        Assert.False(snap["active"]!.GetValue<bool>());
        Assert.Equal("idle", snap["phase"]!.GetValue<string>());
        Assert.Null(snap["stage"]);
        Assert.False(snap["waiting_vendor"]!.GetValue<bool>());
        Assert.Equal(-1, snap["remaining"]!.GetValue<int>());
        Assert.False(snap["hardware_only"]!.GetValue<bool>());
        Assert.False(snap["finished"]!.GetValue<bool>());
        Assert.Null(snap["title"]);
        Assert.Null(snap["hint"]);
        Assert.Equal(0, snap["frames"]!.GetValue<int>());
        Assert.Equal(2, Steps(snap)[0]!["frames"]!.GetValue<int>());
        Assert.True(Steps(snap)[0]!["done"]!.GetValue<bool>());
        Assert.All(Steps(snap), st => Assert.False(st!["current"]!.GetValue<bool>()));
    }
}
