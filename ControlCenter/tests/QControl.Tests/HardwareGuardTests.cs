using System.Text.Json.Nodes;
using QControl.Core.Ec;
using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>
/// 硬件防护（纯逻辑：不碰硬件、不 Sleep —— 时间由用例直接喂）。
///
/// 用例围着四条必须成立的性质写：
///   ① **不误报**：瞬时尖峰、单次被拒、用户自己关掉权限，都不该变成告警；
///   ② **不丢报**：真的持续过热 / EC 断了 / 写命令失控，必须报出来；
///   ③ **不刷屏**：同一件事在一段里只记一条，恢复要连续成立（迟滞）；
///   ④ **不乱拦**：写入护栏只在写命令失控时拦，正常操作一个字都不碰。
/// </summary>
public sealed class HardwareGuardTests
{
    // ================================================================ 工具

    private static GuardSample S(
        double? cpu = null, double? gpu = null,
        bool ecOpen = false, bool stuck = false,
        bool allowed = true, bool admin = true,
        int denied = 0, bool storm = false, int blocks = 0,
        string? tempBad = null)
        => new(cpu, gpu, 2000, 2000, ecOpen, ecoError, stuck, "hot", 1, allowed, admin, denied, storm, blocks,
               null, tempBad);

    private const string? ecoError = null;

    private static GuardWatch Make(out GuardPolicy p)
    {
        p = GuardPolicy.CreateDefault();
        return new GuardWatch { Policy = p };
    }

    /// <summary>连续喂同一样本 <paramref name="seconds"/> 秒（每 0.5 秒一拍）。</summary>
    private static GuardSnapshot Feed(GuardWatch w, double from, double seconds, GuardSample s)
    {
        var raised = new List<GuardAlert>();
        var cleared = new List<string>();
        GuardSnapshot last = GuardSnapshot.Empty;
        for (var t = from; t <= from + seconds + 1e-9; t += 0.5)
        {
            last = w.Update(t, s);
            raised.AddRange(last.Raised);
            cleared.AddRange(last.Cleared);
        }
        return new GuardSnapshot(last.Active, raised, cleared, last.Highest);
    }

    // ================================================================ 策略

    [Fact]
    public void 没有配置时用默认值()
    {
        var p = GuardPolicy.FromJson(null, out var notes);
        Assert.True(p.Enabled);
        Assert.Equal(95, p.CpuWarnC);
        Assert.Equal(100, p.CpuCritC);
        Assert.True(p.StormEnforce);
        Assert.Empty(notes);
    }

    [Fact]
    public void 越界的阈值被钳制并留下说明()
    {
        var cfg = new JsonObject { ["cpu_warn_c"] = 200, ["write_max"] = -5 };
        var p = GuardPolicy.FromJson(cfg, out var notes);

        Assert.Equal(110, p.CpuWarnC);      // 上限 110
        Assert.Equal(5, p.StormMaxWrites);  // 下限 5
        Assert.Contains(notes, n => n.Contains("cpu_warn_c"));
        Assert.Contains(notes, n => n.Contains("write_max"));
    }

    [Fact]
    public void 危险线配反了就地纠正()
    {
        var cfg = new JsonObject { ["cpu_warn_c"] = 95, ["cpu_crit_c"] = 80 };
        var p = GuardPolicy.FromJson(cfg, out var notes);

        Assert.True(p.CpuCritC > p.CpuWarnC);
        Assert.Contains(notes, n => n.Contains("cpu_crit_c"));
    }

    [Fact]
    public void 非数字的键保持默认并说明()
    {
        var cfg = new JsonObject { ["gpu_warn_c"] = "很热" };
        var p = GuardPolicy.FromJson(cfg, out var notes);

        Assert.Equal(85, p.GpuWarnC);
        Assert.Contains(notes, n => n.Contains("gpu_warn_c"));
    }

    [Theory]
    [InlineData("write_max")]
    [InlineData("denied_count")]
    public void 无穷大的整数配置保持默认_不静默钳到下限(string key)
    {
        var cfg = JsonNode.Parse($$"""{"{{key}}":1e999}""")!.AsObject();
        var p = GuardPolicy.FromJson(cfg, out var notes);

        Assert.Equal(key == "write_max" ? 60 : 3,
                     key == "write_max" ? p.StormMaxWrites : p.DeniedWarnCount);
        Assert.Contains(notes, n => n.Contains(key));
    }

    [Theory]
    [InlineData("write_max", 600)]
    [InlineData("denied_count", 100)]
    public void 有限但极大的整数配置钳到上限_不溢出成下限(string key, int hi)
    {
        // 1e300 是有限 double（不是 Infinity），直接 (int)Math.Round 会溢出成 int.MinValue，
        // 再被钳到下限 —— write_max 会从"忽略超大值"变成 5，正常写也会被判熔断。
        var cfg = JsonNode.Parse($$"""{"{{key}}":1e300}""")!.AsObject();
        var p = GuardPolicy.FromJson(cfg, out var notes);

        Assert.Equal(hi, key == "write_max" ? p.StormMaxWrites : p.DeniedWarnCount);
        Assert.Contains(notes, n => n.Contains(key));
    }

    // ================================================================ 温度

    [Fact]
    public void 温度没到线不报()
    {
        var w = Make(out _);
        var r = Feed(w, 0, 60, S(cpu: 80, gpu: 60));

        Assert.Empty(r.Active);
        Assert.Empty(r.Raised);
        Assert.True(r.Ok);
    }

    [Fact]
    public void 瞬时尖峰不报_持续够久才报且只报一次()
    {
        var w = Make(out var p);
        p.WarnSeconds = 10;

        // 只冲了 3 秒：不该报
        var r1 = Feed(w, 0, 3, S(cpu: 97));
        Assert.Empty(r1.Raised);

        // 继续烧到 12 秒：报一条，且再喂 10 秒也不再重复
        var r2 = Feed(w, 3.5, 9, S(cpu: 97));
        Assert.Single(r2.Raised, a => a.Code == GuardCodes.ThermalHigh);

        var r3 = Feed(w, 13, 10, S(cpu: 97));
        Assert.Empty(r3.Raised);
        Assert.Single(r3.Active, a => a.Code == GuardCodes.ThermalHigh);
    }

    [Fact]
    public void 危险温度报危险级且不再重复报高温()
    {
        var w = Make(out var p);
        p.CritSeconds = 2;

        var r = Feed(w, 0, 5, S(cpu: 101));

        Assert.Contains(r.Raised, a => a.Code == GuardCodes.ThermalCritical && a.Severity == GuardSeverity.Critical);
        Assert.DoesNotContain(r.Active, a => a.Code == GuardCodes.ThermalHigh);
        Assert.Equal(GuardSeverity.Critical, r.Highest);
    }

    [Fact]
    public void 危险温度尚未成立时高温告警不能提前退场()
    {
        var w = Make(out var p);
        p.WarnSeconds = 2;
        p.CritSeconds = 4;

        var warm = Feed(w, 0, 3, S(cpu: 97));
        Assert.Contains(warm.Active, a => a.Code == GuardCodes.ThermalHigh);

        // 冲到危险线后要攒满 CritSeconds 才报危险档；这段窗口里高温告警必须继续在，
        // 否则 100 ℃ 以上会出现几秒"一条温度告警都没有"的空窗。
        var rising = Feed(w, 3.5, 2, S(cpu: 101));
        Assert.Contains(rising.Active, a => a.Code == GuardCodes.ThermalHigh);
        Assert.DoesNotContain(rising.Raised, a => a.Code == GuardCodes.ThermalCritical);

        var crit = Feed(w, 6, 2, S(cpu: 101));
        Assert.Contains(crit.Active, a => a.Code == GuardCodes.ThermalCritical);
        Assert.DoesNotContain(crit.Active, a => a.Code == GuardCodes.ThermalHigh);
    }

    [Fact]
    public void 温度回落要连续成立才恢复_迟滞内不算恢复()
    {
        var w = Make(out var p);
        p.WarnSeconds = 2;
        p.ClearSeconds = 6;
        p.HysteresisC = 3;

        var hot = Feed(w, 0, 4, S(cpu: 97));
        Assert.Contains(hot.Active, a => a.Code == GuardCodes.ThermalHigh);

        // 93 ℃ 还在迟滞带里（95 - 3 = 92），仍算不满足？—— 93 > 92 ⇒ 仍满足，不恢复
        var warm = Feed(w, 4.5, 10, S(cpu: 93));
        Assert.Contains(warm.Active, a => a.Code == GuardCodes.ThermalHigh);
        Assert.Empty(warm.Cleared);

        // 掉到 85 ℃ 并稳定 6 秒以上 ⇒ 恢复
        var cool = Feed(w, 15, 12, S(cpu: 85));
        Assert.Empty(cool.Active);
        Assert.Contains(GuardCodes.ThermalHigh, cool.Cleared);
    }

    [Fact]
    public void 越界的温度读数不参与判据()
    {
        var w = Make(out _);
        var r = Feed(w, 0, 30, S(cpu: 0, gpu: 4294967295));

        Assert.Empty(r.Active);
    }

    [Fact]
    public void 越界读数单独报读数不可信_不冒充高温()
    {
        var w = Make(out var p);
        p.WarnSeconds = 6;
        p.ClearSeconds = 4;

        // 越界值照旧不进阈值判据（不误报高温），但"读回一个不可能的数"必须说出来
        var bad = Feed(w, 0, 8, S(cpu: 0, gpu: 4294967295,
                                 tempBad: "CPU 读回 0 ℃、GPU 读回 4294967295 ℃，超出可信范围"));

        var a = Assert.Single(bad.Active);
        Assert.Equal(GuardCodes.TempUnreadable, a.Code);
        Assert.Equal(GuardSeverity.Warn, a.Severity);
        Assert.Contains("4294967295", a.Detail);
        Assert.DoesNotContain(bad.Raised, x => x.Code == GuardCodes.ThermalHigh);
        Assert.DoesNotContain(bad.Raised, x => x.Code == GuardCodes.ThermalCritical);

        // 读数恢复正常并稳定够久 ⇒ 恢复
        var ok = Feed(w, 8.5, 8, S(cpu: 60, gpu: 55));
        Assert.Empty(ok.Active);
        Assert.Contains(GuardCodes.TempUnreadable, ok.Cleared);
    }

    [Fact]
    public void 读数不可信要持续成立才报_瞬时抖动不报()
    {
        var w = Make(out var p);
        p.WarnSeconds = 10;

        var r = Feed(w, 0, 3, S(cpu: 60, tempBad: "CPU 读回 0 ℃"));
        Assert.Empty(r.Raised);
        Assert.Empty(r.Active);
    }

    // ================================================================ 链路 / 风扇

    [Fact]
    public void 断路器断开就报EC无响应()
    {
        var w = Make(out _);
        var s = new GuardSample(null, null, null, null, true, "超时 15 秒", false, null, null, true, true, 0, false, 0);

        var r = w.Update(0, s);
        Assert.Contains(r.Active, a => a.Code == GuardCodes.EcLinkLost);
        Assert.Contains(r.Raised, a => a.Code == GuardCodes.EcLinkLost);
        Assert.Contains("超时", r.Active[0].Detail);
    }

    [Fact]
    public void 风扇卡死抬成告警()
    {
        var w = Make(out _);
        var r = w.Update(0, S(cpu: 90, stuck: true));

        var a = Assert.Single(r.Active);
        Assert.Equal(GuardCodes.FanStuck, a.Code);
        Assert.Contains("CPU 风扇", a.Detail);
    }

    // ================================================================ 写入被拒 / 速率

    [Fact]
    public void 窗口内被拒到次数才报()
    {
        var w = Make(out var p);
        p.DeniedWarnCount = 3;
        p.DeniedWindowSeconds = 60;

        w.Update(0, S(denied: 0));       // 建基线
        var r1 = w.Update(1, S(denied: 2));
        Assert.Empty(r1.Active);          // 才 2 次

        var r2 = w.Update(2, S(denied: 3));
        Assert.Contains(r2.Active, a => a.Code == GuardCodes.WriteDenied);
    }

    [Fact]
    public void 不能写的时候被拒不算告警()
    {
        var w = Make(out var p);
        p.DeniedWarnCount = 1;

        w.Update(0, S(allowed: false, admin: false, denied: 0));
        var r = w.Update(1, S(allowed: false, admin: false, denied: 10));

        Assert.DoesNotContain(r.Active, a => a.Code == GuardCodes.WriteDenied);
    }

    [Fact]
    public void 写入速率熔断抬成告警_恢复后清掉()
    {
        var w = Make(out _);
        var r = w.Update(0, S(storm: true, blocks: 1));

        Assert.Contains(r.Active, a => a.Code == GuardCodes.WriteStorm);
        Assert.Contains(r.Raised, a => a.Code == GuardCodes.WriteStorm);

        // 熔断到点自动恢复 ⇒ 告警也要跟着消失
        var after = Feed(w, 0.5, 12, S());
        Assert.DoesNotContain(after.Active, a => a.Code == GuardCodes.WriteStorm);
        Assert.Contains(GuardCodes.WriteStorm, after.Cleared);
    }

    // ================================================================ 总开关（常开）

    [Fact]
    public void 配置写关总开关也拦不住_并留说明()
    {
        var p = GuardPolicy.FromJson(new JsonObject { ["enabled"] = false }, out var notes);
        Assert.True(p.Enabled);                    // 恒真：谁都关不掉
        Assert.Contains(notes, n => n.Contains("enabled"));

        // 老配置里那句 false 不能让判定器停摆
        var w = new GuardWatch { Policy = p };
        var r = Feed(w, 0, 6, S(cpu: 101));
        Assert.Contains(r.Active, a => a.Code == GuardCodes.ThermalCritical);
    }

    // ================================================================ 写入护栏

    [Fact]
    public void 写入速率护栏只在超限时拦_到点自动恢复()
    {
        var g = new WriteStormGuard { MaxWrites = 5, WindowSeconds = 1, CooldownSeconds = 2 };

        for (var i = 0; i < 5; i++)
            Assert.True(g.Allow(0.0 + i * 0.1));

        Assert.False(g.Allow(1.0));       // 第 6 笔：超限
        Assert.True(g.Tripped(1.0));
        Assert.False(g.Allow(2.0));       // 熔断期
        Assert.True(g.Allow(3.1));        // 冷却 2 秒后自动放行
        Assert.Equal(1, g.Blocks);
    }

    [Fact]
    public void 只告警不拦截时全部放行但仍然记熔断()
    {
        var g = new WriteStormGuard { MaxWrites = 2, WindowSeconds = 1, CooldownSeconds = 5, Enforce = false };

        Assert.True(g.Allow(0));
        Assert.True(g.Allow(0.1));
        Assert.True(g.Allow(0.2));        // 超限，但 Enforce=false ⇒ 放行
        Assert.Equal(1, g.Blocks);
        Assert.True(g.Tripped(0.2));      // 状态仍要如实报
    }

    [Fact]
    public void 只告警不拦截时_冷却期内的写仍要计入窗口()
    {
        var g = new WriteStormGuard { MaxWrites = 2, WindowSeconds = 1, CooldownSeconds = 5, Enforce = false };

        Assert.True(g.Allow(0));
        Assert.True(g.Allow(0.1));
        Assert.True(g.Allow(0.2));        // 第 3 笔：超限，只告警不拦
        Assert.Equal(3, g.CountInWindow(0.2));

        // 冷却期内照样放行，但"统计"不能把这几笔丢了 —— 否则 /api/guard 的窗口计数
        // 与真实写数对不上，排查时看不出写命令还在失控。
        Assert.True(g.Allow(1.0));
        Assert.Equal(4, g.CountInWindow(1.0));
    }

    [Fact]
    public void 窗口外的写不再计入()
    {
        var g = new WriteStormGuard { MaxWrites = 3, WindowSeconds = 2, CooldownSeconds = 1 };

        Assert.True(g.Allow(0));
        Assert.True(g.Allow(0.5));
        Assert.True(g.Allow(5.0));        // 前两笔已滑出窗口
        Assert.True(g.Allow(5.1));
        Assert.True(g.Allow(5.2));        // 窗口里才第 3 笔
        Assert.False(g.Allow(5.3));       // 第 4 笔：超限
    }

    // ================================================================ 禁写名单

    [Fact]
    public void 内置禁写项永远在_配置只能追加()
    {
        var shield = new EcWriteShield();

        Assert.NotNull(shield.DenyReason(0x0400));
        Assert.NotNull(shield.DenyReason(0x0204));
        Assert.Null(shield.DenyReason(0x0205));      // 风扇转速是正常写

        var notes = shield.Reload(["0x0601", "0x0205"]);
        Assert.Empty(notes);
        Assert.NotNull(shield.DenyReason(0x0601));
        Assert.NotNull(shield.DenyReason(0x0205));   // 用户自己列的就算（名字叫"禁写名单"）

        // 清空追加项：内置两条不受影响，追加项立刻放开
        shield.Reload([]);
        Assert.NotNull(shield.DenyReason(0x0400));
        Assert.Null(shield.DenyReason(0x0601));
        Assert.Null(shield.DenyReason(0x0205));
    }

    [Fact]
    public void 禁写名单里写坏的子命令号会被忽略并说明()
    {
        var shield = new EcWriteShield();
        var notes = shield.Reload(["不是命令"]);

        Assert.Single(notes);
        Assert.Contains("不是命令", notes[0]);
    }

    // ================================================================ 告警记录

    [Fact]
    public void 告警记录_未读计数与按代码已读()
    {
        var log = new GuardLog();
        var at = DateTimeOffset.Now;

        log.Add(new GuardAlert(GuardCodes.ThermalHigh, GuardSeverity.Warn, "温度偏高", "CPU 97 ℃", 12), at);
        log.Add(new GuardAlert(GuardCodes.FanStuck, GuardSeverity.Warn, "风扇卡死", "CPU 风扇", 0), at);

        Assert.Equal(2, log.Unacked);
        Assert.Equal(2, log.Total);

        Assert.Equal(1, log.Acknowledge(GuardCodes.FanStuck));
        Assert.Equal(1, log.Unacked);
        Assert.Equal(1, log.Acknowledge(null));      // 只把剩下那一条标掉
        Assert.Equal(0, log.Unacked);
    }

    [Fact]
    public void 告警记录有容量上限_滚出的条数如实报()
    {
        var log = new GuardLog();
        for (var i = 0; i < GuardLog.Capacity + 5; i++)
            log.Add(new GuardAlert(GuardCodes.ThermalHigh, GuardSeverity.Warn, "温度偏高", $"{i}", 0), DateTimeOffset.Now);

        Assert.Equal(GuardLog.Capacity, log.Snapshot().Count);
        Assert.Equal(5, log.Dropped);
        Assert.Equal(GuardLog.Capacity + 5, log.Total);
    }

    [Fact]
    public void 写日志的累计被拒次数不受环形容量影响()
    {
        var log = new EcWriteLog();
        for (var i = 0; i < EcWriteLog.Capacity + 10; i++)
            log.Add(new EcWriteAttempt(DateTimeOffset.Now, 0x0300, EcArgs.Empty,
                i % 2 == 0 ? EcWriteOutcome.Ok : EcWriteOutcome.Denied, "", null));

        Assert.Equal(EcWriteLog.Capacity + 10, log.Total);
        Assert.Equal((EcWriteLog.Capacity + 10) / 2, log.Denied);
    }

    [Fact]
    public void 重置会清掉重复告警的冷却记录()
    {
        var w = Make(out var p);
        p.ClearSeconds = 1;
        p.ReRaiseSeconds = 60;
        var broken = S(ecOpen: true);

        var first = w.Update(0, broken);
        Assert.Contains(first.Raised, a => a.Code == GuardCodes.EcLinkLost);

        var recovered = Feed(w, 2, 1, S());
        Assert.Contains(recovered.Cleared, c => c == GuardCodes.EcLinkLost);

        w.Reset();
        var again = w.Update(4, broken);
        Assert.Contains(again.Raised, a => a.Code == GuardCodes.EcLinkLost);
    }
}
