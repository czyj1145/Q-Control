using System.Diagnostics;
using QControl.Core.Safety;

namespace QControl.App;

/// <summary>
/// AppState 分片：**进程级自救** —— 卡住之后就自己回到能用的状态，不让用户去点退出重开。
///
/// <para>
/// 两条触发路径，都是"卡死"这个事实的判据，不是猜测：
/// <list type="number">
/// <item><b>后端</b>：采样帧这么久没有落地（见 <see cref="StallRestartSeconds"/>）——
///   采样线程是界面、历史、防护、拔插切档共用的唯一时钟，它一停，界面上的数字全是死的；</item>
/// <item><b>界面</b>：界面线程的心跳断了足够久（<see cref="Ui.UiHeartbeat.FatalSeconds"/>），
///   由心跳看门狗回调进来。那种状态下连 Dispatcher.BeginInvoke 都排不上队，
///   进程内没有任何办法让它重新开始跑。</item>
/// </list>
/// </para>
///
/// <para>
/// 第三种卡死（界面与后端同时被阻塞、连 HTTP 都不应答）进程内救不了 —— 那时我们自己
/// 既判断不了也动不了手。那一种由**进程外的看护任务**兜住（见 <see cref="Watchdog"/>，
/// 计划任务 `QControl Watchdog` 每 2 分钟探一次）。
/// </para>
///
/// <para>
/// 为什么是"重启进程"而不是"重启那条线程"：卡住的线程在进程内没有安全的了结手段
/// （.NET 不允许中止线程，强行杀会留下半条 EC 命令）。而本程序的退出路径本身是安全的 ——
/// 先落 EC 闸门、再交回风扇（0x0206=0 + UFA=0xFF）、摘托盘、停 HTTP —— 重启比自己动手干净。
/// </para>
///
/// <para>
/// ⚠️ 节奏由 <see cref="SelfHealBook"/> 这本跨进程账本统一裁决（与看护任务共用）：
/// 前两次立刻救，之后 10 / 20 / 30 分钟退避，一小时内第 6 次停手。
/// 没有这本账，一个没修掉的缺陷会变成"每隔几秒重启一次"，那比卡死更糟。
/// </para>
/// </summary>
public sealed partial class AppState
{
    /// <summary>
    /// 采样帧多久没落地就算"后端卡住"（秒）。180 秒远超一次正常往返的最坏情况
    /// （EC 看门狗 8 秒、写批 1.4 秒、慢拍日志阈值 8 秒），到了这个数只可能是线程停在了
    /// 某处不该停的地方。
    /// </summary>
    private const int StallRestartSeconds = 180;

    /// <summary>本进程已经触发过自救（0/1）。同一进程内只动手一次，见类注释。</summary>
    private int _selfHealFired;

    /// <summary>
    /// 这次退出是**自救重启**（不是用户 / 系统要它停）。<see cref="Dispose"/> 与
    /// <see cref="PrepareShutdown"/> 据此决定要不要把"用户要它在跑"写成 false
    /// （见 <see cref="SelfHealBook.ReadWanted"/>）。
    /// </summary>
    private volatile bool _selfHealRestarting;

    /// <summary>跨进程账本（懒建：`state\selfheal.json`）。</summary>
    private SelfHealBook? _healBook;

    private SelfHealBook HealBook
        => _healBook ??= SelfHealBook.Open(Path.GetDirectoryName(_model.Path));

    /// <summary>起自救巡查线程 + 记下"用户要它在跑" + 幂等装好看护任务（可重入：线程活着就不动它）。</summary>
    /// <param name="announce">
    /// true = 本次进程第一次启动（看护任务的结论不管变没变都写一行，它是基线）；
    /// false = 会话恢复时补起（只在结论变化时写，免得每次唤醒都多一行同样的字）。
    /// </param>
    public void StartSelfHeal(bool announce = true)
    {
        // "用户要它跑"这一位是看护任务的判据：没有它，用户点一次「退出」就会在两分钟内
        // 被看护拉起来（见 SelfHealBook 的 wanted）。
        HealBook.WriteWanted(true);
        EnsureWatchdogTask(announce);

        if (_selfHealLoop is not { IsAlive: true })
        {
            // 与采样线程共用同一把锁并复检：恢复路径来自托盘线程与兜底核对两处，
            // 同时进来会各起一条巡查线程（两条都在探看护任务、各自记账）。
            lock (_loopsLock)
            {
                if (_selfHealLoop is not { IsAlive: true })
                {
                    _selfHealLoop = new Thread(SelfHealWatch)
                    {
                        IsBackground = true,
                        Name = "selfheal",
                        // 满载时也要能按时巡查（后端出帧 / EC 断链），不能被普通线程饿住。
                        Priority = ThreadPriority.AboveNormal,
                    };
                    _selfHealLoop.Start();
                }
            }
        }
    }

    /// <summary>自救巡查线程（见 <see cref="SelfHealWatch"/>；会话恢复时可被重起）。</summary>
    private Thread? _selfHealLoop;

    /// <summary>看护任务的最后一次结论（只在结论变化时写日志，见 <see cref="EnsureWatchdogTask"/>）。</summary>
    private string? _watchdogNote;

    /// <summary>上一次为"看护任务没装上"写日志的时刻（`TickCount64`）：非管理员下每 10 分钟都会失败一次。</summary>
    private long _watchdogFailLoggedAt;

    /// <summary>
    /// 幂等装好看护任务（每 2 分钟探一次 8765，无应答就重启常驻进程）。
    ///
    /// <para>
    /// 启动时调一次，运行期**每 10 分钟再核一次**（见 <see cref="SelfHealWatch"/>）：
    /// 任务被别人删掉（清理软件、手动删、系统还原）之后，原来只能等下次重启程序才补回来 ——
    /// 而"没有看护"这件事没有任何表象，真到同时卡死那天才发现没人救。
    /// </para>
    /// <para>
    /// ⚠️ 只补"不见了"这一种：任务**被禁用**属于用户的明确动作（在任务计划程序里停过），
    ///    这里如实记一行，不擅自重新启用。
    /// </para>
    /// <para>
    /// ⚠️ 日志只在结论**变化**时写：这条每 10 分钟跑一次，每次都写就是一天一百多行同样的字。
    ///    失败（非管理员注册不了 `HighestAvailable`，那是权限边界不是缺陷）额外限频 1 小时。
    /// </para>
    /// </summary>
    /// <param name="announce">true = 启动那一次，结论没变也要写一行（它是本次运行的基准）。</param>
    private void EnsureWatchdogTask(bool announce)
    {
        if (!BootModeRestoreAllowed) return;    // 截图 / 自检 / 采集辅助进程不装

        string note;
        bool ok;
        try
        {
            (ok, note) = Hal.Sys.Autostart.EnsureWatchdogTask(Port);
        }
        catch (Exception e)
        {
            ok = false;
            note = "检查失败：" + e.Message;
        }

        var changed = !string.Equals(note, _watchdogNote, StringComparison.Ordinal);
        _watchdogNote = note;

        if (!ok)
        {
            // 失败每 10 分钟会重复一次：1 小时内只写一行（结论变化时立即写）
            if (!changed && Environment.TickCount64 - _watchdogFailLoggedAt < 3_600_000) return;
            _watchdogFailLoggedAt = Environment.TickCount64;
            Console.WriteLine(Loc.T("[watchdog] 看护任务没装上：") + Loc.T(note));
            return;
        }

        if (announce || changed) Console.WriteLine(Loc.T("[watchdog] 看护任务：") + Loc.T(note));
    }

    /// <summary>
    /// 每 5 秒看一眼"后端还出不出帧"，顺带每 10 分钟核一次看护任务。
    /// 判据见 <see cref="StallRestartSeconds"/>。
    /// </summary>
    private void SelfHealWatch()
    {
        var ticks = 0;
        while (_running)
        {
            try { Thread.Sleep(5000); } catch (ThreadInterruptedException) { }
            if (!_running) return;
            try { CheckBackendStall(); } catch { /* 自救巡查本身不许拖垮任何东西 */ }

            // 每 12 拍（≈1 分钟）扫一次 Windows 的 ACPI 13/15 事件（内部再按 60 秒节流）
            if (++ticks % 12 == 0)
            {
                try { CheckAcpiEvents(); } catch { /* 同上 */ }
            }

            // 每 120 拍（≈10 分钟）核一次看护任务还在不在（见 EnsureWatchdogTask）
            if (ticks % 120 == 0)
            {
                try { EnsureWatchdogTask(announce: false); } catch { /* 同上 */ }
            }
        }
    }

    /// <summary>给界面的一句话：上一次运行连续卡死到"停止自救"时才非空（见 SelfHealBook）。</summary>
    private string? _selfHealNoteCache;
    private bool _selfHealNoteDone;

    /// <summary>
    /// 上一次运行是不是**已经卡到停手**了（一小时内自救次数到了上限）。
    ///
    /// <para>
    /// 为什么要有：停手之后如果只在日志里写一行，用户看到的就是"程序又能用了但不知道
    /// 上一轮出过什么事"—— 而这条恰恰是他该反馈的唯一线索。所以新实例起来第一件事
    /// 就是把这件事**弹到界面上**（见 MainWindow 的进场提示）。
    /// </para>
    /// <para>
    /// ⚠️ 只算一次并缓存：界面每拍都会问（见 MainWindow.OnTick），而这个判断要读一次账本文件 ——
    ///    账本在本次进程里只会在"自己又救了一次"时变化，那时页面已经不需要这条提示了。
    /// </para>
    /// </summary>
    public string SelfHealNote
    {
        get
        {
            if (_selfHealNoteDone) return _selfHealNoteCache ?? "";
            _selfHealNoteDone = true;
            try
            {
                var n = HealBook.RecentCount(DateTimeOffset.Now);
                _selfHealNoteCache = n >= SelfHealBook.MaxAttemptsPerHour
                    ? $"上一次运行连续卡死 {n} 次，自动重启已停止：请把日志发给作者"
                      + "（关于 › 日志 › 打开日志目录），这一版才能修掉它"
                    : "";
            }
            catch
            {
                _selfHealNoteCache = "";
            }
            return _selfHealNoteCache ?? "";
        }
    }

    private void CheckBackendStall()
    {
        // 只常驻实例管：截图 / 自检 / 采集辅助进程不该动整个程序
        if (!BootModeRestoreAllowed) return;
        // 启动阶段不判：冷启动可能等 EC 就绪 / 让位原厂（最多 90 秒），那段时间慢是正常的。
        // 判据从"至少完整跑过一拍"起算，见 AppState.Loop 末尾。
        if (!_frameSeen) return;
        if (SnapshotFreshness is not { } f) return;   // 还没起第一帧：不归这里判
        CheckEcLinkLost();

        if (f.Failed) return;                         // 帧在出、只是这一拍内容失败：界面自己会说

        var seconds = f.AgeMs / 1000;
        if (seconds < StallRestartSeconds) return;

        SelfHealRestart($"后端采样已经 {seconds} 秒没有出帧（界面上的读数与历史都停在那之前）");
    }

    /// <summary>EC 链路断掉持续了多久（`TickCount64`；0 = 当前正常）。</summary>
    private long _ecLinkLostSince;

    /// <summary>连续慢拍计数（采样线程每拍更新，自救巡查线程读）。</summary>
    private int _slowTickStreak;

    internal void NoteSlowTick(bool slow)
    {
        if (slow) Interlocked.Increment(ref _slowTickStreak);
        else Interlocked.Exchange(ref _slowTickStreak, 0);
    }

    /// <summary>
    /// 慢性退化自救：帧仍在出、EC 却已断链降速或连续慢拍，给断路器 / 闩锁一段自愈窗口后
    /// 仍恢复不了就重启进程。原厂占用不进失败计数，不会误触发；节奏仍由 SelfHealBook 裁决。
    /// </summary>
    private void CheckEcLinkLost()
    {
        var linkBroken = _ec.Transport.Breaker.IsOpen
                         || _ec.Transport.ChannelReason is not null;
        if (!linkBroken)
        {
            _ecLinkLostSince = 0;
            return;
        }

        var since = _ecLinkLostSince;
        if (since == 0)
        {
            _ecLinkLostSince = Environment.TickCount64;
            return;
        }
        var brokenSeconds = (Environment.TickCount64 - since) / 1000.0;
        var streak = Volatile.Read(ref _slowTickStreak);
        if (!EcLinkLostPolicy.ShouldRestart(frameSeen: true, linkBroken: true,
                                            brokenSeconds: brokenSeconds, slowTickStreak: streak))
            return;

        var why = brokenSeconds >= EcLinkLostPolicy.BrokenLinkSeconds
            ? $"EC 链路已连续 {brokenSeconds:0} 秒不可用（风扇写入已停，探针未能自愈）"
            : $"EC 采样连续 {streak} 拍超过 8 秒（风扇控制已明显滞后）";
        SelfHealRestart(why);
    }

    /// <summary>
    /// 卡死自救的唯一入口：**先留证据，再让程序自己重启**。
    ///
    /// <para>
    /// 顺序：① 问账本现在能不能救（<see cref="SelfHealBook.Ask"/>）、② 落 EC 闸门
    /// （<see cref="PrepareShutdown"/>，之后一条命令都不发）、③ 起一个延迟 6 秒的重新拉起、
    /// ④ 让主循环走正常退出（摘托盘 → 交回风扇 → 停 HTTP）。
    /// 延迟是为了等我们真的退出：8765 与 EC 通道所有权都在这个进程手里。
    /// </para>
    /// </summary>
    /// <param name="why">给日志与用户看的原因原文（要能独立看懂）。</param>
    internal void SelfHealRestart(string why)
    {
        // 只常驻实例管（截图 / 自检 / 采集辅助进程不该动整个程序）
        if (!BootModeRestoreAllowed) return;
        if (Interlocked.Exchange(ref _selfHealFired, 1) == 1) return;

        switch (HealBook.Ask(DateTimeOffset.Now))
        {
            case { Verdict: HealVerdict.Stop } stop:
                Console.Error.WriteLine(Loc.T($"[selfheal] {why}，但最近一小时内已经自救 {stop.Attempts} 次：")
                                        + Loc.T("停止自动重启（反复重启只会冲掉现场）。")
                                        + Loc.T("请手动退出控制中心后重新启动；若再次卡死，请把日志发给作者"));
                return;   // _selfHealFired 保持 1：这台进程不再自救，交给人

            case { Verdict: HealVerdict.Wait } wait:
                Console.Error.WriteLine(Loc.T($"[selfheal] {why}，但距上次自救太近：")
                                        + Loc.T($"还要等 {Math.Ceiling(wait.WaitFor.TotalMinutes):0} 分钟才会再次重启")
                                        + Loc.T("（到点后看护任务或下一轮巡查会接手）"));
                Interlocked.Exchange(ref _selfHealFired, 0);   // 允许之后再试
                return;
        }

        Console.Error.WriteLine(Loc.T($"[selfheal] {why} ⇒ 自动重启控制中心：")
                                + Loc.T("先交回风扇转速与 EC 控制权，再重新拉起（这次会话的历史曲线会重新开始）"));
        HealBook.Note(DateTimeOffset.Now);
        _selfHealRestarting = true;

        if (!TrySpawnRelauncher(out var error) && error is not null)
            Console.Error.WriteLine(Loc.T("[selfheal] 重新拉起的进程没起来：") + error
                                    + Loc.T("（看护任务会在 2 分钟内补一次）"));

        PrepareShutdown(why);       // 闸门落下：之后一条 EC 命令都不发（日志写明是自救重启）
        Program.RequestQuit();      // 主循环收尾（摘托盘 / 交回风扇 / 停 HTTP / 退出）
    }

    /// <summary>
    /// 起一个**延迟 6 秒**的重新拉起（脱离本进程，我们退出之后它才开始干活）。
    ///
    /// <para>
    /// 为什么不用计划任务 `QControl`：任务里登记的是"单实例"，而我们这一刻**还在跑** ——
    /// 立刻触发会被判成"已在运行"而拒掉（`schtasks /run` 与 COM 的 Run 都是这个语义）。
    /// 所以改成"等 6 秒再起本进程的可执行文件"。
    /// </para>
    /// <para>
    /// ⚠️ 必须带 `--takeover`：万一我们这时还没让出 8765（卡在风扇交回或托盘收尾），
    ///    不带它的话新实例会走"已有实例在跑 ⇒ 只把界面叫出来然后自己退出"那条路 ——
    ///    等我们退出之后就没有任何进程在管硬件了。带它会走端口交棒：请旧实例自己退出、
    ///    等端口真空再接管（见 Program.HandoverPort，最多等 8 秒）。
    /// </para>
    /// <para>
    /// ⚠️ 6 秒不是随手取的：退出路径最坏要等风扇交回（三路 0x0205，约 1.4 秒）+ HTTP 收尾，
    ///    再留一倍余量。太短会让新实例撞上"端口还占着"。
    /// </para>
    /// </summary>
    private bool TrySpawnRelauncher(out string? error)
    {
        error = null;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) { error = "拿不到本进程的可执行文件路径"; return false; }

            // timeout 是 Windows 自带的（不依赖 ping 那种土办法）；start 让子进程与 cmd 解耦，
            // 我们退出不会把它一起带走。
            var args = "/c timeout /t 6 /nobreak >nul & start \"\" \"" + exe + "\""
                       + " --tray --port " + Port + " --takeover";

            Process.Start(new ProcessStartInfo("cmd.exe", args)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(exe) ?? Environment.CurrentDirectory,
            });
            return true;
        }
        catch (Exception e)
        {
            error = e.Message;
            return false;
        }
    }
}
