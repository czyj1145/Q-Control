using QControl.Core.Safety;

namespace QControl.Tests;

/// <summary>
/// 蓝屏探针的解析与判定（2026-12-02）。
///
/// 为什么单独测：这段决定"开机要不要把用户的超频 / 降压关掉"，两条错误都很难看 ——
/// 漏判 ⇒ 连环崩（等于没做）；误判 ⇒ 每次开机都白关一遍（比不做还烦）。
/// 所以这里钉死三件事：断电不算、蓝屏算、区间外的旧账不算。
/// </summary>
public class BugcheckProbeTests
{
    private static readonly DateTimeOffset Since = new(2026, 12, 2, 8, 0, 0, TimeSpan.Zero);

    private static string Event(int id, string time, string provider, string? bugcheck = null)
    {
        var data = bugcheck is null ? "" : "<Data Name=\"BugcheckCode\">" + bugcheck + "</Data>";
        return "<Event xmlns=\"http://schemas.microsoft.com/win/2004/08/events/event\">"
               + "<System><Provider Name=\"" + provider + "\"/>"
               + "<EventID>" + id + "</EventID>"
               + "<TimeCreated SystemTime=\"" + time + "\"/>"
               + "</System><EventData>" + data + "</EventData></Event>";
    }

    [Fact]
    public void 断电不算蓝屏()
    {
        // Kernel-Power 41 但 BugcheckCode = 0：长按电源 / 断电 / 硬复位，跟超频无关
        var xml = Event(41, "2026-12-02T09:00:00.0000000Z", "Microsoft-Windows-Kernel-Power", "0");
        Assert.Null(BugcheckProbe.Parse(xml, Since));
    }

    [Fact]
    public void 蓝屏要认出来()
    {
        var xml = Event(41, "2026-12-02T09:00:00.0000000Z", "Microsoft-Windows-Kernel-Power", "26");
        var hit = BugcheckProbe.Parse(xml, Since);
        Assert.NotNull(hit);
        Assert.Equal(26, hit!.Value.Code);
        Assert.Contains("BugcheckCode 26", hit.Value.Detail);
    }

    [Fact]
    public void WER的BugCheck报告也算()
    {
        var xml = Event(1001, "2026-12-02T09:30:00.0000000Z",
            "Microsoft-Windows-WER-SystemErrorReporting");
        var hit = BugcheckProbe.Parse(xml, Since);
        Assert.NotNull(hit);
        Assert.Contains("1001", hit!.Value.Detail);
    }

    [Fact]
    public void 区间之前的旧账不算()
    {
        // 08:00 之前崩的跟"上次运行"无关，不能拿它关掉用户刚设的超频
        var xml = Event(41, "2026-12-01T23:00:00.0000000Z", "Microsoft-Windows-Kernel-Power", "26");
        Assert.Null(BugcheckProbe.Parse(xml, Since));
    }

    [Fact]
    public void 多条取最早的一条()
    {
        var xml = Event(41, "2026-12-02T10:00:00.0000000Z", "Microsoft-Windows-Kernel-Power", "26")
                  + Event(41, "2026-12-02T09:00:00.0000000Z", "Microsoft-Windows-Kernel-Power", "0x1A");
        var hit = BugcheckProbe.Parse(xml, Since);
        Assert.NotNull(hit);
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 9, 0, 0, TimeSpan.Zero), hit!.Value.At);
        Assert.Equal(26, hit.Value.Code);      // 0x1A
    }

    [Theory]
    [InlineData("")]                                  // wevtutil 什么都没输出
    [InlineData("<?xml version=\"1.0\"?><Events/>")]   // 空结果集
    [InlineData("这不是 xml")]                          // 完全跑飞
    [InlineData("<Event><System>")]                    // 半截
    public void 脏输入不抛也不命中(string xml)
        => Assert.Null(BugcheckProbe.Parse(xml, Since));

    [Fact]
    public void 别的EventID不受影响()
    {
        // 6008（意外关机）也在 System 日志里，但它区分不出蓝屏与断电 —— 不在判据里
        var xml = Event(6008, "2026-12-02T09:00:00.0000000Z", "EventLog");
        Assert.Null(BugcheckProbe.Parse(xml, Since));
    }

    // ---------------------------------------------------------------- TDR（4101）

    [Fact]
    public void 单次TDR只收集不降级()
    {
        var scan = BugcheckProbe.Scan(Event(4101, "2026-12-02T09:00:00.0000000Z", "Display"), Since);
        Assert.Equal(1, scan.TdrCount);
        Assert.Null(scan.Bugcheck);         // TDR 不是蓝屏，判定在 App 层按次数做
    }

    [Fact]
    public void 两次TDR都数到()
    {
        var xml = Event(4101, "2026-12-02T09:00:00.0000000Z", "Display")
                  + Event(4101, "2026-12-02T11:00:00.0000000Z", "Display");
        var scan = BugcheckProbe.Scan(xml, Since);
        Assert.Equal(2, scan.TdrCount);
        // 升序：最近一次取 [^1]
        Assert.Equal(new DateTimeOffset(2026, 12, 2, 11, 0, 0, TimeSpan.Zero), scan.Tdr[^1]);
    }

    [Fact]
    public void 别家provider的4101不算显卡重置()
    {
        // 4101 这个编号不是 Display 独占，别的组件也用 —— 只认 Source = Display
        var scan = BugcheckProbe.Scan(Event(4101, "2026-12-02T09:00:00.0000000Z", "SomeOtherProvider"), Since);
        Assert.Equal(0, scan.TdrCount);
    }

    [Fact]
    public void 区间外的TDR不算()
    {
        var scan = BugcheckProbe.Scan(Event(4101, "2026-12-01T11:00:00.0000000Z", "Display"), Since);
        Assert.Equal(0, scan.TdrCount);
    }

    [Fact]
    public void 蓝屏和TDR可以同时拿到()
    {
        var xml = Event(41, "2026-12-02T09:00:00.0000000Z", "Microsoft-Windows-Kernel-Power", "26")
                  + Event(4101, "2026-12-02T08:30:00.0000000Z", "Display");
        var scan = BugcheckProbe.Scan(xml, Since);
        Assert.NotNull(scan.Bugcheck);
        Assert.Equal(1, scan.TdrCount);
    }

    // ---------------------------------------------------------------- 真机样本
    // 2026-12-02 从本机 wevtutil 取的真实输出（已删 Guid / 主机名）。两条特征与上面手写的不一样：
    //   ① wevtutil 的属性用**单引号**（上面手写的是双引号）；
    //   ② 真实 41 事件的 EventData 有 20 多个 Data，BugcheckCode 混在中间。
    // 不钉这两个，测试就会"手写的过、真机的挂"。

    [Fact]
    public void 真机样本_待机异常的41不降级()
    {
        const string xml = """
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Microsoft-Windows-Kernel-Power' Guid='{331c3b3a-2005-44c2-ac5e-77220c37d6b4}'/><EventID>41</EventID><Version>10</Version><Level>1</Level><TimeCreated SystemTime='2026-12-02T10:26:20.1995710Z'/><EventRecordID>45840</EventRecordID><Channel>System</Channel></System><EventData><Data Name='BugcheckCode'>0</Data><Data Name='BugcheckParameter1'>0x0</Data><Data Name='SleepInProgress'>6</Data><Data Name='BootAppStatus'>3221225684</Data><Data Name='LongPowerButtonPressDetected'>false</Data><Data Name='WHEABootErrorCount'>0</Data></EventData></Event>
            """;
        // 现代待机（S0ix）挂死后被硬复位也会记 41，但它不是蓝屏 —— 不该因为一次睡不好就关超频
        Assert.Null(BugcheckProbe.Parse(xml, Since));
    }

    [Fact]
    public void 真机样本_WER的1001没有BugcheckCode也算()
    {
        const string xml = """
            <Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Microsoft-Windows-WER-SystemErrorReporting' Guid='{abce23e7-de45-4366-8631-84fa6c5259952}'/><EventID>1001</EventID><Version>1</Version><Level>2</Level><TimeCreated SystemTime='2026-12-02T09:17:21.1530859Z'/><EventRecordID>36480</EventRecordID><Channel>System</Channel></System><EventData><Data Name='param1'>0x00000101 (0x0000000000000006, 0x0000000000000000, 0xffffc481337500180, 0x000000000000001d)</Data><Data Name='param2'>C:\WINDOWS\Minidump\120226-14031-01.dmp</Data><Data Name='param3'>35aa7a00-66d8-43d8-b976-5b7e90aa0e45</Data></EventData></Event>
            """;
        var hit = BugcheckProbe.Parse(xml, Since);
        Assert.NotNull(hit);
        Assert.Contains("1001", hit!.Value.Detail);
    }
}
