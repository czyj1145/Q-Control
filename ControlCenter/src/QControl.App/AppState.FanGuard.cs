using System.Text.Json.Nodes;
using QControl.Core.FanCurve;
using QControl.Core.Safety;

namespace QControl.App;

/// <summary>
/// AppState 分片：**风扇卡死自救**（判据见 <see cref="FanStuckGuard"/>）。
///
/// <para>
/// 场景：用户**没有**开「手动风扇转速」（绝大多数人 —— 默认就是让 EC 固件调速，
/// 或者开着软件曲线跑 auto）。这时候风扇如果卡在一个转速不动 —— 最典型的是
/// 「84 °C 还 1500 RPM」「写 30/90/100 回显都对、转速一点不动」—— 只能靠睡眠唤醒
/// 或重启才恢复，用户根本没别的办法。
/// </para>
///
/// <para>
/// <b>两级自救</b>（2026-11-18 用户定："交给 EC 时如果还是无效，就交给控制中心，
/// 软件控制风扇"）：
/// <list type="number">
/// <item><b>交回固件</b>：<c>0x0206=0</c> + 三路 UFA=<c>0xFF</c>
///   （见 <c>EcHal.ReleaseToEc</c>；实测 8 秒内 1497→3802 RPM 回到固件自己的曲线）。
///   原本曲线在跑的话紧接着重新接管（第一次写 UFA 前 <c>EnsureFanControl</c> 会重新置
///   <c>0x0206=1</c>）。</item>
/// <item><b>软件接管</b>：交回后 30 秒转速还是一动不动 ⇒ 固件也管不了，这一轮直接
///   `Start(force:true)` 由控制中心按曲线写转速（**不改**用户的 `curve_enabled`，
///   只在 `/api/fancurve` 的 `guard.forced` 上标出来）。</item>
/// </list>
/// 全程**不写"猜的转速"** —— 写一个值只会把风扇重新钉住，那正是事故形态本身。
/// </para>
///
/// <para>
/// 五道闸门，缺一不可（宁可不动手，也不替用户乱写）：
/// <list type="number">
/// <item>用户开着**手动风扇**（`mode=manual`）⇒ 一律不动 —— 那是他钉的转速，
///   "卡住"是他的选择，不是故障；</item>
/// <item>正在「观察原厂」/ 一键采集 ⇒ 不动，那段时间的 EC 写会污染采集包；</item>
/// <item>EC 写入总闸关 / 机型不允许写 / 非管理员 ⇒ 写了也不生效，只报不自救；</item>
/// <item>转速读数为 0 ⇒ 不判（风停或没有转速传感器，写 UFA 也救不回来）；</item>
/// <item>同一段卡死最多 3 次、间隔递增（180 / 360 / 540 秒；交回固件后如果仍卡，
///   第二次提前到 30 秒）⇒ 反复无效说明是真故障，停下来报，不要每 3 分钟折腾一次风扇。</item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ **不弹 OSD**（2026-11-18 用户定）：自救是后台动作，用户没在操作时突然亮一块屏幕
/// 反而像出事。痕迹只留 `[fanguard]` 日志 + `/api/fancurve` 的 `guard` 段，
/// 复盘时按时间戳对得上。
/// </para>
/// </summary>
public sealed partial class AppState
{
    private readonly FanStuckGuard _fanGuard = new();
    private FanGuardVerdict _fanGuardVerdict = FanGuardVerdict.None;
    private double _guardLastRescueAt;
    private bool _guardLastRescueOk;
    private string? _guardLastRescueKind;     // "release" = 交回固件 / "software" = 软件接管
    private string? _guardLastError;
    private bool _guardStuckLogged;           // 这一段卡死只在判定那一刻打一行，别每秒刷屏

    /// <summary>下一次自救直接走"软件接管"（上一次交回固件已经证明无效）。</summary>
    private bool _guardEscalateNext;

    /// <summary>现在处于"固件失效 ⇒ 控制中心强制接管"的状态（用户的 curve_enabled 没改）。</summary>
    private bool _guardForced;

    /// <summary>
    /// 强制接管被中断后允许自动接回的次数。几次都起不来 = 写入/权限有确定性问题，
    /// 再试只是每拍刷一行失败日志（那时交回下一轮卡死判定，它有自己的冷却与配额）。
    /// </summary>
    private const int ForcedRestartLimit = 3;

    private int _forcedRestarts;

    /// <summary>
    /// 用户明确"收手"了（关「自定义风扇」/ 关 EC 总闸）：结束强制接管态。
    /// 必须由调用方显式调，不能靠"看到引擎停了"去推 —— 强制接管态的
    /// `curve_enabled` 本来就是 false，与"用户关掉了曲线"在配置上完全一样。
    /// </summary>
    internal void ClearGuardForced()
    {
        if (!_guardForced && _forcedRestarts == 0) return;
        _guardForced = false;
        _forcedRestarts = 0;
        Console.WriteLine(Loc.T("[fanguard] 强制接管已结束（用户动作）"));
    }

    private static double NowSec => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;

    // 仅在模型锁内读取，不让可变节点逃逸到采样线程。
    private JsonObject? GuardConfigLocked =>
        (_model.Presets["fan"] as JsonObject)?["guard"] as JsonObject;

    /// <summary>
    /// 自救总开关（`presets.fan.guard.enabled`，**默认开** —— 它就是给"用户什么都没配"
    /// 的默认态兜底的；关掉等于放任风扇卡死到重启）。
    /// </summary>
    private bool GuardEnabled
    {
        get
        {
            lock (_model.SyncRoot)
                return GuardConfigLocked?["enabled"] is not { } n || Truthy(n);
        }
    }

    /// <summary>
    /// 把用户写在配置里的阈值套进判定器（每拍现读，记事本改完即生效）。
    /// 边界与关系统一交给 Core 的 FanGuardConfig：这张表是手改的，原始值直接赋值
    /// 会让 hot_frozen_s=0 这类手误变成"反复交回风扇"的抖动源（2026-12-13 审查）。
    /// </summary>
    private void ApplyGuardConfig()
    {
        List<string> notes;
        lock (_model.SyncRoot)
        {
            if (GuardConfigLocked is not { } g) return;
            FanGuardConfig.Apply(_fanGuard, g, out notes);
        }

        // 每拍都会套一次：只在纠正结论变化时写一行，别把日志刷满。
        var note = string.Join("；", notes);
        if (note.Length > 0 && note != _fanGuardCfgNote)
        {
            _fanGuardCfgNote = note;
            Console.Error.WriteLine(Loc.T("[fanguard] 配置被纠正：") + note);
        }
        else if (note.Length == 0)
        {
            _fanGuardCfgNote = null;
        }
    }

    private string? _fanGuardCfgNote;

    /// <summary>
    /// 采样线程每拍调一次（在 <see cref="HealFanCurve"/> 之后 —— 自救自己会重新 Start，
    /// 先让自愈把"曲线根本没跑"那种情况处理掉，再来处理"跑着但转速不跟"）。
    /// </summary>
    private void TryFanStuckRescue(JsonObject? snap)
    {
        // ① 总开关
        if (!GuardEnabled)
        {
            if (_fanGuard.Attempts > 0 || _fanGuard.Stuck) _fanGuard.Reset();
            _fanGuardVerdict = FanGuardVerdict.None;
            _guardEscalateNext = false;
            // 自救总开关关掉 = 用户不要这套兜底，强制接管也必须一起收
            // （否则那条引擎会一直按曲线跑，而用户以为自己关掉了自救）。
            // ⚠️ 光清标记不够（2026-12-06 审查 B6）：`curve_enabled` 本来就没被改过，
            //    界面与 `/api/fancurve` 都显示"没在接管"，而引擎线程还在后台按曲线写 UFA。
            //    必须真的 Stop，并且 release:true 把风扇交回 EC 固件。
            if (_guardForced)
            {
                _guardForced = false;
                _forcedRestarts = 0;
                if (_fan.Running)
                {
                    var r = _fan.Stop(release: true);
                    Console.WriteLine(Loc.T("[fanguard] 自救总开关已关：强制接管结束，")
                                      + (r["released"] == null ? Loc.T("本次没写过 UFA，无需交回")
                                         : r["stuck"]?.GetValue<bool>() == true
                                             ? Loc.T("交回固件失败（风扇停在原值）")
                                             : Loc.T("已交回 EC 固件")));
                }
            }
            return;
        }

        // ② 正在「观察原厂」/ 一键采集 ⇒ 连判定都不做：那段时间风扇本来就是
        //    被我们故意停写的，温度摆动 10 度是采集动作造成的，判出来全是噪声。
        //
        //    ⚠️ 采集**整轮**都要挡（2026-11-23 审查发现的漏）：采集会
        //    自己 `Stop(release:false)` 把转速钉住，正好命中「高温不动」；
        //    以前只判 `Observing`（观察原厂那一段），于是自救会在采集途中写 0x0206/0xFF，
        //    把转速 / 温度采样序列打断。
        //    ⚠️ FN+1 一键强冷期间同样连判定都不做：此时 EC 自己的强冷曲线在调速，
        //    若命中「高温卡死」而 ReleaseToFirmware / SoftwareTakeover 走 `Stop` + `Start`，
        //    会清掉让位态并重钉 UFA，打断 EC 强冷；而 FN+1 仍按着时采样线程又会重放交回，
        //    两边来回打架。
        if (Observing || Adopting || _fan.EcHurricane)
        {
            if (_fanGuard.Attempts > 0 || _fanGuard.Stuck) _fanGuard.Reset();
            _fanGuardVerdict = FanGuardVerdict.None;
            _guardEscalateNext = false;
            return;
        }

        // ③ 用户手动钉了转速 ⇒ 完全不管（连"判定"都不做，避免界面报一个他不想听的状态）
        if (_fan.CurveEnabled && _fan.FanMode == "manual")
        {
            if (_fanGuard.Attempts > 0 || _fanGuard.Stuck) _fanGuard.Reset();
            _fanGuardVerdict = FanGuardVerdict.None;
            _guardEscalateNext = false;
            _guardForced = false;
            _forcedRestarts = 0;
            return;
        }

        // ④ "软件接管"态：引擎自己停了（一次 WriteDenied / 偶发异常）**不等于**用户收手了。
        //    这一轮接管是我们主动做的（固件已证明管不了），停在卡死转速上等人来点是最糟的
        //    ⇒ 先按 force 立刻接回来；连着失败几次才放弃，交给下一轮卡死判定。
        //
        //    ⚠️ 用户真正的"收手"动作会**显式**清标记（关「自定义风扇」/ 关 EC 总闸 /
        //    切手动，见 ClearGuardForced 与 ③），不靠"看到引擎停了"去猜 —— 以前正是这么猜的，
        //    一次瞬时写失败就把接管成果丢了，风扇回到卡死转速（2026-11-26 审查）。
        if (_guardForced && !_fan.Running)
        {
            var canRetry = !_fan.CurveEnabled && _fan.FanMode == "auto"
                           && Current.WritesAllowed && _ec.IsAdmin()
                           && _forcedRestarts < ForcedRestartLimit;
            if (canRetry)
            {
                _forcedRestarts++;
                try
                {
                    var r = _fan.Start(force: true);
                    if (r["ok"]?.GetValue<bool>() == true)
                    {
                        Console.WriteLine(Loc.T($"[fanguard] 强制接管中断，已按曲线接回（第 {_forcedRestarts} 次）"));
                        return;      // 这一拍不再往下判卡死
                    }
                }
                catch (Exception e)
                {
                    Console.Error.WriteLine(Loc.T("[fanguard] 强制接管没能接回：") + e.Message);
                }
            }

            _guardForced = false;
            _forcedRestarts = 0;
            Console.WriteLine(Loc.T("[fanguard] 强制接管结束：曲线没能继续运行，交回下一轮卡死判定"));
        }

        var ec = snap?["ec"] as JsonObject;
        if (ec is null) return;

        var r1 = I0(ec["fan1_rpm"]);
        var r2 = I0(ec["fan2_rpm"]);
        var r3 = I0(ec["fan3_rpm"]);
        if (r1 is null && r2 is null && r3 is null) return;   // 这台机器没有转速读数，无从判断

        ApplyGuardConfig();

        // **每一路用自己那一路的温度**：
        //   fan1(CPU) ← EC cpu_temp／fan2(GPU) ← EC gpu_temp，读不到再用 NVML／
        //   fan3(SYS) ← 0x0207 的 sys_temp。
        // ⚠️ 以前三路统一取 CPU/GPU 里较高的那个（MaxValid），于是「CPU 85 ℃ + GPU 42 ℃」时
        //    GPU 风扇 1930 RPM 会被判成「高温不转」→ 每 ~90 秒交回一次固件、曲线再接管，
        //    风扇模式来回切（2026-11-30 报障）。GPU 风扇只管 GPU 的热，CPU 热不该让它背。
        // ⚠️ 必须过合理性校验 —— EC 抖出来的 0 / 4294967295 会把"高温"判据直接点着。
        //    某一路没有传感器就是 null：那一路不参与高温/摆动判据，不借别人的温度。
        double?[] temps =
        [
            ValidTemp(I0(ec["cpu_temp"])),
            ValidTemp(I0(ec["gpu_temp"])) ?? ValidTemp(Num(snap?["gpu"]?["temp"])),
            ValidTemp(I0(ec["sys_temp"])),
        ];

        // duty 只在我们真控制风扇时才有意义（曲线没跑就没有"下发了什么"）
        var duty = _fan.Running ? _fan.LastDuty : null;

        var v = _fanGuard.Update(NowSec, [r1, r2, r3], temps, duty, canAct: CanRescueNow());
        _fanGuardVerdict = v;

        if (!v.Stuck)
        {
            if (v.Recovered)
            {
                // 恢复了 ⇒ "交回无效"这条结论作废：下一次卡死重新从交回固件开始试。
                // `_guardForced` 不清：那代表"现在由我们在控"，与"下次怎么救"是两件事。
                _guardEscalateNext = false;

                if (_guardStuckLogged)
                {
                    _guardStuckLogged = false;
                    var how = !_guardLastRescueOk ? ""
                        : _guardLastRescueKind == "software" ? "（已由控制中心接管调速）"
                        : "（交回固件后由固件调速）";
                    Console.WriteLine(Loc.T("[fanguard] 风扇恢复：转速已重新跟随温度") + how);
                }
            }
            return;
        }

        if (!_guardStuckLogged)
        {
            _guardStuckLogged = true;
            // 日志要能回答"为什么是现在动手"：温度多少、温度在不在爬、按这次的风险要求等多久。
            // 用户复盘时拿这几项对时间线，比一个光秃秃的秒数有用得多。
            Console.WriteLine(Loc.T($"[fanguard] 判定风扇卡住：{FanName(v.Fan)} {v.Rpm ?? 0} RPM / ")
                              + $"{(v.Temp is { } t ? t.ToString("0.0") : "?")} °C"
                              + Loc.T($"（风险 {RiskName(v.Risk)}")
                              + (v.RisePerMin is { } rise && Math.Abs(rise) >= 0.3
                                  ? $"，{(rise >= 0 ? "升温" : "降温")} {Math.Abs(rise):0.0} °C/min"
                                  : "")
                              + Loc.T($"，需持续 {v.NeedSeconds:0} 秒）")
                              + Loc.T($"，实际已持续 {v.FrozenSeconds:0} 秒（{ReasonText(v.Reason)}）"));
        }

        if (!v.RescueNow) return;

        // 交回固件已经试过且没效果 ⇒ 这一轮直接交给控制中心。
        if (_guardForced || _guardEscalateNext) SoftwareTakeover(v);
        else ReleaseToFirmware(v);
    }

    /// <summary>
    /// 现在允许写 EC 吗。false 时照样判定/报状态，但**不发自救命令** ——
    /// 写不进去的路径硬写只会留下一串失败日志。
    /// </summary>
    private bool CanRescueNow()
    {
        if (Observing) return false;                 // 采集期间不碰 EC
        if (_fan.EcHurricane) return false;          // FN+1  EC 强冷曲线生效中不碰风扇
        if (!_ec.WritesEnabled) return false;
        if (!Current.WritesAllowed) return false;
        // 档案里没有风扇写命令 = 这台固件不认 UFA（2026-12-14 隐星 G15 24：`0x0205` 写 100%
        // 转速不动、原厂也没有风扇转速项）⇒ 「交回固件 / 软件接管」两条自救都发不出去，
        // 硬走只会每次卡死都记一条"交回命令被拒"。判定照做（告警有意义），动作不做。
        if (_ec.Spec.Sub("fan") < 0) return false;
        return _ec.IsAdmin();
    }

    // ================================================================ 第一级：交回固件

    /// <summary>
    /// 停写 → 交回固件（`0x0206=0` + 三路 UFA=`0xFF`）→ 曲线原来在跑就重新接管。
    ///
    /// ⚠️ 顺序不能反也不能省：不先 `Stop(release:false)`，曲线线程可能在交回之后又补一脚
    ///    UFA，把刚清掉的目标值重新钉回去（`Stop` 内部会 Join）。
    /// ⚠️ 交回失败**绝不**再补写任何值：那一刻写 UFA 等于把风扇钉在我们猜的转速上。
    /// ⚠️ 交回成功后把下一次自救提前到 30 秒后（<see cref="FanStuckGuard.Accelerate"/>）：
    ///    固件接管本该几秒内见效，30 秒还没动静就是"固件也不行"，该走软件接管了。
    /// </summary>
    private void ReleaseToFirmware(FanGuardVerdict v)
    {
        var wasRunning = _fan.Running;

        if (wasRunning) _fan.Stop(release: false);

        var ok = false;
        string? err = null;
        try
        {
            // ⚠️ 走引擎那把交回闸，别直接敲 EcHal（2026-12-10 审查）：另一条线程上
            //    正在执行的飓风 / 曲线写入会在交回之后再把 UFA 钉回去，而这里已经报了"交给固件"。
            _fan.ReleaseUnderGate();
            ok = true;
        }
        catch (Exception e)
        {
            err = string.IsNullOrWhiteSpace(e.Message) ? "交回命令被拒" : e.Message;
        }

        // ⚠️ 交回成功 ≠ 曲线重新接管成功。旧写法把 Start 失败只记进 `err`、`ok` 仍是 true：
        //    结果 `last_rescue_ok` 报 true、日志还写「曲线已重新接管」，而曲线其实停着
        //    （只能等 30 秒后的自愈重试）—— 2026-12-15 审查。
        var restartFailed = false;
        if (ok && wasRunning)
        {
            try
            {
                var r = _fan.Start();
                if (r["ok"]?.GetValue<bool>() != true)
                {
                    restartFailed = true;
                    err = r["error"]?.GetValue<string>() ?? "重新接管失败";
                }
            }
            catch (Exception e)
            {
                restartFailed = true;
                err = e.Message;
            }
        }

        RecordRescue(ok && !restartFailed, "release", err);

        var what = $"{FanName(v.Fan)} {v.Rpm ?? 0} RPM（{ReasonText(v.Reason)}，{v.FrozenSeconds:0} 秒）";
        var attempt = $"{_fanGuard.Attempts}/{_fanGuard.MaxAttempts}";

        if (ok)
        {
            // 交回成功 ⇒ 30 秒后若仍卡，下一步直接软件接管（不用再等 180 秒）
            _guardEscalateNext = true;
            _fanGuard.Accelerate(NowSec);

            var how = !wasRunning ? "（0x0206=0 + UFA=0xFF）"
                : restartFailed ? "（0x0206=0 + UFA=0xFF），但曲线没能重新接管：" + err
                : "（0x0206=0 + UFA=0xFF），曲线已重新接管";
            Console.WriteLine(Loc.T($"[fanguard] 自救（第 {attempt} 次·交回固件）：{what} → 已交回 EC 固件")
                              + how + Loc.T("；30 秒内转速还不跟就改由控制中心接管"));
        }
        else
        {
            Console.Error.WriteLine(Loc.T($"[fanguard] 自救失败（第 {attempt} 次·交回固件）：{what} → 交回被拒：{err}"));
        }
    }

    // ================================================================ 第二级：软件接管

    /// <summary>
    /// 交回固件没有效果 ⇒ **由控制中心按曲线接管风扇**。
    ///
    /// <para>
    /// 调 `Start(force:true)` 跳过「自定义风扇」总开关：固件刚被证明调速失效，
    /// 再让它调就是把风扇留在卡死的转速上。**不改** `curve_enabled`（界面上的开关仍是用户的
    /// 那个值），自救状态标在 `/api/fancurve` 的 `guard.forced`；用户随手开/关一次
    /// 自定义风扇就回到他自己选的状态。
    /// </para>
    /// <para>
    /// ⚠️ `force` 只放过"总开关"这一道；EC 写入总开关、机型许可、管理员权限
    ///    仍然一条都不少（见 <c>FanCurveEngine.Start</c>）。
    /// </para>
    /// </summary>
    private void SoftwareTakeover(FanGuardVerdict v)
    {
        if (_fan.Running) _fan.Stop(release: false);   // 清掉上一轮的写入节流与 duty

        var ok = false;
        string? err = null;
        try
        {
            var r = _fan.Start(force: true);
            ok = r["ok"]?.GetValue<bool>() == true;
            if (!ok) err = r["error"]?.GetValue<string>() ?? "启动曲线被拒";
        }
        catch (Exception e)
        {
            err = e.Message;
        }

        _guardForced = ok;
        if (ok)
        {
            _guardEscalateNext = false;   // 已经在软件接管态，后续都走这条
            _forcedRestarts = 0;          // 新的一段接管，重试配额从零算
        }

        RecordRescue(ok, "software", err);

        var what = $"{FanName(v.Fan)} {v.Rpm ?? 0} RPM（{ReasonText(v.Reason)}，{v.FrozenSeconds:0} 秒）";
        var attempt = $"{_fanGuard.Attempts}/{_fanGuard.MaxAttempts}";

        if (ok)
            Console.WriteLine(Loc.T($"[fanguard] 自救（第 {attempt} 次·软件接管）：{what} → 交回固件无效，")
                              + Loc.T("改由控制中心按曲线调速（0x0206=1 + UFA，「自定义风扇」开关保持用户设置）"));
        else
            Console.Error.WriteLine(Loc.T($"[fanguard] 自救失败（第 {attempt} 次·软件接管）：{what} → 接管被拒：{err}"));
    }

    private void RecordRescue(bool ok, string kind, string? err)
    {
        _guardLastRescueAt = NowSec;
        _guardLastRescueOk = ok;
        _guardLastRescueKind = kind;
        _guardLastError = err;
    }

    /// <summary>`GET /api/fancurve` 的响应：曲线状态 + 自救诊断段（`guard`）。</summary>
    public JsonObject FanState()
    {
        var st = _fan.State();
        st["guard"] = FanGuardState();
        return st;
    }

    /// <summary>
    /// 自救诊断段。字段名给用户对时间线用（他会拿日志和状态对照），所以都是直白的键：
    /// <c>stuck / reason / fan / rpm / frozen_s / attempts / forced / last_rescue_*</c>。
    /// </summary>
    public JsonObject FanGuardState()
    {
        var v = _fanGuardVerdict;
        return new JsonObject
        {
            ["enabled"] = GuardEnabled,
            ["stuck"] = v.Stuck,
            ["reason"] = v.Reason,
            ["fan"] = v.Fan,
            ["rpm"] = v.Rpm,
            ["temp"] = v.Temp,
            ["frozen_s"] = Math.Round(v.FrozenSeconds, 1),
            // 这一拍的风险评估：温度 + 升温速率 → 风险等级，以及"按这个风险需要等多久"。
            // `stuck` 看的是"动没动"，`risk` 看的是"要不要紧"，两个一起看才说明白为什么动手。
            ["risk"] = v.Risk,
            ["need_s"] = Math.Round(v.NeedSeconds, 0),
            ["rise_per_min"] = v.RisePerMin is { } rp ? Math.Round(rp, 1) : null,
            ["attempts"] = _fanGuard.Attempts,
            ["max_attempts"] = _fanGuard.MaxAttempts,
            ["retry_in_s"] = Math.Round(_fanGuard.RetryIn(NowSec), 0),
            // true = 固件调速失效，现在由控制中心强制接管（用户的 curve_enabled 没被改）
            ["forced"] = _guardForced,
            ["last_rescue_at"] = _guardLastRescueAt > 0 ? Math.Round(_guardLastRescueAt, 1) : null,
            ["last_rescue_ok"] = _guardLastRescueAt > 0 ? _guardLastRescueOk : null,
            ["last_rescue"] = _guardLastRescueKind,
            ["last_error"] = _guardLastError,
        };
    }

    // ================================================================ 小工具

    /// <summary>
    /// 一个温度读数过合理性校验：越界 / 未知一律 null（当作"这一路没传感器"）。
    /// EC 抖动时会吐 0 或 4294967295，那种值一旦进了判据就等于把"高温"点着。
    /// </summary>
    private static double? ValidTemp(double? t)
        => t is { } x && x > FanCurveEngine.TempValidLo && x < FanCurveEngine.TempValidHi ? x : null;

    private static string FanName(int? fan) => fan switch
    {
        1 => "CPU 风扇",
        2 => "GPU 风扇",
        3 => "SYS 风扇",
        _ => "风扇",
    };

    private static string ReasonText(string? reason) => reason switch
    {
        FanStuckGuard.ReasonHot => "高温不转",
        FanStuckGuard.ReasonSwing => "温度变了转速不跟",
        FanStuckGuard.ReasonDuty => "下发目标后转速不跟",
        _ => "转速不动",
    };

    private static string RiskName(string? risk) => risk switch
    {
        "high" => "高",
        "medium" => "中",
        "low" => "低",
        "none" => "无",
        _ => "未知",
    };
}
