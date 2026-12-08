using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 「引导原厂」那一段要不要等（纯逻辑：只吃"在跑"与"入口还活着没"两组事实）。
///
/// 要守住的四件事：
///   ① 原厂在跑 ⇒ 不等，直接观察；
///   ② 装了但没跑 ⇒ 请用户打开再等；
///   ③ 没装（入口都没有）⇒ 一个字节都不等 —— 没有写帧可抓，等 90 秒只是卡住；
///   ④ 卸载没删干净（入口还在、exe 没了）⇒ 同样不等，但原因要另说一句。
///
/// ⚠️ 还有一条不对称的规矩：**宁可多等，不可误跳过**。目标路径读不到（任务安全描述符被拒）
///    必须按"还活着"算 —— 判成残留会白丢一次引导（档位 / 分区 / 槽位再也拿不到）。
/// </summary>
public sealed class VendorGuidePlanTests
{
    /// <summary>一台"盘上有这些文件"的机器。Windows 路径不区分大小写，比较也跟着不区分。</summary>
    private static Func<string, bool> Disk(params string[] files)
    {
        var set = new HashSet<string>(files, StringComparer.OrdinalIgnoreCase);
        return set.Contains;
    }

    private const string TaskExe = @"D:\Program Files\NL5\ControlCenter\ControlCenterDaemon.exe";
    private const string SvcExe = @"C:\Program Files\NL5\hkosdservice.exe";

    // ---------------------------------------------------------------- Decide

    [Theory]
    [InlineData(VendorPresence.Installed)]
    [InlineData(VendorPresence.Absent)]
    [InlineData(VendorPresence.Stale)]
    public void 原厂在跑就直接观察(VendorPresence presence)
    {
        // 存在形态不影响：绿色版、手工起的、残留的 daemon 又活了 —— 只要有进程在写就有得抓。
        Assert.Equal(VendorGuideStep.Observe, VendorGuidePlan.Decide(ecAlive: true, presence));
    }

    [Fact]
    public void 装了没跑就请用户打开再等()
    {
        // 抑制过自启的机器也走这一档：抑制只改 Enabled / Start，不删入口。
        Assert.Equal(VendorGuideStep.WaitForUser,
                     VendorGuidePlan.Decide(ecAlive: false, VendorPresence.Installed));
    }

    [Fact]
    public void 没装就不等()
    {
        // 入口一个都没有：永远抓不到写帧，等满 90 秒只是让人以为程序卡住了。
        Assert.Equal(VendorGuideStep.SkipNotInstalled,
                     VendorGuidePlan.Decide(ecAlive: false, VendorPresence.Absent));
    }

    [Fact]
    public void 卸载没删干净也不等()
    {
        // 入口还在、exe 没了：它拉不起任何东西，"请打开原厂"同样是一句做不到的指令。
        Assert.Equal(VendorGuideStep.SkipStaleEntry,
                     VendorGuidePlan.Decide(ecAlive: false, VendorPresence.Stale));
    }

    // ---------------------------------------------------------------- Presence

    [Fact]
    public void 两个入口都没有就是没装()
    {
        Assert.Equal(VendorPresence.Absent,
                     VendorGuidePlan.Presence(false, null, false, null, Disk()));
    }

    [Fact]
    public void 任务的exe还在就算装了()
    {
        Assert.Equal(VendorPresence.Installed,
                     VendorGuidePlan.Presence(true, TaskExe, false, null, Disk(TaskExe)));
    }

    [Fact]
    public void 入口在但exe没了就是残留()
    {
        // 卸载的常见收尾：文件删了、任务没删。任务"存在"这件事本身说明不了任何问题。
        Assert.Equal(VendorPresence.Stale,
                     VendorGuidePlan.Presence(true, TaskExe, false, null, Disk()));
    }

    [Fact]
    public void 一个残留一个活着仍算装了()
    {
        // 只要还有一条入口能拉起原厂，就去请用户打开它 —— 引导比"看起来干净"重要。
        Assert.Equal(VendorPresence.Installed,
                     VendorGuidePlan.Presence(true, TaskExe, true, SvcExe, Disk(SvcExe)));
    }

    [Fact]
    public void 两个入口都残留才算残留()
    {
        Assert.Equal(VendorPresence.Stale,
                     VendorGuidePlan.Presence(true, TaskExe, true, SvcExe, Disk()));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void 目标路径读不到按装了算(string? target)
    {
        // 任务的 Definition 要安全描述符，普通权限可能被拒 —— 那时是"不知道"，不是"没有"。
        // 判错的代价不对称：多等 90 秒只是慢，误判残留会白丢一次引导。
        Assert.Equal(VendorPresence.Installed,
                     VendorGuidePlan.Presence(true, target, false, null, Disk()));
    }

    [Fact]
    public void 文件查询本身出错也不许判死()
    {
        Assert.Equal(VendorPresence.Installed,
                     VendorGuidePlan.Presence(true, TaskExe, false, null,
                         _ => throw new IOException("盘没挂上")));
    }

    // ---------------------------------------------------------------- CleanExePath

    [Fact]
    public void 带引号的ImagePath去掉引号()
    {
        Assert.Equal(SvcExe, VendorGuidePlan.CleanExePath("\"" + SvcExe + "\""));
    }

    [Fact]
    public void 带参数的ImagePath只取到exe()
    {
        Assert.Equal(@"C:\Windows\System32\hkosdservice.exe",
                     VendorGuidePlan.CleanExePath(@"C:\Windows\System32\hkosdservice.exe -k netsvcs"));
    }

    [Fact]
    public void 带空格路径没引号时截到exe为止()
    {
        // 系统服务的 ImagePath 允许不给引号 —— 只靠空格切会把 "C:\Program" 当成路径，
        // 那台装着的机器立刻被判成残留。边界只能是 ".exe"。
        Assert.Equal(SvcExe,
                     VendorGuidePlan.CleanExePath(SvcExe + " -service"));
    }

    [Fact]
    public void 环境变量先展开再判()
    {
        // 不展开的话 File.Exists("%SystemRoot%\...") 永远假 ⇒ 装着的机器被判成残留。
        var got = VendorGuidePlan.CleanExePath(@"%SystemRoot%\System32\hkosdservice.exe");
        Assert.NotNull(got);
        Assert.DoesNotContain('%', got);
        Assert.EndsWith(@"\System32\hkosdservice.exe", got);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public void 空串取不出路径(string? raw)
    {
        Assert.Null(VendorGuidePlan.CleanExePath(raw));
    }

    [Theory]
    [InlineData("ControlCenterDaemon.exe")]          // 本机任务实测就是这个写法（靠 WorkingDirectory）
    [InlineData("hkosdservice.exe -k netsvcs")]
    [InlineData(@"\ControlCenter\ControlCenterDaemon.exe")]   // 只有根、没有盘符，同样判不了
    public void 相对路径当不知道(string raw)
    {
        // 拿相对路径去 File.Exists 永远假，会把装着的机器判成残留（本机 2026-12-08 实测：
        // 任务的 Execute 只有 ControlCenterDaemon.exe，WorkingDirectory 才带目录）。
        // 我们不去拼 WorkingDirectory —— 回 null = 不知道，调用方按活处理。
        Assert.Null(VendorGuidePlan.CleanExePath(raw));
    }

    [Theory]
    [InlineData(@"C:\Program Files\NL5\hkosdservice.exe")]
    [InlineData(@"\\server\share\x.exe")]
    public void 完整路径原样返回(string raw)
    {
        Assert.Equal(raw, VendorGuidePlan.CleanExePath(raw));
    }

    [Fact]
    public void 相对文件名靠工作目录拼成完整路径()
    {
        // 本机任务实测：Execute 只有 ControlCenterDaemon.exe，目录在 WorkingDirectory ——
        // 不拼的话这条入口永远"不知道"，卸载残留就判不出来。
        Assert.Equal(@"C:\Program Files (x86)\NL5\ControlCenter\ControlCenterDaemon.exe",
                     VendorGuidePlan.CombinePath("ControlCenterDaemon.exe",
                                                 @"C:\Program Files (x86)\NL5\ControlCenter"));
    }

    [Fact]
    public void 已经是完整路径就不再拼工作目录()
    {
        Assert.Equal(SvcExe, VendorGuidePlan.CombinePath(SvcExe, @"D:\unrelated"));
    }

    [Theory]
    [InlineData(null, @"C:\X")]
    [InlineData("x.exe", null)]
    [InlineData("x.exe", "")]
    public void 拼不成时原样交出去(string? exe, string? workDir)
    {
        // 原样交出去 = CleanExePath 判成"不知道" = 按活处理，绝不会误判残留。
        Assert.Equal(exe, VendorGuidePlan.CombinePath(exe, workDir));
    }

    // ---------------------------------------------------------------- 文案

    [Fact]
    public void 两种跳过的说明里都点到三样缺的东西()
    {
        // 这三项是"只有看原厂怎么发命令"才有的结论；说法不同，缺的东西一样。
        foreach (var note in new[] { VendorGuidePlan.NotInstalledNote, VendorGuidePlan.StaleNote })
        {
            Assert.Contains("性能档", note);
            Assert.Contains("键盘分区", note);
            Assert.Contains("风扇槽位", note);
        }
    }

    [Fact]
    public void 残留不能和没跑混成一句话()
    {
        Assert.NotEqual(VendorGuidePlan.SkipNoteFor(VendorPresence.Stale),
                        VendorGuidePlan.SkipNoteFor(VendorPresence.Installed));
        Assert.NotEqual("not_running", VendorGuidePlan.SkipKind(VendorPresence.Stale));
    }
}
