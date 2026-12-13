using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>
/// 卡死自救的**节奏裁决**（`state\selfheal.json`）。
///
/// 这段逻辑风险最高：判松了会变成"每几秒重启一次"（比卡死更糟），判紧了就等于没装自救。
/// 所以每一条边界都在这里钉死，别靠真机试。
/// </summary>
public sealed class SelfHealBookTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "qcontrol-selfheal-" + Guid.NewGuid().ToString("N"));

    private static DateTimeOffset At(string localTime)
        => new(DateTime.Parse(localTime, System.Globalization.CultureInfo.InvariantCulture));

    private SelfHealBook Book()
    {
        Directory.CreateDirectory(_dir);
        return SelfHealBook.Open(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { /* 测试清理不抛 */ }
    }

    [Fact]
    public void 没有记录时直接放行()
    {
        var d = Book().Ask(At("2026-12-13 16:00:00"));
        Assert.Equal(HealVerdict.Go, d.Verdict);
        Assert.Equal(0, d.Attempts);
    }

    [Fact]
    public void 第二次也立刻救_第三次才开始退避()
    {
        // 这条是用户明确要求的：第二次卡死也要救，不能因为"刚救过"就放着不动。
        // 语义是"前两次立即、第三次起退避"—— 所以 n=1（第二次）仍是 Go，n=2（第三次）才 Wait。
        var book = Book();
        var t0 = At("2026-12-13 16:00:00");

        book.Note(t0);
        Assert.Equal(HealVerdict.Go, book.Ask(t0.AddMinutes(1)).Verdict);

        book.Note(t0.AddMinutes(1));
        Assert.Equal(HealVerdict.Wait, book.Ask(t0.AddMinutes(2)).Verdict);
        Assert.Equal(HealVerdict.Go, book.Ask(t0.AddMinutes(11)).Verdict);
    }

    [Fact]
    public void 第三次要等十分钟()
    {
        var book = Book();
        var t0 = At("2026-12-13 16:00:00");
        book.Note(t0);
        book.Note(t0.AddMinutes(1));

        var five = book.Ask(t0.AddMinutes(6));
        Assert.Equal(HealVerdict.Wait, five.Verdict);
        Assert.Equal(5, Math.Ceiling(five.WaitFor.TotalMinutes));

        // 到点就放行（10 分钟退避）
        Assert.Equal(HealVerdict.Go, book.Ask(t0.AddMinutes(11)).Verdict);
    }

    [Fact]
    public void 第四次等二十分钟_第五次起封顶三十分钟()
    {
        var book = Book();
        var t0 = At("2026-12-13 16:00:00");
        book.Note(t0);
        book.Note(t0.AddMinutes(1));
        book.Note(t0.AddMinutes(11));      // 第 3 次（10 分钟退避后）

        var fourth = book.Ask(t0.AddMinutes(12));
        Assert.Equal(HealVerdict.Wait, fourth.Verdict);
        Assert.Equal(19, Math.Ceiling(fourth.WaitFor.TotalMinutes));

        // 第 5 次起固定 30 分钟（不再翻倍）
        book.Note(t0.AddMinutes(31));
        var fifth = book.Ask(t0.AddMinutes(32));
        Assert.Equal(HealVerdict.Wait, fifth.Verdict);
        Assert.Equal(29, Math.Ceiling(fifth.WaitFor.TotalMinutes));
    }

    [Fact]
    public void 一小时内第六次就停手()
    {
        var book = Book();
        var t0 = At("2026-12-13 16:00:00");
        for (var i = 0; i < SelfHealBook.MaxAttemptsPerHour; i++) book.Note(t0.AddMinutes(i));

        var d = book.Ask(t0.AddMinutes(30));
        Assert.Equal(HealVerdict.Stop, d.Verdict);
        Assert.Equal(SelfHealBook.MaxAttemptsPerHour, d.Attempts);
    }

    [Fact]
    public void 超过一小时的旧记录不再计数()
    {
        var book = Book();
        var t0 = At("2026-12-13 16:00:00");
        for (var i = 0; i < SelfHealBook.MaxAttemptsPerHour; i++) book.Note(t0.AddMinutes(i));

        // 一小时零一分钟之后：窗口里只剩最近那几条（按一条一小时算，全都在窗口外）
        var d = book.Ask(t0.AddHours(1).AddMinutes(10));
        Assert.Equal(HealVerdict.Go, d.Verdict);
    }

    [Fact]
    public void 账本坏了按没有记录处理()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "state"));
        File.WriteAllText(Path.Combine(_dir, "state", "selfheal.json"), "{ 这不是 JSON");

        var book = SelfHealBook.Open(_dir);
        // 宁可多救一次，也不能因为账本坏了就看着程序卡死不动
        Assert.Equal(HealVerdict.Go, book.Ask(At("2026-12-13 16:00:00")).Verdict);
        Assert.True(book.ReadWanted(fallback: true));
    }

    [Fact]
    public void wanted_能落盘并被读回()
    {
        var book = Book();
        Assert.False(book.ReadWanted(fallback: false));   // 还没写过

        book.WriteWanted(true);
        Assert.True(SelfHealBook.Open(_dir).ReadWanted(fallback: false));

        book.WriteWanted(false);
        Assert.False(SelfHealBook.Open(_dir).ReadWanted(fallback: true));
    }

    [Fact]
    public void 记录自救不会把_wanted_翻成假()
    {
        var book = Book();
        book.WriteWanted(true);
        book.Note(At("2026-12-13 16:00:00"));
        Assert.True(SelfHealBook.Open(_dir).ReadWanted(fallback: false));
    }

    [Fact]
    public void 两个执行者同时记账不互相覆盖()
    {
        // 常驻实例（Note）与看护任务（AllowLog）共用这一份文件。读—改—写若不串行，
        // 后写回去的那份会带着对方写之前的旧记录 ⇒ 自救次数被抹掉，退避失效。
        var resident = Book();
        var watchdog = SelfHealBook.Open(_dir);             // 模拟另一个进程里的那份实例
        // 生产里 Note 的时间来自 Now（单调递增）；测试并发时统一用同一拍，避免乱序时间
        // 被 Recent() 当作"未来样本"剔除 —— 那测的是乱序，不是并发。
        var t0 = At("2026-12-13 16:00:00");
        const int Writes = 6;

        Parallel.For(0, Writes * 2, i =>
        {
            if (i % 2 == 0) resident.Note(t0);
            else watchdog.AllowLog("wait", t0.AddSeconds(10));
        });

        var reopened = SelfHealBook.Open(_dir);
        // ⚠️ 用带内容的断言：这条在**全量并发跑**时偶发多记一条（单独跑永远过），
        //    失败时得能看见账本里到底写了什么 —— 是重复时刻还是别人写的，别靠猜。
        var counted = reopened.RecentCount(t0.AddMinutes(30));
        Assert.True(counted == Writes,
            $"并发记账条数不对：期望 {Writes}，实际 {counted}。账本："
            + File.ReadAllText(Path.Combine(_dir, "state", "selfheal.json")));
        Assert.True(reopened.ReadWanted(fallback: false));  // Note 写下的 wanted 不能被日志节流盖掉

        var stateDir = Path.Combine(_dir, "state");
        Assert.Empty(Directory.EnumerateFiles(stateDir, "selfheal.json.*.tmp"));
    }

    [Fact]
    public void 并发记账后账本仍是完整JSON()
    {
        var a = Book();
        var b = SelfHealBook.Open(_dir);
        var t0 = At("2026-12-13 16:00:00");

        Parallel.For(0, 40, i =>
        {
            var book = i % 2 == 0 ? a : b;
            book.Note(t0.AddSeconds(i));
            book.WriteWanted(i % 3 != 0);
        });

        var path = Path.Combine(_dir, "state", "selfheal.json");
        using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
        Assert.True(doc.RootElement.TryGetProperty("times", out var arr));
        Assert.NotEmpty(arr.EnumerateArray());
    }

    [Fact]
    public void 同类提示三十分钟内只写一行_换了类别立刻写()
    {
        var book = Book();
        var t0 = At("2026-12-13 16:00:00");

        Assert.True(book.AllowLog("wait", t0));
        Assert.False(book.AllowLog("wait", t0.AddMinutes(10)));    // 还在 30 分钟窗口里
        Assert.True(book.AllowLog("stop", t0.AddMinutes(11)));      // 换了一类：允许
        Assert.True(book.AllowLog("wait", t0.AddMinutes(40)));      // 窗口过了：允许
    }
}
