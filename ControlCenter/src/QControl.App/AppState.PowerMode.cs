using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Model;
using QControl.Core.Power;
using QControl.Hal.Sensors;

namespace QControl.App;

/// <summary>
/// AppState 分片：**插拔电源时自动切性能模式**（原厂控制中心的同款行为，2026-10-31 用户要求）。
///
/// 行为（真源 = `presets.perf.auto_office_on_battery`，默认开）：
///   · 拔掉适配器 → 切「办公模式」（省电、更安静）；
///   · 插回适配器 → 恢复拔电前那一档（我们替他记着，只记在内存里）；
///   · 电池上用户自己换了档 → 那次"记住"作废，插回电不再覆盖他的选择。
///
/// 四条不能省的边界：
///   ⓪ **翻转要连续保持 2.5 秒才算数**：本机的 ACLineStatus 会偶发报 0 一秒多又自己回来，
///      单拍取信就会"没断电也切办公"（见 <see cref="PowerFlipConfirmMs"/>）。
///   ① **首帧只建基线**：开机时本来就插着（或没插着）不是一次"刚拔掉"。
///      否则每次启动都可能在电池上先写一次 EC —— 那是没人要求的写。
///   ② **照走四道门**：机型/总闸（`WritesAllowed`）→ 管理员（写守卫里判）→ arm → 写，
///      一个都不跳。arm 的人工确认由"用户自己打开这颗开关"提前给了，ttl 只放 10 秒。
///   ③ **写后读回 APMD 才算成功**：WMI 在通道故障/非管理员时会"接受但不生效"，
///      `SetPerfMode` 只回一个 ok —— 光看它就会变成假成功（本项目最忌讳那种）。
///
/// ⚠️ 这条路径**不改 `presets.perf.last_mode`**：那个键的语义是"用户最后选的那一档"，
///    自动切档不是用户的选择（与 PostHandlers 的同一条规矩一致）。
/// ⚠️ 走的是后台采样线程（<see cref="Loop"/> 每拍末尾调一次），所以**关着界面也生效** ——
///    原厂那颗守护进程也是这么干的。
/// </summary>
public sealed partial class AppState
{
    /// <summary>切性能模式的高危命令（0x0300）。自动写也要先 arm，走同一条守卫。</summary>
    private const ushort PerfCmd = 0x0300;

    /// <summary>两次自动切换之间至少隔 5 秒：扩展坞 / 松动的插头会在几秒内反复通断。</summary>
    private const int AutoSwitchMinGapMs = 5000;

    /// <summary>
    /// 电源状态翻转的**确认时长**（2026-11-17 加）：新读数必须连续保持这么久才算一次真的插拔。
    ///
    /// 为什么必须有这道门：本机（Quanta NL5）的 `GetSystemPowerStatus` 会偶发把
    /// `ACLineStatus` 报成 0（电池），一秒多之后又自己回 1 —— 实测四次：
    ///   11-13 12:48:27.099 → 12:48:28.019（0.92 s）
    ///   11-15 22:54:20.571 → 22:54:22.256（1.69 s）
    ///   11-17 13:14:58.567 → 13:14:59.969（1.40 s）
    ///   11-17 21:25:48.784 → 21:25:50.500（1.72 s）
    /// 每次都被当成"拔了适配器"，写一次 EC 切办公档、再把采样间隔拉到 2 秒，
    /// 一两秒后又写回去 —— 用户看到的就是"没断电，自己切办公模式了"。
    /// 用户真正拔插一次不会在 2 秒内插回去，所以 2.5 秒能把两者干净分开。
    /// </summary>
    private const int PowerFlipConfirmMs = 2500;

    /// <summary>上一拍看到的"插着适配器"（null = 还没建基线）。**只放确认过的值**。</summary>
    private bool? _acPlugged;

    /// <summary>
    /// 当前已确认（或正在确认）的读数。与 <see cref="_acPlugged"/> 的区别：
    /// 这个值是"最近一次读数被确认成什么"，可能是刚确认、但切换还没办完（基线尚未提交）。
    /// null = 还没确认过任何值。
    /// </summary>
    private bool? _acConfirmed;

    /// <summary>正在观察的那个读数（观察期内的原始值）。</summary>
    private bool? _acSeen;

    /// <summary>当前这个待观察读数是从什么时候开始的（`Environment.TickCount64`）。</summary>
    private long _acFlippedAt;

    /// <summary>拔电前那一档（插回电时恢复用）。只在**我们真的切成功**之后才有值。</summary>
    private string? _autoPerfBefore;

    /// <summary>
    /// 上次自动切换的时刻（`Environment.TickCount64`），见 <see cref="AutoSwitchMinGapMs"/>。
    /// ⚠️ 初值取负数：默认 0 会让"开机后头 5 秒内拔电"被当成在防抖窗口里。
    /// </summary>
    private long _lastAutoSwitchAt = -AutoSwitchMinGapMs;

    /// <summary>防抖那一行日志是否已经打过（重试的这几拍不重复刷）。</summary>
    private bool _gapLogged;

    /// <summary>
    /// 插电探测：250 ms 一次只看 <c>ACLineStatus</c>，插上就 <see cref="_wake"/> 把采样线程叫醒。
    ///
    /// 为什么需要它：电池档采样间隔是 2 秒，而回插要连续保持 2.5 秒才认账 ——
    /// 只靠采样拍去发现，插上电源后最坏要等 4~6 秒才恢复原档，用户看到的就是"没立即恢复"。
    /// 电池上每秒 4 次 P/Invoke 的代价可以忽略；插着电时这个探测直接空转返回。
    /// </summary>
    private System.Threading.Timer? _acProbe;

    /// <summary>
    /// 这一轮电池态的插电锁存（没看到 / 看到一次 / 已叫醒）。判定逻辑在 Core，可单测。
    /// </summary>
    private readonly AcProbeLatch _acProbeLatch = new();

    /// <summary>自动写档的结果：决定调用方要不要在下一拍重试（见 <see cref="ApplyAutoMode"/>）。</summary>
    private enum AutoWrite
    {
        /// <summary>写成了（或本来就不必写）。</summary>
        Done,

        /// <summary>瞬时原因没轮上（5 秒防抖窗口内）⇒ 下一拍再来，别把这次插拔丢掉。</summary>
        Retry,

        /// <summary>确定写不了（总闸 / 管理员 / capsule / EC 拒绝 / 异常）⇒ 这次插拔到此为止，不重试。</summary>
        GaveUp,
    }

    /// <summary>
    /// `presets.perf.auto_office_on_battery`：拔电自动切办公模式的总闸。
    /// **默认开** —— 原厂就是这个行为，用户要的也是对齐（想关随时在性能页关）。
    /// </summary>
    public bool AutoOfficeOnBattery
        => Truthy(_model.Get(JsonValue.Create(true), "perf", "auto_office_on_battery"));

    /// <summary>
    /// `presets.perf.follow_power_plan`：切系统模式时要不要同步切换 Windows 电源计划。
    /// **默认开**（与 `presets.default.json` 一致）；关掉 = 隔离 —— 拔电自动切档、
    /// 开机恢复这些后端路径一律不再动电源计划（界面手动切档与 FN 键在各自入口同样看这个键）。
    /// </summary>
    public bool FollowPowerPlan
        => Truthy(_model.Get(JsonValue.Create(true), "perf", "follow_power_plan"));

    /// <summary>
    /// "拔电前那一档"：内存优先，其次**落盘的那笔账**（`reason="ac"`）。
    ///
    /// <para>
    /// 为什么要有落盘这一路：`_autoPerfBefore` 只活在内存里，程序在电池上重启一次就没了，
    /// 而拔电那次自动切档的账（`auto-switch.json`）是留着的（见
    /// <see cref="RestoreAutoStateOnStartup"/> —— 重启时**故意不撤销**它）。插回适配器时
    /// 从这里把原档取出来，才能把那次切档还回去。
    /// </para>
    /// <para>
    /// ⚠️ 只认 `reason="ac"`：那是拔电这条路的账；旧版进程联动遗留的残账
    /// 已由 <see cref="RestoreAutoStateOnStartup"/> 开机作废。
    /// </para>
    /// </summary>
    /// <param name="fromFile">原档是从状态文件读出来的（= 重启过，用完要把那笔账清掉）。</param>
    private string? RememberedBeforeBattery(out bool fromFile)
    {
        fromFile = false;
        if (_autoPerfBefore is not null) return _autoPerfBefore;
        if (LoadAutoState() is { Reason: "ac" } rec)
        {
            fromFile = true;
            return rec.Prev;
        }
        return null;
    }

    /// <summary>
    /// 这一拍的 `plugged` 读数能不能当真（= 已被确认过，或已经连续保持够了确认时长）。
    ///
    /// 只给"跟着供电形态走、但抖一下会难受"的地方用 —— 目前是采样间隔
    /// （<see cref="AppState.Status"/> 里的 `_onBattery`）。真去写 EC 的那条路
    /// 走的是 <see cref="WatchPowerSource"/> 自己的确认门，两处判据同源（同一个常量）。
    ///
    /// ⚠️ 采样线程里 `Status()` 先于 `WatchPowerSource()` 跑，所以这里看到的
    ///    `_acConfirmed` / `_acFlippedAt` 是**上一拍**的结论 —— 时间戳单调，判据照样成立。
    /// </summary>
    private bool PowerReadingSettled(bool plugged)
        => _acConfirmed == plugged
           || (_acSeen == plugged && Environment.TickCount64 - _acFlippedAt >= PowerFlipConfirmMs);

    /// <summary>
    /// 起插电探测定时器（<see cref="Start"/> 里调，只起一次）。
    /// </summary>
    private void StartPowerProbe()
    {
        _acProbe ??= new System.Threading.Timer(_ => ProbeAcLine(), null, 250, 250);
    }

    /// <summary>
    /// 电池上每 250 ms 看一眼有没有回插：看到就立刻叫醒采样线程。
    ///
    /// 连续两次看到插电才叫（约 0.25~0.5 秒），避免把单次读数抖动当成真插电；
    /// 叫醒后 <see cref="WatchPowerSource"/> 在同一拍里恢复原档，不再等 2.5 秒确认门。
    /// </summary>
    private void ProbeAcLine()
    {
        if (!_running) return;
        if (!_onBattery)
        {
            // 插着电时归零：下次真拔电后再回插，仍要重新连续确认两次。
            _acProbeLatch.Reset();
            return;
        }
        if (!_acProbeLatch.Observe(SystemSensors.AcPlugged())) return;
        Console.WriteLine(Loc.T("[perf] 检测到适配器回插：立即唤醒采样，恢复原档"));
        _wake.Set();
    }

    /// <summary>
    /// 每拍采样之后看一眼电源状态（<see cref="Loop"/> 里调）。
    /// 只在**状态翻转**那一拍动手，平时只做一次布尔比较。
    /// </summary>
    private void WatchPowerSource(JsonObject snap)
    {
        // 台式机 / 读不到电池：没有"插拔"这回事
        if (snap["battery"] is not JsonObject batt || !Truthy(batt["present"])) return;
        if (batt["plugged"] is not JsonValue pv) return;
        var plugged = Truthy(pv);

        // EC 这一帧没读到档位（认不出的 APMD 也是 null）⇒ 不知道现在是什么档，别乱切
        var mode = Str((snap["perf"] as JsonObject)?["mode"]);

        // ---- ⓪ 先过确认门：单拍读数不算插拔（见 PowerFlipConfirmMs）----
        var now = Environment.TickCount64;
        if (_acSeen != plugged)
        {
            // 上一拍还在观察、而"已确认的值"正好就是现在这个 ⇒ 观察被打断了，是一次抖动
            if (_acSeen is not null && _acConfirmed == plugged)
                Console.WriteLine(Loc.T($"[perf] 电源读数只闪了 {now - _acFlippedAt} ms 就恢复了，已忽略：不切档"));

            _acSeen = plugged;      // 新读数：重新计时
            _acFlippedAt = now;
            if (_acConfirmed != plugged)
            {
                // 回插方向不走 2.5 秒确认门。那 2.5 秒是为本机偶发的 ACLineStatus=0
                // （插着电却报电池）准备的，只可能误判"拔掉"；误判"插上"没有观测到。
                // 电池档一拍就是 2 秒，再等两拍确认，用户看到的就是"插上电好几秒才恢复"。
                // 真抖动仍由上游 250 ms 插电探测的"连续两次"挡一道。
                if (!plugged) return;               // 拔电方向：继续观察
                _acConfirmed = true;
            }
        }
        if (!PowerModePolicy.FlipConfirmed(_acConfirmed, plugged, now, _acFlippedAt, PowerFlipConfirmMs))
            return;                                                     // 还没看清，再等几拍
        if (_acConfirmed != plugged) _acConfirmed = plugged;            // 连续保持够了 ⇒ 认账

        if (_acPlugged is not { } prev)
        {
            _acPlugged = plugged;       // ① 首帧只建基线
            return;
        }

        if (prev == plugged)
        {
            // 电池上用户自己换了档 ⇒ 之前记的"插回电恢复"作废（别拿旧档覆盖他的选择）
            if (!plugged && PowerModePolicy.UserTookOver(mode, RememberedBeforeBattery(out _)))
            {
                Console.WriteLine(Loc.T($"[perf] 电池上已手动切到 {mode}：插回适配器时不再恢复旧档"));
                _autoPerfBefore = null;
                // 只销"拔电"那笔账：确认这笔账确实属于拔电自动切档，别误删别的记录。
                if (LoadAutoState() is { Reason: "ac" }) ClearAutoState();
            }
            return;
        }

        // ---- 到这里 = 逮到了一次真实的翻转 ----
        // ⚠️ `_acPlugged` **必须"办完这次再提交"**。旧写法在判断之前就写死了：
        //    只要这一拍恰好读不到档位（EC 通道偶发失败 ⇒ status.perf 整段为 null），
        //    或者被 5 秒防抖挡一下，这次插拔就被永久吃掉了 —— 之后 `prev == plugged`
        //    恒成立，再也不会处理。用户看到的是"偶尔拔了电没切办公"，还复现不出来。
        if (plugged)
        {
            // 与拔电分支同一条纪律：这一拍没读到档位（EC 通道偶发失败 ⇒ status.perf
            // 整段为 null）就下一拍再看。否则 TargetOnAc 回 null 会走下面的
            // `_acPlugged = true`，把这次插电**永久吃掉** —— 用户手动切过的档位
            // 再也不会被恢复，而 _autoPerfBefore 还一直挂着。
            if (mode is null) return;

            // 「拔电前那一档」有两个来源：内存（本进程里真拔过电），以及**落盘的那笔账**
            // （程序在电池上重启过，内存里是空的 —— 重启时刻意没有撤销它，
            //  见 AppState.AutoLink.cs 的 RestoreAutoStateOnStartup）。
            var remembered = RememberedBeforeBattery(out var fromFile);

            var target = PowerModePolicy.TargetOnAc(remembered, mode);
            if (target is null)
            {
                // 没记过原档 / 本来就在原档 ⇒ 这次插电不用动，这笔账也就结清了
                // （不结清的话它会一直躺到下次开机，再被判一次"要不要恢复"）。
                if (fromFile) ClearAutoState();
                _acPlugged = true;
                return;
            }

            var outcome = ApplyAutoMode(target, remembered, toBattery: false);
            if (outcome == AutoWrite.Retry) return;
            _autoPerfBefore = null;             // 一次性：成败都不再等下一次插拔
            // ⚠️ 盘上那笔账要跟着一起结清（2026-12-10 审查）：`_autoPerfBefore` 一清空，
            //    `RememberedBeforeBattery` 就改成回头看文件。留着它，这笔**已经作废**的旧账
            //    会被下一次拔插当成"拔电前的那一档"再恢复一次，开机那条路也会再判一次 ——
            //    上面 target==null 那一支已经按同一条规矩清了（"不然它会一直躺到下次开机"）。
            //    写成功时 ApplyAutoMode 自己已经清过，重复清是幂等的。
            if (fromFile) ClearAutoState();
            _acPlugged = true;
            return;
        }

        var to = PowerModePolicy.TargetOnBattery(mode);
        if (to is null)
        {
            if (mode is null) return;           // 这一拍没读到档位：下一拍再看，别吃掉这次拔电
            _acPlugged = false;                 // 本来就在办公档 ⇒ 不需要写
            return;
        }

        switch (ApplyAutoMode(to, mode, toBattery: true))
        {
            case AutoWrite.Done:
                _autoPerfBefore = mode;         // 只有真写成才记（失败不记，免得插回电时误恢复）
                _acPlugged = false;
                return;

            case AutoWrite.Retry:
                return;                         // 不提交，下一拍重试

            default:                            // GaveUp：这次插拔认了，别每秒重试刷日志
                _acPlugged = false;
                return;
        }
    }

    /// <summary>
    /// 真去写 EC（+ 顺带切电源计划）。返回值告诉调用方"这次到底算不算处理完了"，
    /// 据此决定要不要记住旧档、以及要不要在下一拍重试。
    /// </summary>
    private AutoWrite ApplyAutoMode(string target, string? from, bool toBattery)
    {
        if (!AutoOfficeOnBattery) return AutoWrite.GaveUp;   // 开关关着 = 这次插拔不管

        var label = ModeLabelOf(target);
        var why = toBattery ? "已拔掉适配器" : "已接回适配器";

        // 门挡着就**说清是哪一道**（只在真的发生插拔时打一行，不是每秒刷）：
        // 否则用户打开开关拔了电，什么都看不到，只能猜"是不是没生效"。
        // 唯一的例外是防抖：那是"等一拍还会再来"的瞬时原因，日志只打头一次。
        //
        // ⚠️ 这道防抖**只挡拔电方向**（2026-12-04）：插电恢复是在撤销我们自己刚才那次
        //    自动切档，排进 5 秒队里毫无道理 —— 表现就是"插上电了还挂着办公档，
        //    过几秒才跳回狂暴"，用户看到的是插电后又切了一次档。
        //    真正抖动（插头反复通断）由上游 2.5 秒确认门挡。
        if (toBattery && Environment.TickCount64 - _lastAutoSwitchAt < AutoSwitchMinGapMs)
        {
            if (!_gapLogged)
            {
                _gapLogged = true;
                Console.WriteLine(Loc.T($"[perf] {why}，本来要切到「{label}」，先等一拍：")
                                  + Loc.T("距上次自动切换不到 5 秒（插头在反复通断？）"));
            }
            return AutoWrite.Retry;
        }
        _gapLogged = false;

        var dev = Current;
        if (!dev.WritesAllowed) return Skipped("EC 写入未开启（机型未适配，或「EC 控制」被关掉）");
        if (!_ec.WritesEnabled) return Skipped("进程内部 EC 总闸是关的");
        if (!Truthy(dev.Caps()["perf_modes"])) return Skipped("本机型没有性能模式可切（caps.perf_modes 为空）");
        if (ModeNumber(target) is not { } number) return Skipped($"不认识的目标档位「{target}」");

        // 自动切档不是用户选择：告知快捷键差分不要把这次变化当成按 FN 写进 last_mode
        //（否则拔电切一次办公，下次开机就按办公档恢复，GPU 功耗被压回默认）。
        _hotkey.BeginAutoPerfMode(target);
        var applied = false;
        try
        {
            // ⚠️ arm 不是"多余的一步"：0x0300 是高危命令，写守卫见到没授权就拒绝。
            //    用户打开这颗开关 = 提前给了这次授权；ttl 只放 10 秒，过期不续。
            _ec.Arm(PerfCmd, ttl: 10);

            // ⚠️ mirrorOem:false —— 自动切档**不写**原厂 ModeBeforeDC。
            //    那个键是原厂「插电恢复拔电前那一档」的基准，原厂自己在 DC 模式下
            //    切办公也刻意不写它（PowerLineStatusCheck 的 Offline 分支）。
            //    我们拔电若写成 office(2)，插电时原厂会按它恢复成办公，和这里的
            //    `_autoPerfBefore` 恢复逻辑对着干。用户主动切档的镜像由 SetPerfMode 默认值做。
            var written = _ec.SetPerfMode(number, mirrorOem: false);
            _lastAutoSwitchAt = Environment.TickCount64;   // 写过就计一次（防抖），成不成再说
            if (!Truthy(written["ok"]))
                return Fail("EC 拒绝写入：" + (Str(written["error"]) ?? "原因未知"));

            // ③ 读回校验：只认 EC 里的 APMD 真的变成了目标值
            var want = ApmdOf(target);
            var got = (int)_ec.ReadPerfApmd();
            if (want is { } w && got != w)
                return Fail($"写入后回读不一致（期望 APMD {w}，实际 {got}）");
            applied = true;              // EC 已确认落到目标档：后续收尾失败也不能让差分把它记成用户选择

            // 记账（2026-11-28）：自动切档的"原来那一档"以前只在内存里，程序崩一次就再也
            // 还不回去（见 AppState.AutoLink.cs 的 RestoreAutoStateOnStartup）。
            // 插回电恢复成功 = 这笔账结清。
            if (toBattery) SaveAutoState("ac", target, from);
            else ClearAutoState();

            Console.WriteLine(toBattery
                ? $"[perf] {why}：{from ?? "?"} → {label}（APMD={got}）"
                : Loc.T($"[perf] {why}：恢复成 {label}（APMD={got}）"));

            SyncPlanFor(target);        // 与手动切档同一条规矩：EC 写成了才跟电源计划
            _hotkey.ShowOsd("perf", "性能模式", label, null, HotKey.HotkeyService.PerfLevel(target), 3);
            return AutoWrite.Done;
        }
        catch (Exception e)
        {
            return Fail(e.Message);
        }
        finally
        {
            _hotkey.EndAutoPerfMode(target, applied);
        }

        AutoWrite Fail(string reason)
        {
            Console.Error.WriteLine(Loc.T($"[perf] {why}，自动切到「{label}」失败：{reason}")
                                    + Loc.T("（模式没变，风扇曲线仍是原来那一档）"));
            return AutoWrite.GaveUp;
        }

        AutoWrite Skipped(string reason)
        {
            Console.WriteLine(Loc.T($"[perf] {why}，本来要切到「{label}」，跳过：{reason}"));
            return AutoWrite.GaveUp;
        }
    }

    /// <summary>
    /// 跟着档位切 Windows 电源计划（`presets.perf.modes[档].plan`）。
    /// 失败只记日志：计划没切到位不该把"模式已切好"这件事报成失败。
    ///
    /// 受性能页的「切模式时同步切换电源计划」开关控制（`presets.perf.follow_power_plan`，默认开）：
    /// 关掉即隔离 —— 切档只写 EC，电源计划原样保留。与界面 / FN 键两条路同一个开关。
    /// </summary>
    private void SyncPlanFor(string modeKey)
    {
        var want = Str(_model.Get("perf", "modes", modeKey, "plan"))?.Trim();
        if (string.IsNullOrEmpty(want)) return;
        if (!FollowPowerPlan)
        {
            Console.WriteLine(Loc.T($"[perf] 电源计划联动已隔离，保留当前计划（只切了「{ModeLabelOf(modeKey)}」）"));
            return;
        }

        try
        {
            var plans = PowerPlans.List();
            var active = Str(plans["active"]);

            // 同名多条时由 PickByName 给确定性答案（本机「高性能」就有两条，见那个函数的注释）。
            // 以前的写法是"遇到第一个同名就 break" ⇒ 切到哪条取决于 powercfg 的输出顺序。
            var candidates = plans["plans"] is JsonArray list
                ? list.OfType<JsonObject>()
                      .Select(po => (Guid: Str(po["guid"]), Name: Str(po["name"])))
                      .ToList()
                : [];

            var guid = PowerPlans.PickByName(candidates, want, active, out var matches);

            if (guid is null)
            {
                Console.Error.WriteLine(Loc.T($"[perf] 没找到名为「{want}」的电源计划，跳过切换"));
                return;
            }
            if (matches > 1)
            {
                Console.WriteLine(Loc.T($"[perf] 有 {matches} 个同名「{want}」电源计划，用 {guid}")
                                  + $"（{(guid == active ? "正在用的那条" : PowerPlans.IsStock(guid) ? "系统自带的那条" : "列表里第一条")}）");
            }
            if (guid == active) return;        // 已经在用的计划不必再 setactive（会整套重放）

            var r = PowerPlans.SetActive(guid);
            if (!Truthy(r["ok"]))
                Console.Error.WriteLine(Loc.T($"[perf] 电源计划切到「{want}」失败：")
                                        + (Str(r["error"]) ?? r.ToJsonString()));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T("[perf] 切电源计划异常：") + e.Message);
        }
    }

    /// <summary>目标档位在配置里的 APMD 值（读回校验用；没有配置就给 null = 不做数值比对）。</summary>
    private int? ApmdOf(string modeKey)
        => _model.Get("perf", "modes", modeKey, "apmd") is JsonNode n && Bounds.TryToDouble(n, out var v)
            ? (int)v
            : null;

    /// <summary>档位键 → 写入用的索引（1/2/3，与 `EcHal.SetPerfMode` 的入参一致）。</summary>
    private static int? ModeNumber(string key) => key switch
    {
        "office" => 1,
        "game" => 2,
        "beast" => 3,
        _ => null,
    };

    /// <summary>档位中文名（OSD 用）。⚠️ 与 PerfView / HotkeyService 那两处同义，改文案三处一起改。</summary>
    private static string ModeLabelOf(string key) => key switch
    {
        "office" => "办公模式",
        "game" => "游戏模式",
        "beast" => "狂暴模式",
        _ => key,
    };

    // ================================================================ 开机恢复上次档位

    /// <summary>
    /// 开机恢复的等待窗口：EC 在这段时间里一直读不到档位就放弃。
    /// 65 秒 = 采样 1 秒/拍（电池 2 秒）留足余量，又不至于「开机半分钟后突然写一次 EC」。
    /// </summary>
    private const int BootModeRestoreWindowMs = 65_000;

    /// <summary>开机恢复只尝试一次成功（或到达确定结论）；瞬时失败在窗口内退避重试。</summary>
    private bool _bootModeDone;

    /// <summary>本次开机已经尝试过几次恢复写档（诊断与退避用）。</summary>
    private int _bootRestoreAttempts;

    /// <summary>下一次允许重试的时刻（`TickCount64`）。</summary>
    private long _bootRestoreRetryAt;

    /// <summary>
    /// 开机恢复窗口的起点（`TickCount64`；0 = 还没被原厂占用推迟过）。
    /// 原厂控制中心占用 EC 时读不到档位 / 写不了档是预期中的等待，不是故障：
    /// 这段时间窗口不计时，从原厂退出那一刻起重新给 65 秒，免得原厂开机自启跑几分钟、
    /// 退出时窗口早已过期，显卡功耗墙永远得不到重放。
    /// </summary>
    private long _bootRestoreWindowMark;

    // ---------------------------------------------------------------- 睡眠唤醒后重放档位

    /// <summary>唤醒后等 EC / 显示栈就绪再重放（与背光唤醒补写的 3 秒错开）。</summary>
    private const int ResumePerfReplayDelayMs = 4_000;

    /// <summary>唤醒重放的等待窗口：EC 在这段时间里一直读不到档位 / 写不进去就放弃。</summary>
    private const int ResumePerfReplayWindowMs = 65_000;

    /// <summary>唤醒重放待办时刻（`TickCount64`；0 = 无待办）。</summary>
    private long _resumePerfReplayAt;

    /// <summary>唤醒重放窗口起点（`TickCount64`；0 = 还没开始计时）。</summary>
    private long _resumePerfWindowStart;

    /// <summary>本次唤醒已经尝试过几次（日志与退避用）。</summary>
    private int _resumePerfAttempts;

    /// <summary>下一次允许重试的时刻（`TickCount64`）。</summary>
    private long _resumePerfRetryAt;

    /// <summary>
    /// 允许在采样线程里动手（只有常驻服务实例才置 true，见 Program）。
    /// 截图 / 自检实例与常驻实例同进程共存，让它们也写就是把同一条命令来回发。
    /// </summary>
    public bool BootModeRestoreAllowed { get; set; }

    /// <summary>
    /// 开机后把用户上次选的性能档位重新下发（EC 的 APMD 不跨重启保持）。
    ///
    /// 实测（2026-12-07）：隐星 G16 Pro（RTX 5070 Ti）开机后显卡只有 100 W，
    /// 在性能页点一次「狂暴模式」才回到 145 W。根因不在显卡 —— EC 档位停在固件默认，
    /// 而 GPU 的 TGP 墙由固件**按档位**给：档位没下发，墙就一直是默认那份。
    ///
    /// 2026-12-16 机械师曙光16 反馈补充：热重启（重启）时 EC 的 APMD 会保留上一档
    /// （读回已是狂暴、界面也显示狂暴），但显卡功耗墙仍被固件重置为默认约 90 W，必须
    /// 真正写一次 0x0300 才重设；关机再开机 APMD 复位成别的档反而没事。所以恢复规则是
    /// **只要插着电且 last_mode 有效就重放一次**，与 EC 当前读回是否已经相同无关
    /// （<see cref="PowerModePolicy.BootRestoreTarget"/>）—— 原厂控制中心也是开机无条件重放。
    ///
    /// **固定行为，没有开关**：开机就该是用户上次选的那一档。`last_mode` 缺失时
    /// （「恢复出厂」会把它清掉），先沿用原厂控制中心记在注册表 `ModeBeforeDC` 里的最后档
    /// （原厂重启后也是按它重放 0x0300，不靠 EC 跨重启保持）；原厂也没有记录时，若 EC
    /// 当前读回是游戏 / 狂暴这类非默认档，则按当前档同档重放一次 0x0300，把固件按档给的
    /// 显卡功耗墙重设到位 —— 不改用户可见档位。
    /// 「开机一个字节都不写」仍管**两处都没有记忆、且 EC 停在默认办公档**的机器：
    /// 从没选过档，开机仍然零写入。
    ///
    /// 边界：
    ///   · **只认已确认的供电形态**：`ACLineStatus` 偶发拿电池 1~2 秒，刚开机电池驱动也可能
    ///     还没就绪（`plugged` 缺席）—— 没确认前只等待，不写成"在用电池"直接放弃；
    ///   · 写档阶段的瞬时失败（EC 忙碌 / 通道争用 / 回读没落地）在窗口内退避重试，
    ///     静态闸门（总闸关 / 非管理员 / 没命令表）才立刻收手；
    ///   · **只在插着适配器时做**：电池上恢复狂暴等于替用户拉功耗，插电后的那份恢复
    ///     归拔电切办公那套逻辑（`_autoPerfBefore`），两边别抢；
    ///   · 走 <see cref="SwitchModeForAuto"/>：四道门 → arm → 写 → 读回 APMD，并把这次
    ///     用户自己选过的档位同步进原厂 `ModeBeforeDC`（免得原厂稍后启动按旧值覆盖）；
    ///     `reason = "restore"` 不落 `auto-switch.json`（不留残账）；
    ///   · 本拍刚被崩溃恢复 / 插电恢复写过档就跳过：快照里还是旧值，别重复发一条命令。
    /// </summary>
    private void RestoreLastModeOnBoot(string? currentMode, bool? plugged, bool autoWroteThisTick)
    {
        if (_bootModeDone || !BootModeRestoreAllowed) return;
        // 自定义自动化已生效、且规则本身会切档 ⇒ 不再用通用的「上次选的档位」覆盖规则选的档位；
        // 否则开机 65 秒窗口里的重试会把规则档位抢回去，而规则仍显示「生效中」。
        // 只调亮度 / CPU / 电源计划的规则不抢档位，开机重放照常做（否则档位派生的显卡墙会掉回默认）。
        if (HasActiveAutomationRule && ActiveAutomationSwitchesMode)
        {
            _bootModeDone = true;
            Console.WriteLine(Loc.T("[perf] 开机恢复档位：自定义自动化已生效，按规则走，不再重放 last_mode"));
            return;
        }

        // 原厂控制中心占用 EC ⇒ 读不到档位 / 写不了档是预期中的等待，窗口暂停计时；
        // 原厂退出后从那一刻重新给满 65 秒（见 _bootRestoreWindowMark）。
        if (_ecBlock is not null)
        {
            _bootRestoreWindowMark = Environment.TickCount64;
            return;
        }
        var windowStart = Math.Max(_startedTick, _bootRestoreWindowMark);
        if (Environment.TickCount64 - windowStart > BootModeRestoreWindowMs)
        {
            _bootModeDone = true;
            if (_bootRestoreAttempts > 0)
                Console.WriteLine(Loc.T($"[perf] 开机恢复档位：{BootModeRestoreWindowMs / 1000} 秒内重试 ")
                                  + Loc.T($"{_bootRestoreAttempts} 次仍未成功，这次开机不再重试"));
            else if (currentMode is null)
                Console.WriteLine(Loc.T("[perf] 开机恢复档位：等不到 EC 报出当前档位，这次开机不动硬件"));
            else if (plugged is null)
                Console.WriteLine(Loc.T("[perf] 开机恢复档位：等不到确认过的供电形态，这次开机不动硬件"));
            return;
        }
        if (currentMode is null) return;        // EC 还没就绪，下一拍再看
        if (autoWroteThisTick) return;          // 本拍刚写过，下一拍按新值判断

        var last = Str(_model.Get("perf", "last_mode"));
        // 原厂控制中心把最后在插电时选的档记在注册表 ModeBeforeDC，重启后按它重放 0x0300
        // （不靠 EC 跨重启保持）。本程序还没有档位记忆（刚换用 / 恢复出厂清掉）时沿用原厂记录；
        // 两边记忆不一致时由 BootRestoreTarget 按 EC 当前读回裁决（原厂后来切过档就 EC=原厂那份）。
        var oemLast = _ec.ReadOemPerfApmd() is { } oemApmd ? _ec.PerfModeKey(oemApmd).Key : null;
        var want = PowerModePolicy.BootRestoreTarget(last, currentMode, oemLast);
        if (want is null)
        {
            _bootModeDone = true;
            if (last is null)
                Console.WriteLine(Loc.T("[perf] 开机恢复档位：还没有选过档位，不动硬件"));
            // currentMode 在方法开头已判过空，这里只可能是 last_mode 被写成了认不出的值。
            // 原来那句「没读到当前档位」永远走不到，用户手改坏配置后开机什么都没发生也没有线索。
            else
                Console.WriteLine(Loc.T($"[perf] 开机恢复档位：last_mode「{last}」不是已知档位，不动硬件"));
            return;
        }

        // ⚠️ `plugged` 传进来的是**已确认**的供电形态（null = 还没确认，见 AppState.Loop）：
        //    刚开机 `GetSystemPowerStatus` 可能还没填好，或偶发把插电报成电池一秒多。
        //    把 null 当成"在用电池"直接收手，就是"重启后 GPU 被限住、点一次狂暴才恢复"的根因之一。
        switch (PowerModePolicy.BootPower(plugged))
        {
            case PowerModePolicy.BootPowerVerdict.Wait:
                return;                         // 下一拍再看，超出窗口按上面的超时收场
            case PowerModePolicy.BootPowerVerdict.SkipBattery:
                _bootModeDone = true;
                Console.WriteLine(Loc.T("[perf] 开机恢复档位：当前用电池，跳过（不替你拉功耗）"));
                return;
        }

        var now = Environment.TickCount64;
        if (now < _bootRestoreRetryAt) return;
        if (_bootRestoreAttempts == 0)
        {
            // 同档也要重放：热重启后 EC 的 APMD 保留、界面读回已是这一档，但显卡 TGP 墙
            // 仍是固件默认（见 PowerModePolicy.BootRestoreTarget）。日志要写清为什么还写一次。
            var usedLast = string.Equals(want, last, StringComparison.Ordinal);
            var usedOem = !usedLast && string.Equals(want, oemLast, StringComparison.Ordinal);
            if (usedLast && last == currentMode)
                Console.WriteLine(Loc.T($"[perf] 开机恢复档位：EC 读回已是 {ModeLabelOf(want)}，仍重放一次 0x0300")
                                  + Loc.T("（固件按写档重设显卡功耗墙）"));
            else if (usedLast)
                Console.WriteLine(Loc.T($"[perf] 开机恢复档位：{currentMode} → {ModeLabelOf(want)}（上次选的档位）"));
            else if (usedOem)
                Console.WriteLine(Loc.T($"[perf] 开机恢复档位：沿用原厂记录的 {ModeLabelOf(want)}，重放一次 0x0300")
                                  + Loc.T("（固件按写档重设显卡功耗墙）"));
            else
                Console.WriteLine(Loc.T($"[perf] 开机恢复档位：没有档位记忆，按 EC 当前档位 {ModeLabelOf(want)} 重放一次 0x0300")
                                  + Loc.T("（固件按写档重设显卡功耗墙）"));
        }
        else
            Console.WriteLine(Loc.T($"[perf] 开机恢复档位：重试第 {_bootRestoreAttempts + 1} 次：")
                              + $"{currentMode} → {ModeLabelOf(want)}");
        _bootRestoreAttempts++;
        // 有生效中的规则（它不切档、但可能设了电源计划）时只重放 EC 档位，不跟电源计划 ——
        // 否则 SyncPlanFor 会把规则刚设定的计划覆盖成档位默认那条。
        var outcome = SwitchModeForAuto(want, "开机恢复上次选定的性能档位", "restore",
                                        bootReplay: true, syncPlan: !HasActiveAutomationRule);
        if (outcome == AutoWrite.Done) { _bootModeDone = true; return; }
        if (outcome == AutoWrite.GaveUp) { _bootModeDone = true; return; }   // 静态闸门，重试无意义

        // 瞬时失败：退避后再试（1 / 2 / 4 / 4 … 秒），总时长仍受上面的开机窗口限制。
        _bootRestoreRetryAt = now + (_bootRestoreAttempts switch { 1 => 1000, 2 => 2000, _ => 4000 });
    }

    // ================================================================ 睡眠唤醒后重放档位

    /// <summary>
    /// 睡眠 / 休眠唤醒（<see cref="DetectResume"/> 判定到墙钟跳变）时调用：挂一个待办，
    /// 交给采样线程在 EC / 显示栈就绪后按用户记忆重放一次 0x0300。
    ///
    /// S3 醒来时 EC 会重新初始化（灯效回上电默认、0x0205/0x0206 被清），性能档与固件
    /// 按档给的显卡 TGP 墙同样可能被复位 —— 不补这一枪，显卡会掉回默认约 90 W。
    /// 这里只记时刻、不碰硬件（<see cref="DetectResume"/> 跑在计时器线程，写 EC 留在采样线程）。
    /// </summary>
    private void MarkResumePerfReplay()
    {
        if (!BootModeRestoreAllowed) return;
        if (Interlocked.Read(ref _resumePerfReplayAt) != 0) return;   // 一次唤醒可能连发几次跳变
        Interlocked.Exchange(ref _resumePerfReplayAt,
                             Environment.TickCount64 + ResumePerfReplayDelayMs);
    }

    /// <summary>
    /// 采样拍里的唤醒重放（由 <see cref="MarkResumePerfReplay"/> 挂起）。四道门 / arm / 读回全走
    /// <see cref="SwitchModeForAuto"/>，只插电时做（电池上不替用户拉功耗），不碰电源计划
    /// （醒来后用户或规则可能刚设过计划）。规则切过档时按规则档重放 —— 规则不会因为
    /// 唤醒而重新下发，这里不能像开机那样让位。
    /// </summary>
    private void ReplayPerfAfterResume(string? currentMode, bool? plugged)
    {
        var at = Interlocked.Read(ref _resumePerfReplayAt);
        if (at == 0 || !BootModeRestoreAllowed) return;
        var now = Environment.TickCount64;
        if (now < at) return;

        // 原厂占用 EC：等它退出再开始计时（与开机恢复同一口径），否则窗口会在占用期间耗尽。
        if (_ecBlock is not null)
        {
            _resumePerfWindowStart = now;
            return;
        }
        if (_resumePerfWindowStart == 0) _resumePerfWindowStart = now;
        if (now - _resumePerfWindowStart > ResumePerfReplayWindowMs)
        {
            Console.WriteLine(Loc.T($"[perf] 睡眠唤醒恢复档位：{ResumePerfReplayWindowMs / 1000} 秒内未成功，不再重试"));
            ClearResumePerfReplay();
            return;
        }
        if (currentMode is null) return;            // EC 还没就绪，下一拍再看

        var last = Str(_model.Get("perf", "last_mode"));
        var oemLast = _ec.ReadOemPerfApmd() is { } oemApmd ? _ec.PerfModeKey(oemApmd).Key : null;
        var ruleMode = HasActiveAutomationRule ? ActiveAutomationMode : null;
        var want = ruleMode ?? PowerModePolicy.BootRestoreTarget(last, currentMode, oemLast);
        if (want is null)
        {
            ClearResumePerfReplay();
            return;
        }

        switch (PowerModePolicy.BootPower(plugged))
        {
            case PowerModePolicy.BootPowerVerdict.Wait:
                return;                             // 供电形态还没确认，下一拍再看
            case PowerModePolicy.BootPowerVerdict.SkipBattery:
                Console.WriteLine(Loc.T("[perf] 睡眠唤醒恢复档位：当前用电池，跳过（不替你拉功耗）"));
                ClearResumePerfReplay();
                return;
        }

        if (now < _resumePerfRetryAt) return;
        if (_resumePerfAttempts == 0)
            Console.WriteLine(Loc.T($"[perf] 睡眠唤醒：按 {ModeLabelOf(want)} 重放一次 0x0300")
                              + Loc.T("（固件按写档重设显卡功耗墙）"));
        else
            Console.WriteLine(Loc.T($"[perf] 睡眠唤醒恢复档位：重试第 {_resumePerfAttempts + 1} 次：")
                              + $"{currentMode} → {ModeLabelOf(want)}");
        _resumePerfAttempts++;
        var outcome = SwitchModeForAuto(want, "睡眠唤醒恢复性能档位", "restore",
                                        bootReplay: true, syncPlan: false);
        if (outcome is AutoWrite.Done or AutoWrite.GaveUp) { ClearResumePerfReplay(); return; }
        _resumePerfRetryAt = now + (_resumePerfAttempts switch { 1 => 1000, 2 => 2000, _ => 4000 });
    }

    private void ClearResumePerfReplay()
    {
        Interlocked.Exchange(ref _resumePerfReplayAt, 0);
        _resumePerfWindowStart = 0;
        _resumePerfAttempts = 0;
        _resumePerfRetryAt = 0;
    }

    /// <summary>
    /// 一次性清理（2026-12-07）：删掉短命的 `presets.perf.restore_on_boot`。
    ///
    /// 这个键只存在过一版（"开机恢复上次档位"的可开关版本），现在改成固定行为、不再有开关。
    /// 老配置里留着它，`/api/model` 会吐一个没人读的字段，打包时的契约自测也会因为
    /// "DTO 里没有这个字段"而报多字段。幂等：没有这个键就一个字节都不写。
    /// </summary>
    private void PurgePerfRestoreKey()
    {
        if (_model.Get("perf") is not JsonObject perf || !perf.Remove("restore_on_boot")) return;

        _model.Save();
        Console.WriteLine(Loc.T("[perf] 已清掉 presets.perf.restore_on_boot（开机恢复档位改为固定行为，不再有开关）"));
    }
}
