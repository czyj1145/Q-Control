using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 功耗设定的两阶段提交日志（`cpu-power.json`）。
///
/// 现场形态：欠压压过头会**当场蓝屏**，而现在的重放逻辑会把同一套值在重启后再写一遍 ——
/// 用户连打开界面的机会都没有。用例围着"能不能真的回退"写：
///   ① 写之前必须先把上一份抄下来（prev）；
///   ② 连续改多次，prev 仍是"这串改动之前"那份，不是中间值；
///   ③ 提交之后 prev 必须消失（否则下次会回退到一个更旧的状态）；
///   ④ 没 pending 时绝不回退（正常重启不能被当成崩溃）。
/// </summary>
public sealed class CpuPowerJournalTests
{
    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), "qcontrol-journal-" + Guid.NewGuid().ToString("N") + ".json");

    private static void Cleanup(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 测试清理，失败不影响结论 */ }
        try { if (File.Exists(path + ".tmp")) File.Delete(path + ".tmp"); } catch { }
    }

    private static readonly DateTimeOffset T0 = new(2026, 12, 2, 19, 0, 0, TimeSpan.FromHours(8));

    [Fact]
    public void 首次写入会记下待确认_并且没有上一份()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);

            // 第一次写入：先记账（prev 是"什么都没设"），再写值
            Assert.True(j.BeginChange(1000, T0));
            Assert.True(j.Pending);
            j.SetValues(new CpuPowerValues(110, 157, null, null, null, null, null, null));

            var rollback = j.RollbackPending(T0);
            Assert.NotNull(rollback);
            Assert.Equal(110, rollback!.Value.Pl1W);          // 被放弃的那份
            Assert.True(j.Committed.IsEmpty);                 // 上一份是"什么都没设"
            Assert.False(j.Pending);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 连续改多次只保留最初那份prev()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            // 已确认的稳定值：55 W / -100 mV
            j.SetValues(new CpuPowerValues(55, 157, -100, null, null, null, null, null));

            // 第一笔改动：65 W
            j.BeginChange(1000, T0);
            j.SetValues(new CpuPowerValues(65, 157, -100, null, null, null, null, null));

            // 第二笔（还在 pending 里）：75 W 再压到 -150
            j.BeginChange(1005, T0.AddSeconds(5));
            j.SetValues(new CpuPowerValues(75, 157, -150, null, null, null, null, null));

            var rollback = j.RollbackPending(T0.AddSeconds(6));
            Assert.Equal(75, rollback!.Value.Pl1W);           // 放弃的是最后一笔
            Assert.Equal(55, j.Committed.Pl1W);               // 回到"这串改动之前"
            Assert.Equal(-100, j.Committed.CoreMv);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 提交之后不留prev_再回退不该动()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.SetValues(new CpuPowerValues(55, 157, null, null, null, null, null, null));
            j.BeginChange(1000, T0);
            j.SetValues(new CpuPowerValues(70, 157, null, null, null, null, null, null));

            var raw = JsonNode.Parse(File.ReadAllText(p))!;
            Assert.True(raw["prev"] is JsonObject);

            Assert.True(j.Commit());
            Assert.False(j.Pending);
            Assert.Null(JsonNode.Parse(File.ReadAllText(p))!["prev"]);
            Assert.Equal(70, j.Committed.Pl1W);
            Assert.Null(j.RollbackPending(T0));              // 没有 pending ⇒ 什么都不做
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 放弃这一笔会把值退回上一份()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.SetValues(new CpuPowerValues(55, 157, -100, null, null, null, null, null));

            j.BeginChange(1000, T0);
            j.SetValues(new CpuPowerValues(99, 157, -150, null, null, null, null, null));
            j.Cancel();

            Assert.False(j.Pending);
            Assert.Equal(55, j.Committed.Pl1W);
            Assert.Equal(-100, j.Committed.CoreMv);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 提交倒计时按稳定秒数算()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p) { StableSeconds = 60 };
            j.BeginChange(1000, T0);

            Assert.Equal(40, j.RetryIn(1020));
            Assert.Equal(0, j.RetryIn(1100));
            Assert.True(j.Pending);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 文件坏了当作没设过_绝不抛()
    {
        var p = TempPath();
        try
        {
            File.WriteAllText(p, "{ 这不是 JSON");
            var j = new CpuPowerJournal(p);

            Assert.False(j.Pending);
            Assert.True(j.Committed.IsEmpty);
            Assert.Null(j.RollbackPending(T0));
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 换一个实例读同一份文件_值不丢()
    {
        var p = TempPath();
        try
        {
            var a = new CpuPowerJournal(p);
            a.SetValues(new CpuPowerValues(60, 157, -80, 0, null, null, null, null));
            a.BeginChange(1000, T0);

            var b = new CpuPowerJournal(p);
            Assert.True(b.Pending);
            Assert.Equal(60, b.Committed.Pl1W);
            Assert.Equal(-80, b.Committed.CoreMv);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 只改墙时电压保持原样()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.SetValues(new CpuPowerValues(55, 157, -100, null, null, null, null, null));

            // 只更新墙（PowerPlans 是分开两次 Save 的）
            var cur = j.Committed;
            j.SetValues(cur with { Pl1W = 90 });

            Assert.Equal(90, j.Committed.Pl1W);
            Assert.Equal(-100, j.Committed.CoreMv);        // 电压不能被"只改墙"抹掉
        }
        finally { Cleanup(p); }
    }

    // ---------------------------------------------------------------- 跨重启的判定
    //
    // 2026-12-06 用户反馈"重启后 CPU 配置会被自动关掉"：改完设置 60 秒内重启，
    // pending 还没提交；关机时进程被系统直接终止，Dispose 里的提交跑不到。
    // 一律按崩溃回退 ⇒ 每次"改完就重启"都会关掉 CPU 调校。

    [Fact]
    public void 跨重启且没有崩溃证据_按正常关机提交()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.SetValues(new CpuPowerValues(55, 157, -100, null, null, null, null, null));

            // 改到 110 W / -150 mV，还没到 60 秒就被关机
            j.BeginChange(1000, T0, bootSkewMs: 111_000);
            j.SetValues(new CpuPowerValues(110, 157, -150, null, null, null, null, null));

            var r = j.Settle(sameBoot: false, crashEvidence: false, T0.AddSeconds(10));

            Assert.Equal(PendingOutcome.Kept, r.Outcome);
            Assert.Equal(110, j.Committed.Pl1W);              // 用户设的值留着
            Assert.Equal(-150, j.Committed.CoreMv);
            Assert.False(j.Pending);
            Assert.Null(JsonNode.Parse(File.ReadAllText(p))!["prev"]);
            Assert.Null(j.LastRollback);                      // 不算回退，不该留下回退记录
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 跨重启但有蓝屏证据_仍然回退()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.SetValues(new CpuPowerValues(55, 157, -100, null, null, null, null, null));

            j.BeginChange(1000, T0, bootSkewMs: 111_000);
            j.SetValues(new CpuPowerValues(110, 157, -150, null, null, null, null, null));

            var r = j.Settle(sameBoot: false, crashEvidence: true, T0.AddSeconds(10));

            Assert.Equal(PendingOutcome.RolledBack, r.Outcome);
            Assert.Equal(110, r.Abandoned.Pl1W);              // 放弃的是那笔新值
            Assert.Equal(55, j.Committed.Pl1W);               // 回到已确认的那份
            Assert.False(j.Pending);
            Assert.NotNull(j.LastRollback);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 同一次开机内被强杀_没有崩溃证据也回退()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.SetValues(new CpuPowerValues(55, 157, -100, null, null, null, null, null));

            j.BeginChange(1000, T0, bootSkewMs: 111_000);
            j.SetValues(new CpuPowerValues(110, 157, -150, null, null, null, null, null));

            // 系统没重启（boot 没变）却被 taskkill：MSR 还带着可疑值，必须回退
            var r = j.Settle(sameBoot: true, crashEvidence: false, T0.AddSeconds(10));

            Assert.Equal(PendingOutcome.RolledBack, r.Outcome);
            Assert.Equal(55, j.Committed.Pl1W);
            Assert.Equal(-100, j.Committed.CoreMv);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void pending记下这次开机的标识_提交后清掉()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.BeginChange(1000, T0, bootSkewMs: 1_796_409_499_699);
            Assert.Equal(1_796_409_499_699, j.PendingBootSkew);

            j.Commit();
            Assert.Null(j.PendingBootSkew);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 老文件没有开机标识_读出来是null()
    {
        var p = TempPath();
        try
        {
            File.WriteAllText(p, """{"pending":true,"pending_ts":1000,"pl1_w":110,"pl2_w":157}""");
            var j = new CpuPowerJournal(p);

            Assert.True(j.Pending);
            Assert.Null(j.PendingBootSkew);                   // 老版本没记 ⇒ 调用方按"同一次开机"保守处理
        }
        finally { Cleanup(p); }
    }

    // ---------------------------------------------------------------- AMD 三项（SPL / sPPT / fPPT）

    [Fact]
    public void AMD首次写入回滚后回到未配置()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            Assert.True(j.BeginChange(1000, T0));
            j.SetAmd(45, 55, 75);

            var abandoned = j.RollbackPending(T0);
            Assert.NotNull(abandoned);
            Assert.Equal(45, abandoned!.Value.SplW);
            Assert.Equal(55, abandoned.Value.SpptW);
            Assert.Equal(75, abandoned.Value.FpptW);
            Assert.True(j.Committed.IsEmpty);                 // 上一份是未配置 ⇒ 交回固件默认
            Assert.False(j.Pending);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void AMD连续修改回滚回到最初那份prev()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.SetAmd(55, 65, 102);

            j.BeginChange(1000, T0);
            j.SetAmd(45, 55, 75);
            j.BeginChange(1005, T0.AddSeconds(5));
            j.SetAmd(40, 50, 70);

            var abandoned = j.RollbackPending(T0.AddSeconds(6));
            Assert.Equal(40, abandoned!.Value.SplW);
            Assert.Equal(50, abandoned.Value.SpptW);
            Assert.Equal(70, abandoned.Value.FpptW);
            Assert.Equal(55, j.Committed.SplW);
            Assert.Equal(65, j.Committed.SpptW);
            Assert.Equal(102, j.Committed.FpptW);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void AMD跨重启正常关机保留新值()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.SetAmd(55, 65, 102);

            j.BeginChange(1000, T0, bootSkewMs: 111_000);
            j.SetAmd(45, 55, 75);

            var r = j.Settle(sameBoot: false, crashEvidence: false, T0.AddSeconds(10));
            Assert.Equal(PendingOutcome.Kept, r.Outcome);
            Assert.Equal(45, j.Committed.SplW);
            Assert.Equal(55, j.Committed.SpptW);
            Assert.Equal(75, j.Committed.FpptW);
            Assert.False(j.Pending);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void AMD跨重启有蓝屏证据仍然回退()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.SetAmd(55, 65, 102);

            j.BeginChange(1000, T0, bootSkewMs: 111_000);
            j.SetAmd(45, 55, 75);

            var r = j.Settle(sameBoot: false, crashEvidence: true, T0.AddSeconds(10));
            Assert.Equal(PendingOutcome.RolledBack, r.Outcome);
            Assert.Equal(45, r.Abandoned.SplW);
            Assert.Equal(55, j.Committed.SplW);
            Assert.Equal(65, j.Committed.SpptW);
            Assert.Equal(102, j.Committed.FpptW);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void SetAmd清空只清AMD三项_保留Intel字段()
    {
        var p = TempPath();
        try
        {
            var j = new CpuPowerJournal(p);
            j.SetValues(new CpuPowerValues(55, 157, -100, null, null, null, null, null));
            j.SetAmd(45, 55, 75);
            Assert.Equal(45, j.Committed.SplW);

            j.SetAmd(null, null, null);
            Assert.Null(j.Committed.SplW);
            Assert.Null(j.Committed.SpptW);
            Assert.Null(j.Committed.FpptW);
            Assert.Equal(55, j.Committed.Pl1W);               // Intel 字段不被清掉
            Assert.Equal(-100, j.Committed.CoreMv);
            Assert.Null(JsonNode.Parse(File.ReadAllText(p))!["spl_w"]);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 已确认记录有无负偏移用于切套清残留判断()
    {
        Assert.False(CpuPowerValues.Empty.HasNegativeVoltages);
        Assert.False(new CpuPowerValues(110, 157, null, null, null, null, null, null).HasNegativeVoltages);
        Assert.False(new CpuPowerValues(110, 157, 0, 0, 0, 0, 0, 0).HasNegativeVoltages);
        Assert.True(new CpuPowerValues(110, 157, -100, null, null, null, null, null).HasNegativeVoltages);
        // 负值不在 Core 也算：清残留六路都要核对，快速判据任一路负值即成立
        Assert.True(new CpuPowerValues(null, null, null, null, null, null, -24, null).HasNegativeVoltages);
    }
}
