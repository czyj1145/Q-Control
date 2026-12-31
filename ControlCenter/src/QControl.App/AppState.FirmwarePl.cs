using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.App;

/// <summary>
/// AppState 分片：**本机观测到的固件功耗墙**（`stock-pl.json`，与 model.json 同级）。
///
/// 为什么要有（2026-11-29）：读 PL 从来不需要档案，但"**默认是多少**"以前只有机型档案里有。
/// 档案没记的机器，「恢复默认」「切到没配过的档」就只能什么都不做。
/// 而 MSR 是易失的：开机 CPU 复位后由 BIOS/EC 重新写一版 ⇒ **本次开机第一次读到的就是固件值**，
/// 这不是猜，是观测。
///
/// ⚠️ 只有**一对**值、与档位无关（2026-11-29 真机标定：原厂软件切三档，0x610 全程不变）。
/// ⚠️ 采集条件（缺一不可，别放宽）：
///   ① 本次开机的第一次启动（判据见 <see cref="BootSession.IsFresh"/>：uptime 回退 = 机器重启过，
///      这样才能覆盖"开机后过一会儿才登录"的人）；
///   ② 这一拍没有别的程序在写它 —— ThrottleStop / Intel XTU 在跑就跳过（它们守着同一批 MSR，
///      开机那一刻寄存器里是它们的 profile，抄下来就成了"我们的固件墙"）；
///   ③ 机型档案里**没有** `power.firmware_pl` —— 作者实测值永远优先；
///   ④ 交流供电（明确电池供电时跳过：固件可能按电池策略压低墙，不能记成机器级基线；
///      供电状态读不出来不挡）。
/// ⚠️ 观测只是记录，不会自动写硬件；只有用户点「恢复默认 / 恢复出厂」或切到没配过的档才用得上。
/// </summary>
public sealed partial class AppState
{
    private JsonObject? _firmwareBook;
    private string? _firmwareBookPath;

    /// <summary>观测书的读写锁：采集、落盘与其他读路径可能来自不同线程。</summary>
    private readonly object _firmwareBookGate = new();

    /// <summary>按档 DPTF 观测的档位稳定闸（见 <see cref="DptfObserveGate"/>）。</summary>
    private readonly DptfObserveGate _dptfObserveGate = new();

    private string FirmwareBookPath
        => _firmwareBookPath ??= Path.GetDirectoryName(_model.Path) is { Length: > 0 } dir
            ? Path.Combine(dir, FirmwarePlBook.FileName)
            : FirmwarePlBook.FileName;

    /// <summary>观测书（懒加载；文件坏了就当空的，绝不挡住启动）。</summary>
    private JsonObject Book
    {
        get
        {
            lock (_firmwareBookGate)
            {
                if (_firmwareBook is not null) return _firmwareBook;
                try
                {
                    if (File.Exists(FirmwareBookPath)
                        && JsonNode.Parse(File.ReadAllText(FirmwareBookPath)) is JsonObject o)
                    {
                        _firmwareBook = o;
                        return _firmwareBook;
                    }
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine(Loc.T($"[perf] 读不了 stock-pl.json（{e.Message}）：开机观测先只放内存里"));
                }
                return _firmwareBook ??= FirmwarePlBook.NewBook();
            }
        }
    }

    /// <summary>
    /// 落盘（失败只记一行：这不影响运行，下次开机还会再观测一次）。
    /// 先写临时文件再原子替换：写到一半崩溃 / 断电不会留下半截 JSON 把旧观测一起弄丢。
    /// </summary>
    private void SaveBook()
    {
        lock (_firmwareBookGate)
        {
            var tmp = FirmwareBookPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                if (Path.GetDirectoryName(FirmwareBookPath) is { Length: > 0 } dir && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
                File.WriteAllText(tmp, Book.ToJsonString(new System.Text.Json.JsonSerializerOptions
                {
                    WriteIndented = true,
                }));
                File.Move(tmp, FirmwareBookPath, overwrite: true);
            }
            catch (Exception e)
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清临时文件失败不掩盖原错 */ }
                Console.Error.WriteLine(Loc.T($"[perf] 写不了 stock-pl.json（{e.Message}）：本次观测没留下"));
            }
        }
    }

    /// <summary>
    /// 这台机器的固件功耗墙。
    ///
    /// 取值优先级：机型档案（`power.firmware_pl`，作者实测）→ 本机开机观测（`stock-pl.json`）。
    /// 两边都没有 ⇒ null，调用方一律"不动功耗墙"，不许拿别的机型的数顶替。
    /// </summary>
    public (int Pl1, int Pl2)? FirmwarePl()
        => _device.FirmwarePl() ?? ObservedFirmwarePl();

    /// <summary>本机观测到的那一对（null = 没观测过）。</summary>
    private (int Pl1, int Pl2)? ObservedFirmwarePl()
    {
        lock (_firmwareBookGate)
            return FirmwarePlBook.Get(Book, _device.Id) is { } e ? (e.Pl1, e.Pl2) : null;
    }

    /// <summary>这个值是不是"本机观测"来的（界面对用户要把来源说清）。</summary>
    public bool FirmwarePlIsObserved() => _device.FirmwarePl() is null && ObservedFirmwarePl() is not null;

    /// <summary>
    /// 实时 MCHBAR 里能当固件证据的 PL2：必须启用、数值合理。
    /// 未使能时寄存器里留着上一次的瓦数，不能当固件上限 —— 与
    /// <see cref="PowerPlans.CpuLimitState"/> 的 dptf_pl1_w 同一口径。
    /// </summary>
    public static int? PlausibleLiveMmioPl2()
        => QControl.Hal.Msr.MchBarPowerLimit.Read() is { Pl2Enabled: true, Pl2Watts: > 0 and var p }
           && CpuFirmwarePl.IsPlausible(p, p)
            ? p
            : null;

    /// <summary>
    /// 固件侧的 PL2（W）：档案 / 开机完整一对 → MCHBAR 观测 → MCHBAR 实时副本。
    /// MCHBAR `0x59A0` 是 BIOS/DPTF 维护的固件副本，TS/XTU 不改、本程序也不写，
    /// 所以长期不重启、TS 常驻的机器也能拿到这一头；PL1 不猜，完整一对仍以
    /// <see cref="CaptureBootStockPl"/> 为准。null = 真读不到。
    /// </summary>
    public int? FirmwarePl2()
    {
        if (FirmwarePl() is { } full) return full.Pl2;
        int? seen;
        lock (_firmwareBookGate)
            seen = FirmwarePlBook.Pl2Only(Book, _device.Id)?.Pl2;
        var live = PlausibleLiveMmioPl2();
        // 取见过的较高值：旧观测可能来自低档 / 电池状态，别让它把当前 PL2 拉低成新瓶颈。
        return seen is { } a && live is { } b ? Math.Max(a, b) : seen ?? live;
    }

    /// <summary>
    /// 关闭 CPU 配置 / 恢复出厂时交回固件侧的一对墙（见 <see cref="CpuFirmwarePl.RestoreTarget"/>）。
    ///
    /// <para>
    /// 只从固件侧证据取上包：完整固件墙与当刻 MCHBAR 动态墙。当前 MSR 可能是用户或外部工具
    /// 设的高墙，绝不能无条件纳入上包，否则"交回固件"反而会把异常高墙固化进 `0x610`。
    /// 缺完整固件墙时，才允许当前 MSR 在不超过 MCHBAR 固件 PL2 的范围内参与上包，
    /// 避免低档位交回把 MSR 钉成新瓶颈。
    /// </para>
    /// <para>
    /// ⚠️ 动态值只作这一刻的交回目标，**不写进 stock-pl.json 冒充固件墙观测** ——
    ///    它随系统档位漂移（本机 35 / 55 / 110 + 157），不是与档位无关的静态基线。
    ///    静态基线与动态墙都读不到 ⇒ null，调用方退回只交回 MCHBAR PL2、不猜 PL1。
    /// </para>
    /// </summary>
    public (int Pl1, int Pl2)? FirmwareRestorePair()
    {
        var full = FirmwarePl();
        var live = QControl.Hal.Msr.MchBarPowerLimit.Read();
        var dyn = live is { Pl1Enabled: true, Pl2Enabled: true } l
                  && CpuFirmwarePl.IsPlausible(l.Pl1Watts, l.Pl2Watts)
            ? (l.Pl1Watts, l.Pl2Watts)
            : ((int Pl1, int Pl2)?)null;
        var now = QControl.Hal.Msr.PkgPowerLimitMsr.Read();
        var nowPair = now is { } m && CpuFirmwarePl.IsPlausible(m.Pl1Watts, m.Pl2Watts)
            ? (m.Pl1Watts, m.Pl2Watts)
            : ((int Pl1, int Pl2)?)null;
        return CpuFirmwarePl.RestoreTarget(full, dyn, nowPair,
            live is { Pl2Enabled: true, Pl2Watts: > 0 } capState ? capState.Pl2Watts : (int?)null);
    }

    /// <summary>采一次 MCHBAR 固件 PL2 并记进 stock-pl.json（只记观测，不写硬件）。</summary>
    public void CaptureMchBarPl2()
    {
        lock (_firmwareBookGate)
        try
        {
            // 电池开机时固件可能按电池策略压低 PL，不记成机器级固件 PL2（未知供电不挡）
            if (QControl.Hal.Sensors.SystemSensors.AcPlugged() == false) return;
            if (PlausibleLiveMmioPl2() is not { } pl2) return;
            var at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            if (!FirmwarePlBook.PutPl2Only(Book, _device.Id, pl2, "mchbar", at)) return;
            SaveBook();
            Console.WriteLine(Loc.T($"[perf] 记下本机 MCHBAR 固件 PL2：{pl2} W（仅作 PL2 兜底，完整固件墙仍需开机观测）"));
        }
        catch (Exception e)
        {
            Console.WriteLine(Loc.T($"[perf] MCHBAR PL2 观测失败（不影响运行）：{e.Message}"));
        }
    }

    /// <summary>
    /// 本机观测到的某档 BIOS/DPTF 动态 PL1（W）。机型档案有实测值时优先用档案，
    /// 这里只给没有 `power.dptf_pl1_by_mode` 的机器补初始 / 复位默认值。
    /// </summary>
    public int? ObservedDptfPl1(string? mode)
    {
        if (Current.DptfPl1For(mode) is not null) return null;
        lock (_firmwareBookGate)
            return FirmwarePlBook.DptfOf(Book, _device.Id, mode);
    }

    /// <summary>记一条按档动态 PL1 观测并落盘（只在数值抬高过已有观测时写盘）。</summary>
    public void ObserveDptfPl1(string? mode, int pl1)
    {
        if (Current.DptfPl1For(mode) is not null) return;
        lock (_firmwareBookGate)
        {
            var at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            if (!FirmwarePlBook.PutDptf(Book, _device.Id, mode, pl1, "mchbar", at)) return;
            SaveBook();
            Console.WriteLine(Loc.T($"[perf] 记下本机按档 DPTF PL1 观测：{mode} = {pl1} W（仅作复位默认，不写硬件）"));
        }
    }

    /// <summary>
    /// 按档 DPTF PL1 的观测入口（<see cref="CpuLimitState"/> 每拍调用）。
    ///
    /// <para>
    /// 不直接用状态快照里的档位当键：快照可能还在复用切档前的旧档位（≤1.2 s），
    /// 而 MCHBAR 已是新档的值 —— 拿旧档位当键会把高档读数记到低档头上（观测只抬不降，记错就一直错）。
    /// 只有在这次读数会抬高已记值（或该档首次记录）时才现读 EC 确认档位，并要求档位稳定一小段时间；
    /// 稳态下每秒的刷新走快路径，不额外读 EC。
    /// </para>
    /// </summary>
    public void TryObserveDptfPl1(string? cachedMode, int pl1, bool toolBusy)
    {
        if (toolBusy || string.IsNullOrEmpty(cachedMode)) return;
        if (Current.DptfPl1For(cachedMode) is not null) return;
        if (!CpuFirmwarePl.IsPlausible(pl1, pl1)) return;
        // 快路径：快照档位已有不低于这次的观测 ⇒ 不可能是新纪录，也不碰 EC。
        if (ObservedDptfPl1(cachedMode) is { } known && known >= pl1) return;

        string? fresh;
        try
        {
            // 原厂占用 / EC 暂不可用时跳过这一拍，下一拍再试（观测不是必须成功的动作）。
            if (_ecBlock is not null) return;
            fresh = _ec.PerfModeKey(_ec.ReadPerfApmd()).Key;
        }
        catch (Exception)
        {
            return;
        }
        if (fresh is null || Current.DptfPl1For(fresh) is not null) return;
        if (!_dptfObserveGate.Allow(fresh, Environment.TickCount64)) return;
        ObserveDptfPl1(fresh, pl1);
    }

    /// <summary>给采集包用：观测值 + 次数 + 首次观测时间。</summary>
    public (int Pl1, int Pl2, int Samples, string At)? ObservedFirmwarePlInfo()
    {
        lock (_firmwareBookGate)
            return FirmwarePlBook.Get(Book, _device.Id) is { } e ? (e.Pl1, e.Pl2, e.Samples, e.At) : null;
    }

    /// <summary>
    /// 启动时先抓一次开机快照。**必须在 `CpuPowerBoot.ApplySaved` 之前**调用
    /// （之后读到的就是我们自己重放进去的值了）。
    /// </summary>
    public void CaptureBootStockPl()
    {
        lock (_firmwareBookGate)
        try
        {
            // ① 先判断"这次开机我们是不是还没跑过"（判据与理由见 BootSession 的注释）
            var upSec = Environment.TickCount64 / 1000;
            var last = FirmwarePlBook.LastUptime(Book);
            var fresh = BootSession.IsFresh(upSec, last);

            // 不管采不采都要记下这次的 uptime —— 下次启动靠它判断"机器是不是重启过"
            FirmwarePlBook.SetLastUptime(Book, upSec);
            SaveBook();

            if (!fresh)
            {
                Console.WriteLine(Loc.T($"[perf] 开机快照跳过：本次开机已经跑过一次（系统已运行 {upSec / 60} 分钟），")
                                  + Loc.T("现在读到的可能是我们自己上次写进去的值"));
                return;
            }

            // 电池开机时固件可能按电池策略压低 0x610，不能记成机器级固件墙；
            // 供电状态读不出来（null，如部分台式机）不挡，等下次接通交流电的开机再采。
            if (QControl.Hal.Sensors.SystemSensors.AcPlugged() == false)
            {
                Console.WriteLine(Loc.T("[perf] 开机快照跳过：当前电池供电，等接通交流电开机再采固件墙"));
                return;
            }

            if (_device.FirmwarePl() is { } known)
            {
                Console.WriteLine(Loc.T($"[perf] 开机快照跳过：机型档案已记录固件墙 {known.Pl1} / {known.Pl2} W")
                                  + Loc.T("（作者实测值优先于本机观测）"));
                return;
            }

            // ② 这一拍有没有别的程序在写它（2026-11-29 补回来）：
            //    ThrottleStop 自启时，开机那一刻 0x610 里已经是它的 profile 值 ——
            //    照抄下来会被当成"固件墙"存进 stock-pl.json，随后 EnsureCpuConfigs
            //    用 `FirmwarePl()` 填三套配置的 PL2 ⇒ 我们的配置里凭空出现 TS 的数值
            //    （用户报「TS 的配置怎么显示在我们的 CPU 配置里」就是这么来的）。
            if (QControl.Hal.Msr.ThrottleStopGuard.IsRunning())
            {
                Console.WriteLine(Loc.T("[perf] 开机快照跳过：ThrottleStop 正在运行，此刻 MSR 里是它的设定、不是固件墙"));
                return;
            }

            if (QControl.Hal.Msr.XtuGuard.IsRunning())
            {
                Console.WriteLine(Loc.T("[perf] 开机快照跳过：Intel XTU 正在运行，此刻 MSR 里是它的设定、不是固件墙"));
                return;
            }

            if (QControl.Hal.Msr.PkgPowerLimitMsr.Read() is not { } pl)
            {
                Console.WriteLine(Loc.T("[perf] 开机快照跳过：读不到 MSR 0x610（没提权 / 模块不可用）"));
                return;
            }

            if (!CpuFirmwarePl.IsPlausible(pl.Pl1Watts, pl.Pl2Watts))
            {
                Console.WriteLine(Loc.T($"[perf] 开机快照跳过：读到的 {pl.Pl1Watts} / {pl.Pl2Watts} W 不合理"));
                return;
            }

            ObserveFirmwarePl(pl.Pl1Watts, pl.Pl2Watts, "boot");
        }
        catch (Exception e)
        {
            Console.WriteLine(Loc.T($"[perf] 开机快照失败（不影响运行）：{e.Message}"));
        }
    }

    /// <summary>记一条观测并落盘。</summary>
    private void ObserveFirmwarePl(int pl1, int pl2, string source)
    {
        var before = FirmwarePlBook.Get(Book, _device.Id);
        var at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        if (!FirmwarePlBook.Put(Book, _device.Id, pl1, pl2, source, at)) return;

        SaveBook();
        var after = FirmwarePlBook.Get(Book, _device.Id);
        Console.WriteLine(Loc.T($"[perf] 记下本机固件墙观测：{pl1} / {pl2} W")
                          + Loc.T($"（来源 {source}，累计 {after?.Samples ?? 1} 次")
                          + (before is { } b && (b.Pl1 != pl1 || b.Pl2 != pl2)
                                ? Loc.T($"，旧值 {b.Pl1} / {b.Pl2} W 已留在 prev 里")
                                : "")
                          + "）");
    }
}
