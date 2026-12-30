using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// CPU 调校的启动 / 唤醒 / 切套共用入口：用假硬件验证顺序与写入边界。
/// 假宿主只记调用，不碰任何 MSR / EC；顺序错了、总开关漏闸、旧欠压被重放回来都会挂。
/// </summary>
public sealed class CpuTuningSequenceTests
{
    private sealed class FakeHost : ICpuTuningHost
    {
        public readonly List<string> Calls = [];
        public bool IsAmd { get; set; }
        public bool Enabled { get; set; } = true;
        public bool WriteAllowed { get; set; } = true;
        public string ActiveKey { get; set; } = "c1";
        public CpuProfile? Intel { get; set; }
        public AmdCpuProfile? Amd { get; set; }
        public CpuTuningPlan? LastPlan { get; private set; }
        public bool WriteOk { get; set; } = true;
        public bool BlockWrite { get; set; }
        public int MaxConcurrent { get; private set; }
        private int _concurrent;
        private string? _applied;

        public CpuProfile? IntelProfile(string key) { Calls.Add("intel-plan"); return Intel; }
        public AmdCpuProfile? AmdProfile(string key) { Calls.Add("amd-plan"); return Amd; }
        public bool AlreadyApplied(string key) => _applied == key;

        public void MarkApplied(string key)
        {
            Calls.Add("mark");
            _applied = key.Length > 0 ? key : null;
        }

        public void MarkFailed(string error) => Calls.Add("failed:" + error);
        public void CaptureFirmwareBaseline() => Calls.Add("baseline");
        public void SettleUnconfirmedWrite() => Calls.Add("settle");
        public void MigrateConfiguration() => Calls.Add("migrate");
        public void ResetAfterWake() => Calls.Add("reset");
        public void OnDisabledTick() => Calls.Add("disabled-tick");

        public bool Write(CpuTuningPlan plan)
        {
            var now = Interlocked.Increment(ref _concurrent);
            if (now > MaxConcurrent) MaxConcurrent = now;
            if (BlockWrite) Thread.Sleep(40);
            Calls.Add("write");
            LastPlan = plan;
            Interlocked.Decrement(ref _concurrent);
            return WriteOk;
        }
    }

    private static CpuTuningSequence New(ICpuTuningHost host) => new(host, () => 0);

    [Fact]
    public void 准备三步严格排在首次写入之前且只做一次()
    {
        var host = new FakeHost { Intel = new CpuProfile(110, 157, -50) };
        var seq = New(host);
        Assert.True(seq.Prepare());

        Assert.Equal(CpuTuningResult.Applied, seq.Apply(CpuTuningTrigger.Boot));

        Assert.True(host.Calls.IndexOf("baseline") >= 0);
        Assert.True(host.Calls.IndexOf("baseline") < host.Calls.IndexOf("settle"));
        Assert.True(host.Calls.IndexOf("settle") < host.Calls.IndexOf("migrate"));
        Assert.True(host.Calls.IndexOf("migrate") < host.Calls.FindIndex(c => c == "write"));

        seq.Apply(CpuTuningTrigger.Boot);
        seq.Apply(CpuTuningTrigger.Tick);
        seq.Apply(CpuTuningTrigger.Wake);
        Assert.Equal(1, host.Calls.Count(c => c == "baseline"));
        Assert.Equal(1, host.Calls.Count(c => c == "settle"));
        Assert.Equal(1, host.Calls.Count(c => c == "migrate"));
        Assert.True(seq.Prepared);
    }

    [Fact]
    public void 没走准备阶段时采样拍不写硬件()
    {
        var host = new FakeHost { Intel = new CpuProfile(110, 157, -100) };
        var seq = New(host);

        Assert.Equal(CpuTuningResult.NotPrepared, seq.Apply(CpuTuningTrigger.Tick));
        Assert.Equal(CpuTuningResult.NotPrepared, seq.Apply(CpuTuningTrigger.Boot));
        Assert.DoesNotContain(host.Calls, c => c == "baseline" || c.StartsWith("write", StringComparison.Ordinal));
    }

    [Fact]
    public void 总开关关闭时四条入口都不写硬件()
    {
        var host = new FakeHost { Intel = new CpuProfile(110, 157, -100), Enabled = false };
        var seq = New(host);
        Assert.True(seq.Prepare());

        foreach (var trigger in new[]
                 {
                     CpuTuningTrigger.Boot, CpuTuningTrigger.Wake,
                     CpuTuningTrigger.Switch, CpuTuningTrigger.Tick,
                 })
            Assert.Equal(CpuTuningResult.Disabled, seq.Apply(trigger));

        Assert.DoesNotContain(host.Calls, c => c.StartsWith("write", StringComparison.Ordinal));
        Assert.Null(host.LastPlan);
    }

    [Fact]
    public void 欠压切到不偏移后开机和唤醒都跳过该电压域()
    {
        var host = new FakeHost
        {
            Intel = new CpuProfile(110, 157, -100, -50, null, null, null, null),
        };
        var seq = New(host);
        Assert.True(seq.Prepare());

        Assert.Equal(CpuTuningResult.Applied, seq.Apply(CpuTuningTrigger.Boot));
        Assert.Contains(host.LastPlan!.Voltages,
            w => w.Plane == CpuVoltagePlane.Core && w.MilliVolts == -100);

        // 切到「不偏移」：旧日志里那笔 -100 仍留在 committed 里，不能被重放回来。
        host.Intel = new CpuProfile(110, 157, 0, -50, null, null, null, null);
        Assert.Equal(CpuTuningResult.Applied, seq.Apply(CpuTuningTrigger.Switch));
        Assert.DoesNotContain(host.LastPlan!.Voltages, w => w.Plane == CpuVoltagePlane.Core);
        Assert.Contains(CpuVoltagePlane.Core, host.LastPlan.ZeroPlanes);
        Assert.Equal(0, host.LastPlan.RecordMv(CpuVoltagePlane.Core));   // 旧日志同步也记 0

        Assert.Equal(CpuTuningResult.Applied, seq.Apply(CpuTuningTrigger.Wake));
        Assert.DoesNotContain(host.LastPlan!.Voltages, w => w.Plane == CpuVoltagePlane.Core);
        Assert.Equal(0, host.LastPlan.RecordMv(CpuVoltagePlane.Core));
        // 另一路仍是真欠压，不能被「不偏移」连带跳过。
        Assert.Contains(host.LastPlan.Voltages,
            w => w.Plane == CpuVoltagePlane.Cache && w.MilliVolts == -50);
    }

    [Fact]
    public void 全不偏移且无墙的配置不写MSR但仍同步旧日志并标记已套用()
    {
        var host = new FakeHost { Intel = new CpuProfile(null, null, 0, 0, 0, 0, 0, 0) };
        var seq = New(host);
        Assert.True(seq.Prepare());

        var plan = CpuTuningPlan.Build(host.Intel, null, false, enabled: true);
        Assert.False(plan.NeedsMsrWrite);
        Assert.Equal(6, plan.ZeroPlanes.Count);
        Assert.Equal(0, plan.RecordMv(CpuVoltagePlane.Core));

        Assert.Equal(CpuTuningResult.Applied, seq.Apply(CpuTuningTrigger.Switch));
        Assert.Equal(1, host.Calls.Count(c => c == "write"));   // 走 RecordReplay 同步旧日志
        Assert.Equal("mark", host.Calls[^1]);
    }

    [Fact]
    public void 旧日志只在这套配置没存过时兜底()
    {
        var legacy = new CpuPowerValues(110, 157, -100, null, null, null, null, null);
        var migrated = CpuTuningPlan.FromLegacy(legacy);
        Assert.NotNull(migrated);
        var fromJournal = CpuTuningPlan.Build(migrated, null, false, enabled: true);
        Assert.Contains(fromJournal.Voltages,
            w => w.Plane == CpuVoltagePlane.Core && w.MilliVolts == -100);

        // 已经存了「不偏移」⇒ 旧日志的值不再参与，重放跳过这一路。
        var saved = new CpuProfile(110, 157, 0);
        var fromConfig = CpuTuningPlan.Build(saved, null, false, enabled: true);
        Assert.DoesNotContain(fromConfig.Voltages, w => w.Plane == CpuVoltagePlane.Core);
        Assert.Equal(0, fromConfig.RecordMv(CpuVoltagePlane.Core));
    }

    [Fact]
    public void AMD按自身条件写入_没有配置时交回固件默认()
    {
        var host = new FakeHost
        {
            IsAmd = true,
            Amd = new AmdCpuProfile(45, 55, 75),
            WriteAllowed = false,
        };
        var seq = New(host);
        Assert.True(seq.Prepare());

        Assert.Equal(CpuTuningResult.Conflict, seq.Apply(CpuTuningTrigger.Boot));
        Assert.DoesNotContain(host.Calls, c => c.StartsWith("write", StringComparison.Ordinal));

        host.WriteAllowed = true;
        Assert.Equal(CpuTuningResult.Applied, seq.Apply(CpuTuningTrigger.Boot));
        Assert.True(host.LastPlan!.IsAmd);
        Assert.Equal(new AmdCpuProfile(45, 55, 75), host.LastPlan.Amd);

        host.Amd = null;
        Assert.Equal(CpuTuningResult.Applied, seq.Apply(CpuTuningTrigger.Wake));
        Assert.True(host.LastPlan!.ReleaseAmdOverrides);
    }

    [Fact]
    public async Task 开机唤醒切套与采样兜底共用一把串行锁()
    {
        var host = new FakeHost { Intel = new CpuProfile(110, 157, -50), BlockWrite = true };
        var seq = New(host);
        Assert.True(seq.Prepare());

        var tasks = Enumerable.Range(0, 8)
            .Select(i => Task.Run(() => seq.Apply(i % 2 == 0
                ? CpuTuningTrigger.Wake
                : CpuTuningTrigger.Switch)))
            .ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(1, host.MaxConcurrent);
        Assert.Equal(8, host.Calls.Count(c => c == "write"));
        Assert.Equal(1, host.Calls.Count(c => c == "baseline"));
    }
}
