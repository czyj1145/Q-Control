using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>
/// 循环重启断路器的账本判定。核心是四条：
///   ① 异常结束（没正常退出 + 心跳新鲜 + 确实是重启后的启动）才连击 +1；
///   ② 正常退出清零；③ 自救 / 手动重启程序（机器没重启）不动账；
///   ④ 心跳太旧的异常结束不往连击上记 —— 循环重启的特征是间隔只有几分钟。
/// 账本文件读不了 / 写不了必须不影响调用方。
/// </summary>
public sealed class BootGuardTests
{
    private static readonly DateTimeOffset T0 = new(2027, 1, 2, 20, 0, 0, TimeSpan.FromHours(8));

    private static string TempPath() =>
        Path.Combine(Path.GetTempPath(), "qcontrol-bootguard-" + Guid.NewGuid().ToString("N") + ".json");

    private static void Cleanup(string p)
    {
        try { if (File.Exists(p)) File.Delete(p); } catch { }
        try { foreach (var f in Directory.GetFiles(Path.GetDirectoryName(p)!, Path.GetFileName(p) + ".*.tmp")) File.Delete(f); } catch { }
    }

    private static BootGuard Guard(string p, DateTimeOffset now, TimeSpan uptime) =>
        new(p, () => now, () => uptime);

    [Fact]
    public void 第一次开机没有任何账_连击为零()
    {
        var p = TempPath();
        try
        {
            var s = Guard(p, T0, TimeSpan.FromSeconds(30)).StartSession(freshBoot: true);
            Assert.Equal(0, s.AbnormalStreak);
            Assert.False(s.SafeMode);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 上次没正常退出且心跳新鲜_连击加一()
    {
        var p = TempPath();
        try
        {
            // 会话 A：开机记账 → 跑了几分钟 → 整机断电（没机会 MarkCleanExit）
            var g1 = Guard(p, T0, TimeSpan.FromSeconds(30));
            g1.StartSession(freshBoot: true);
            g1.MarkHeartbeat();                       // T0 时刻的心跳
            // 会话 B：2 分钟后整机重启回来（开机时长 30 秒 = 真重启）
            var g2 = Guard(p, T0.AddMinutes(2), TimeSpan.FromSeconds(30));
            var s2 = g2.StartSession(freshBoot: true);
            Assert.Equal(1, s2.AbnormalStreak);
            Assert.False(s2.SafeMode);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 连续三次异常结束_进入安全模式()
    {
        var p = TempPath();
        try
        {
            var t = T0;
            var g = Guard(p, t, TimeSpan.FromSeconds(30));
            g.StartSession(freshBoot: true);
            for (var i = 1; i <= 3; i++)
            {
                t = t.AddMinutes(2);
                g = Guard(p, t, TimeSpan.FromSeconds(30));
                var s = g.StartSession(freshBoot: true);
                Assert.Equal(i, s.AbnormalStreak);
                Assert.Equal(i >= BootGuard.SafeModeStreak, s.SafeMode);
            }
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 正常退出后连击清零()
    {
        var p = TempPath();
        try
        {
            var t = T0;
            var g = Guard(p, t, TimeSpan.FromSeconds(30));
            g.StartSession(freshBoot: true);
            t = t.AddMinutes(2);
            g = Guard(p, t, TimeSpan.FromSeconds(30));
            Assert.Equal(1, g.StartSession(freshBoot: true).AbnormalStreak);
            g.MarkCleanExit();                        // 用户正常退出
            t = t.AddMinutes(30);
            g = Guard(p, t, TimeSpan.FromSeconds(30));
            var s = g.StartSession(freshBoot: true);
            Assert.Equal(0, s.AbnormalStreak);
            Assert.False(s.SafeMode);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 机器没重启的自救重启_不往连击上记()
    {
        var p = TempPath();
        try
        {
            var g1 = Guard(p, T0, TimeSpan.FromSeconds(30));
            g1.StartSession(freshBoot: true);
            g1.MarkHeartbeat();
            // 30 秒后进程自救重启：开机时长已经 3 小时 = 机器没有重启
            var g2 = Guard(p, T0.AddMinutes(30), TimeSpan.FromHours(3));
            var s = g2.StartSession(freshBoot: false);
            Assert.Equal(0, s.AbnormalStreak);
            Assert.False(s.SafeMode);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 心跳太旧的异常结束_从零起算()
    {
        var p = TempPath();
        try
        {
            var g1 = Guard(p, T0, TimeSpan.FromSeconds(30));
            g1.StartSession(freshBoot: true);
            g1.MarkHeartbeat();
            // 三天后再开机（上次也是硬断电）：不像循环重启，不该累计
            var g2 = Guard(p, T0.AddDays(3), TimeSpan.FromSeconds(30));
            var s = g2.StartSession(freshBoot: true);
            Assert.Equal(0, s.AbnormalStreak);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 账本文件损坏时按没有账处理_不抛()
    {
        var p = TempPath();
        try
        {
            File.WriteAllText(p, "{ 这不是 JSON");
            var s = new BootGuard(p, () => T0).StartSession(freshBoot: true);
            Assert.Equal(0, s.AbnormalStreak);
            Assert.False(s.SafeMode);
        }
        finally { Cleanup(p); }
    }

    [Fact]
    public void 心跳随会话推进刷新_断电时刻取最后一次心跳()
    {
        var p = TempPath();
        try
        {
            var t = T0;
            var g = Guard(p, t, TimeSpan.FromSeconds(30));
            g.StartSession(freshBoot: true);
            t = t.AddMinutes(1);
            new BootGuard(p, () => t).MarkHeartbeat();
            t = t.AddMinutes(1);
            new BootGuard(p, () => t).MarkHeartbeat();
            // 断电发生在最后一次心跳（T0+2min）之后不久：2 分钟后重启，心跳距现在 4 分钟，仍新鲜
            var g2 = Guard(p, t.AddMinutes(2), TimeSpan.FromSeconds(30));
            Assert.Equal(1, g2.StartSession(freshBoot: true).AbnormalStreak);
        }
        finally { Cleanup(p); }
    }
}
