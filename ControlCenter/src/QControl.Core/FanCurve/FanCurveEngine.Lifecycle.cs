using System.Text.Json.Nodes;
using QControl.Core.Model;
using QControl.Core.Localization;

namespace QControl.Core.FanCurve;

public sealed partial class FanCurveEngine
{
    // ================================================================ 启动 / 停止

    /// <summary>
    /// 自定义风扇总开关（`POST /api/fancurve/enabled`，散热卡头上那颗「自定义风扇」）。
    ///
    /// **开**：先落盘 `curve_enabled=true` + `mode=auto`，再 Start。落盘在 Start 之前，
    ///   是因为自愈线程（每 30 拍）只认这个键 —— 反过来的话"没开成"会在 30 秒后
    ///   自己又跑起来，用户看到的是"我关掉的曲线自己开了"。
    /// **关**：先 `Stop(release:false)` 停写，再**真的交回固件**（`EcHal.ReleaseToEc`：
    ///   `0x0206=0` + 三路 UFA=`0xFF`）。落盘 false，并把 `mode` 归到 auto，
    ///   下次打开就是曲线模式，不会莫名其妙停在"手动"上（手动此时已不可用，见 SetMode）。
    ///
    /// <para>
    /// ⚠️ 这条是 2026-11-18 现场改的，两个认知都要更新：
    /// <list type="number">
    /// <item>旧结论「`0xFF` = 忽略并保持原值 ⇒ 只能重启/睡眠唤醒才回固件」**只对了一半**：
    ///   那是在"没清接管标志"的手动态下测的，那时 `0xFF` 其实是钳成 100%。
    ///   先写 `0x0206=0` 再写 `0xFF`，风扇 8 秒内就回到 EC 自己的温度曲线（实测 1497→3802 RPM）。</item>
    /// <item>只写 `0x0206=0`（不清 UFA）**没用**：风扇继续按钉住的 30% 转。</item>
    /// </list>
    /// 所以关掉开关 = 交回，不是"写最后一脚曲线值"（旧实现写按温度算的值，那是钉住）。
    /// 交回失败时如实报"已停写 · EC 保持 x%"，不假装回到了固件。
    /// </para>
    /// </summary>
    public JsonObject SetEnabled(bool on)
    {
        if (!on)
        {
            var stop = Stop(release: false);

            lock (_model.SyncRoot)
            {
                if (_model.Presets["fan"] is not JsonObject fan)
                    _model.Presets["fan"] = fan = new JsonObject();
                fan["curve_enabled"] = false;
                fan["enabled"] = false;
                if (Str(fan, "mode") == "manual") fan["mode"] = "auto";
                _model.Save();
            }

            // ② **真的交回固件**：`0x0206=0` 清接管标志 + 三路 UFA=0xFF 清目标转速
            //    （CCLite `FanService.Enable(false)` / FanControlPortable `RestoreAuto()`
            //    同款，2026-11-18 本机实证：做完这两步风扇 8 秒内从 1497 回到 3802 RPM，
            //    然后跟着温度自己走 —— 不再需要"重启或睡眠唤醒"）。
            //
            // ⚠️ 顺序不能反：Stop(release:false) 已经把曲线线程 Join 掉了，
            //    现在才写才不会被它补一脚 UFA。也**不能只写 0x0206=0** ——
            //    实测那样风扇继续按钉住的 30% 转；更不能只写 0xFF ——
            //    手动态下 0xFF 是 100%，风扇会直接满转。
            //
            bool? released = null;
            string? relErr = null;
            if (!Truthy(stop["ok"]))
            {
                // 连停写都没拿到控制锁：旧曲线线程可能还在写，此时交回会被它随后一笔盖掉
                released = false;
                relErr = stop["last_error"]?.ToString() ?? "停止风扇超时";
            }
            else
            {
                var gateTaken = false;
                try
                {
                    // ⚠️ 交回必须和曲线写入**同一把闸**（2026-12-10 修）。上面那句
                    //    `Stop(release:false)` 里的 `Join(1500)` 超时**不代表**旧线程已经停手：
                    //    它可能正卡在首次 `_hw.SetFans` 里（GmWmi 严格串行 + 节流，一次往返
                    //    可达秒级，还要跟采样线程抢锁）。不进门就交回，顺序可能是
                    //    "交回先落地、那条已在排队的写入随后又把 UFA 写回去" ⇒ 界面报
                    //    「已交回固件」，风扇却仍钉在曲线值上，直到重启。
                    //
                    // ⚠️ `DutyApplied` 的判空也必须在**闸内**：进门之前它还是 null（那笔首次
                    //    写入正卡在路上），在门外判就会整段跳过交回 —— 等写入落地后 EC 里
                    //    照样钉着我们的值，而这一次关闭已经结束了，再没人交回。
                    //    所以：先进门等那笔写完，再看 EC 里有没有值要交回。
                    //
                    // ⚠️ 等闸也带超时（2027-01，与 Stop 同口径）：上一次 EC 写入卡死时，
                    //    关闭请求不能跟着一直挂在这个 HTTP 线程上，等不到就如实报交回失败。
                    Monitor.TryEnter(_hwGate, StopGateWait, ref gateTaken);
                    if (!gateTaken)
                    {
                        released = false;
                        relErr = "等待风扇写入闸超时（上一次 EC 写入尚未返回）";
                    }
                    else if (_hw.DutyApplied is not null)
                    {
                        _hw.ReleaseToEc();
                        released = true;
                    }
                }
                catch (FanWriteDeniedException e) { released = false; relErr = e.Message; }
                catch (Exception e) { released = false; relErr = e.Message; }
                finally
                {
                    if (gateTaken) Monitor.Exit(_hwGate);
                }
            }

            // 交回成功后 `DutyApplied` 会被清成 null（见 EcHal.ReleaseToEc），
            // 界面据此说"固件控制"；交回失败才说"已停写 · EC 保持 x%" —— 别假装成功。
            var keep = _hw.DutyApplied;

            return new JsonObject
            {
                ["ok"] = true,
                ["enabled"] = false,
                ["running"] = false,
                ["released"] = released,
                ["keep_duty"] = keep,
                ["note"] = released switch
                {
                    true => "已关闭：风扇已交回 EC 固件，按固件曲线自动调速",
                    false => "已关闭：本程序不再写风扇；但交回固件失败（"
                             + (relErr ?? "写入被拒") + "），EC 会保持它最后一次收到的 "
                             + (keep is null ? "转速" : keep.Value + "%")
                             + "，要完全回到固件曲线需重启或睡眠唤醒一次",
                    null when keep is null => "已关闭：风扇交给 EC 固件，本程序不再写风扇",
                    _ => "已关闭：本程序不再写风扇；但 EC 会保持它最后一次收到的 "
                         + keep!.Value + "%，要完全回到固件曲线需重启或睡眠唤醒一次",
                },
            };
        }

        lock (_model.SyncRoot)
        {
            if (_model.Presets["fan"] is not JsonObject fan)
                _model.Presets["fan"] = fan = new JsonObject();
            fan["curve_enabled"] = true;
            fan["enabled"] = true;
            fan["mode"] = "auto";
            _model.Save();
        }

        var r = Start();
        if (!Truthy(r["ok"]) && _hw.WriteRejected) ResetEnabledAfterWriteRejected();
        r["enabled"] = CurveEnabled;
        if (Truthy(r["ok"])) r["note"] = "已开启：由软件曲线按温度调速（CPU / GPU 各听各的曲线）";
        return r;
    }

    /// <summary>
    /// 接管风扇（起曲线线程）。
    /// </summary>
    /// <param name="force">
    /// **故障应急用的强制接管**：跳过「自定义风扇」总开关（<see cref="CurveEnabled"/>）那一道闸门。
    ///
    /// <para>
    /// 只在一种情况下传 true：**风扇卡死自救时把控制权交回 EC 固件、结果固件自己也管不了**
    /// （交回后转速依旧不动）。那一刻"要不要写 UFA"已经不是用户的偏好问题 ——
    /// 固件证明它不可靠，再由它调速就是把风扇留在卡死的转速上，所以由控制中心按曲线顶上。
    /// 这仍然**不是**"偷偷把曲线打开"：`curve_enabled` 一个字都不改，用户在散热页看到的
    /// 开关仍然是关的，自救标在 `/api/fancurve` 的 `guard.forced` 上；用户随手开/关一次
    /// 自定义风扇，就回到他自己选的那个状态（关 = `Stop(release:true)` 交回固件）。
    /// </para>
    /// <para>
    /// 其余闸门**一条都不放过**：EC 写入总开关、机型许可、管理员权限，
    /// 任何一条不满足照样拒绝 —— 那些是"写了也不会生效"，硬起线程只会变成一个假运行中。
    /// </para>
    /// </param>
    public JsonObject Start(bool force = false)
    {
        // 与 Stop 同口径（2027-01）：控制锁最多等 2 秒。持锁方是 Stop（交回/写入最长十几秒）
        // —— 等不到说明上一项风扇操作卡住了，开启请求不能跟着挂在 HTTP 线程上。
        var lockTaken = false;
        try
        {
            Monitor.TryEnter(_lifecycleLock, StopLifecycleWait, ref lockTaken);
            if (!lockTaken)
                return Fail("启动风扇超时：另一项风扇操作仍未结束（等了 2 秒没拿到控制锁）");
            return StartCore(force);
        }
        finally
        {
            if (lockTaken) Monitor.Exit(_lifecycleLock);
        }
    }

    private JsonObject StartCore(bool force)
    {
        if (Running) return new JsonObject { ["ok"] = true, ["running"] = true };

            // 总开关没开 ⇒ 拒绝。这是"默认交给固件"的唯一守门处：
            // 开机接管、自愈、设置页重开 EC 总闸、界面按钮全都走这里，
            // 一处拦住就等于所有路径都不会偷偷写 UFA。
            // `force` 只给"固件调速已证明失效"的卡死自救用，见参数说明。
            if (!CurveEnabled && !force)
                return Fail("「自定义风扇」未开启（风扇由 EC 固件自动调速）；"
                            + "要用自定义曲线请先在散热页卡头打开它");

            if (!_hw.WritesEnabled)
                return Fail("请先开启 EC 写入权限");

            // EC 控制开关关着（或未适配机型）⇒ 直接拒绝。
            // 不拦的话线程会先跑起来、第一轮写抛 WriteDenied 再自停 ——
            // 界面上一闪「运行中」再变红，用户以为是故障而不是"你自己关的"。
            if (!_hw.WritesAllowed)
                return Fail("EC 控制已关闭（设置页「EC 控制」开关），曲线无法接管风扇");

            // 档案没有风扇写命令（`ec.cmd.fan`）⇒ 该机型不提供 UFA 写入口，风扇只能听固件的。
            // 不拦的话线程起来后每拍都在 Sub("fan") 抛「档案没有声明 ec.cmd.fan」，30 轮才自停，
            // 期间界面还显示过「运行中」（ZERO NLZE 的单台采集曾出现 0x0205 全是 WMI 常规故障）。
            // force 也绕不过：没有写命令，硬接管同样写不进去。
            if (!_hw.CanWriteFan)
                return Fail("本机固件不提供风扇转速控制（档案没有写命令，或写入 0x0205 被固件拒绝），风扇由固件自动调速");

            // ⚠️ 非管理员时 WMI 写"被接受但静默不生效"：set_fans 不抛错、返回 ok。
            //    不在这里拦一道，曲线会永久假运行 —— 界面显示「运行中 / 目标 50%」，
            //    风扇实际听 EC 固件的（2026-10-14 修）。
            if (!_hw.AdminOk)
                return Fail("需要管理员权限：EC 写入不会生效，曲线无法接管风扇（"
                            + (_hw.AdminHint ?? "请用 run-as-admin.cmd 启动") + "）");

            // 一条曲线都没有 ⇒ 拒绝启动，说清原因。
            // 空曲线在 Interp 里的语义是"返回下限"，让它接管等于把风扇钉死在 min_duty
            // （2026-10-13 那次 84 ℃ / 1500 RPM 锁死），而界面上只会显示"运行中"。
            if (CurveCpu.Count == 0 && CurveGpu.Count == 0 && CurveSys.Count == 0)
                return Fail("风扇曲线是空的（一个温度点都没有）：不会接管风扇 —— "
                            + "请先在散热页加载默认曲线，或自己加几个点，再打开「自定义风扇」");

            lock (_model.SyncRoot)
            {
                // `enabled` 只是 `curve_enabled` 的镜像（见 CurveEnabled 注释）。
                // force=卡死自救接管时 curve_enabled 仍是 false，写死 true 会让旧脚本
                // 误判「用户已开软件曲线」，界面/诊断与真源对不上（2026-11-19 修）。
                if (_model.Presets["fan"] is JsonObject fan) fan["enabled"] = CurveEnabled;
                _model.Save();
            }

            Running = true;
            LastError = null;
            _failStreak = 0;
            _stop = false;

            // 重新接管 = 一个新的一轮，写入节流从零算。
            //
            // ⚠️ 不清 `_lastWrite` 的后果：`manual → auto`（以及自愈）是在**同一个实例**上
            //    重新 Start，上一次写 EC 的时间还留在里面 ⇒ 第一轮 Step 明明
            //    `LastDuty is null`（必须写），却被 `min_interval` 拦下，最多干等 6 秒。
            //    这期间 `Running` 已经是 true、界面显示「运行中」、`duty` 还是 null，
            //    用户看到的就是「切自动之后风扇半天不进曲线」（实测一次 3.65 s，
            //    等于「离上次写入还有多久」的余数，不是固定值，所以更像随机卡顿）。
            //    接管是用户明确要求的动作，和 `ApplyModeCurve()` / 切固定档一样
            //    应当立刻生效；节流是给**连续调速**用的，不该跨接管边界延续。
            _lastWrite = 0.0;
            _lastHeartbeat = _now();
            _noTempSince = null;
            _tempFailSafe = false;

            var gen = ++_gen;

            _thread = new Thread(() => Loop(gen))
            {
                IsBackground = true,
                Name = "fancurve",
            };
            _thread.Start();
            return new JsonObject { ["ok"] = true, ["running"] = true };
    }

    /// <summary>
    /// Stop 等锁的上限：正常停/启是毫秒级；超过这个时间说明有另一项风扇操作卡住
    /// （常见是上一次 EC 写入在 WMI 里不返回）。宁可如实报「没交回、别退出」，
    /// 也不能让退出请求 / 安装器的 `/api/app/quit` 永远挂在线程锁上。
    /// 闸等待取 5 秒：给"关闭时那笔写入还在路上"的竞态留足落地时间（常见秒级往返），
    /// 又不至于把退出请求拖过退出总时限。
    /// </summary>
    private static readonly TimeSpan StopLifecycleWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StopGateWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 曲线线程之外的调用方（FN+1 热键 / 温控守护）的闸等待：最多等 <see cref="StopGateWait"/>，
    /// 等不到就抛 —— 调用方的 catch 会回滚状态并留日志，而不是让热键 / 守护线程挂在 EC 写入上。
    /// </summary>
    private void EnterHwGateOrThrow()
    {
        var taken = false;
        Monitor.TryEnter(_hwGate, StopGateWait, ref taken);
        if (!taken)
            throw new InvalidOperationException("等待风扇写入闸超时（上一次 EC 写入尚未返回）");
    }

    /// <summary>与 <see cref="EnterHwGateOrThrow"/> 配对的出门；必须在进门成功后的 finally 里调。</summary>
    private void ExitHwGate() => Monitor.Exit(_hwGate);

    /// <summary>
    /// 停止曲线线程。`release=true` 时**把风扇交回 EC 固件**
    /// （`0x0206=0` + 三路 UFA=`0xFF`，见 <see cref="EcHal.ReleaseToEc"/> 的实测数据）。
    ///
    /// 返回的 `released` 是"真交回成功没有"：null = 本来就没写过 UFA、不需要交回，
    /// false = 交了但被拒（EC 仍钉在上一个值上，`stuck` 为 true）。
    ///
    /// ⚠️ 两把锁都带超时（2027-01）：`_lifecycleLock` 2 秒、`_hwGate` 5 秒；
    ///    等不到就返回 ok:false / released:false 并写清 last_error —— 调用方（退出接口）
    ///    据此拒绝退出并报原因，而不是无限期卡死。
    /// </summary>
    public JsonObject Stop(bool release = true)
    {
        var lockTaken = false;
        try
        {
            Monitor.TryEnter(_lifecycleLock, StopLifecycleWait, ref lockTaken);
            if (!lockTaken)
            {
                LastError = "停止风扇超时：另一项风扇操作仍未结束（等了 2 秒没拿到控制锁）";
                return new JsonObject
                {
                    ["ok"] = false,
                    ["running"] = Running,
                    ["released"] = false,
                    ["stuck"] = true,
                    ["last_error"] = LastError,
                };
            }

            Running = false;
            _stop = true;
            // 先换掉代际号：还卡在 Step 里的旧一轮下一处 StillOwner 立刻失败，
            // 不会在交回之后又写一次 UFA（见 _hwGate 注释）。
            _gen++;

            // ⚠️ 等旧一轮真的退出（2026-11-12 加）。`_stop` 只挡住"下一次 while 判断"，
            //    已经进了 Step、正卡在 `_hw.SetFans` 里的那一轮照样会把命令发出去
            //    （GmWmi 严格串行 + 0.45s 节流，一次往返可达秒级）。不等它就会出现
            //    "交回值已经写下去，旧一轮随后又按曲线写了一次"，最后谁赢取决于谁先拿到 WMI 锁。
            //    工作线程不碰 `_lifecycleLock`，所以在这里 Join 不会自锁。
            try { _thread?.Join(1500); } catch { /* 超时就算了，StillOwner 还会再挡一次 */ }

            Protecting = false;
            ProtectTemp = null;
            YieldHw = false;
            _ecHurricane = false;

            var hadManual = LastDuty is not null || LastDutyGpu is not null;
            bool? released = null;
            string? err = null;

            // **交回 = ReleaseToEc**（2026-11-18 改）：`0x0206=0` + 三路 UFA=`0xFF`。
            //
            // 旧实现在这里写"当前温度对应的曲线转速"，理由是"别把风扇钉在下限上"。
            // 但那一笔**同样是钉住**（EC 拿到 UFA 就不接管），退出程序后风扇就停在
            // 那个 % 上直到重启 —— 用户要的是"关掉程序就把风扇还给固件"。
            // 现在这笔写的是交回值，EC 自己按温度曲线跑，退出后行为才是对的。
            //
            // 只在"本次进程真的写过 UFA"（DutyApplied 非 null）时才交回：
            // 曲线从没开过 / 已经交回过的机器，一个字节都不该被我们碰。
            // ⚠️ `DutyApplied` 的判空必须在**闸内**（2026-12-10）：曲线刚起来、那笔首次写入
            //    还卡在路上时，门外看到的 `DutyApplied` 仍是 null —— 在门外判就会整段跳过交回，
            //    等写入落地后 EC 里照样钉着我们的值，而这一次停止已经结束、再没人交回
            //    （退出程序 / `/api/app/quit` 走的正是这条，最坏结果是风扇一直停在曲线值上）。
            if (release)
            {
                var gateTaken = false;
                try
                {
                    // 闸内交回：等那条可能还卡在 SetFans 里的旧写入彻底完成，
                    // 交回值永远是最后落地的那一笔。等不到就别硬等（见 StopGateWait）。
                    Monitor.TryEnter(_hwGate, StopGateWait, ref gateTaken);
                    if (!gateTaken)
                    {
                        released = false;
                        err = "等待风扇写入闸超时（上一次 EC 写入尚未返回）";
                    }
                    else if (_hw.DutyApplied is not null)
                    {
                        _hw.ReleaseToEc();
                        released = true;
                    }
                }
                catch (Exception e)
                {
                    released = false;
                    err = e.Message.Length > 0 ? e.Message : "写入被拒";
                }
                finally
                {
                    if (gateTaken) Monitor.Exit(_hwGate);
                }
            }

            LastDuty = null;
            LastDutyGpu = null;
            LastDutySys = null;
            _noTempSince = null;
            _tempFailSafe = false;
            var stuck = hadManual && released is false;
            LastError = released is false
                ? (hadManual ? $"交回固件失败（风扇停在原值）：{err}" : $"交回固件失败：{err}")
                : null;

            return new JsonObject
            {
                ["ok"] = true,
                ["running"] = false,
                ["released"] = released,
                ["stuck"] = stuck,
                ["last_error"] = LastError,
            };
        }
        finally
        {
            if (lockTaken) Monitor.Exit(_lifecycleLock);
        }
    }

    /// <summary>
    /// 自停（区别于手动 Stop）。两个刻意的取舍：
    ///   ① **不 release** —— 会走到这里的场景本来就写不进 EC，再写一次只是把同一个错吞掉；
    ///   ② **不落盘 enabled=false** —— 曲线没有"被关掉"这个状态，自停只由 `last_error` 表达。
    /// </summary>
    private void Halt(string reason)
    {
        Running = false;
        _stop = true;
        LastError = reason;
        LastDuty = null;
        LastDutyGpu = null;
        // ⚠️ 第三路也要清（与 Stop 同一条规矩）：留着上一次的值，下次 Start 的第一拍
        //    会拿它做迟滞比较 —— 落在迟滞带内就不写这一路，而同一帧里 CPU/GPU 的写入
        //    又会顺手把 SYS 顶成"上一笔那个旧值"，于是它一直停在一个早就过期的目标上。
        LastDutySys = null;
        _noTempSince = null;
        _tempFailSafe = false;
        Protecting = false;
        ProtectTemp = null;
        YieldHw = false;
        _ecHurricane = false;
    }

    /// <summary>
    /// 固件明确拒绝 UFA 写入后把软件曲线总开关复位为关（只改配置、不再写 EC）。
    /// 与 <see cref="SetEnabled"/> 的关闭路径不同：此时连 `0x0205` 都写不进去，再发交回命令
    /// 只会重复同一个失败；`EcHal` 已经在失败现场做过一次尽力交回。
    /// </summary>
    private void ResetEnabledAfterWriteRejected()
    {
        try
        {
            lock (_model.SyncRoot)
            {
                if (_model.Presets["fan"] is not JsonObject fan) return;
                fan["curve_enabled"] = false;
                fan["enabled"] = false;
                if (Str(fan, "mode") == "manual") fan["mode"] = "auto";
                _model.Save();
            }
        }
        catch
        {
            // 配置写失败不影响已完成的停写；最坏下次启动再试一次，届时仍会被拒绝并复位。
        }
    }

    /// <summary>
    /// 交回固件，但和曲线 / 飓风的每一笔写入共用 <see cref="_hwGate"/>。
    ///
    /// <para>
    /// 给硬件自救那条路用（<c>AppState.FanGuard.ReleaseToFirmware</c>）。它原来直接调
    /// <c>EcHal.ReleaseToEc()</c>，不在这把闸里：交回落地后，另一条线程上正在执行的
    /// <see cref="ApplyHwMax"/> 仍能把 UFA 重新钉住，而界面已经报了"风扇交给固件"
    /// （2026-12-10 审查 —— 与 <see cref="Stop"/> 的交回是同一个失效模式，只是漏了这条路径）。
    /// </para>
    /// </summary>
    public void ReleaseUnderGate()
    {
        // 温控守护 / 自救线程调用（FanGuard.ReleaseToFirmware）：交回前那笔 EC 写入
        // 卡死时，守护线程不能跟着挂死 —— 等不到闸就抛，调用方按"交回失败"记 last_rescue。
        var taken = false;
        try
        {
            Monitor.TryEnter(_hwGate, StopGateWait, ref taken);
            if (!taken)
                throw new InvalidOperationException("等待风扇写入闸超时（上一次 EC 写入尚未返回）");
            _hw.ReleaseToEc();
        }
        finally
        {
            if (taken) Monitor.Exit(_hwGate);
        }
    }

    /// <summary>
    /// FN+1 切换飓风：**交回 EC，让固件自己的一键强冷（FMAX + EC 曲线）生效**；
    /// 退出时恢复自定义风扇（曲线或手动钉值）。
    ///
    /// <para>
    /// 为什么交回而不是自己写 <see cref="MaxDuty"/>：自定义风扇写过的 UFA 优先级高于
    /// EC 曲线，FMAX 单独压不过被钉住的 UFA（2026-11-18 三次真机结论）。因此开着
    /// 自定义风扇时，软件写 100% 等于用自定义转速顶掉 EC 的一键强冷；只有
    /// <c>0x0206=0</c> + 三路 UFA=<c>0xFF</c> 真交回，EC 的强冷曲线才接管。
    /// </para>
    ///
    /// ⚠️ 幂等：采样线程每帧重放镜像，状态没翻转（`YieldHw == on`）时不重复交回。
    /// ⚠️ **on=null（采样线程的"未知"）= 不写 EC、也不翻 YieldHw**：
    ///    2026-11-18「max 升到一半就不升了」的根因 —— 事件回调设 true 与采样读到 true
    ///    之间有毫秒级窗口，某一帧读到 false 会提前退出强冷。null 一律当"没消息"。
    /// ⚠️ 交回失败时回滚让位状态并留日志，绝不置 <see cref="_ecHurricane"/> 让曲线停写
    ///    （否则风扇会停在旧钉值上）。
    /// </summary>
    public void ApplyHwMax(bool? on)
    {
        if (on is null) return;                     // 镜像未知：不写 EC、不翻 YieldHw
        lock (_hwMaxLock) ApplyHwMaxCore(on.Value);
    }

    private void ApplyHwMaxCore(bool on)
    {
        // 软件曲线关着、EC 里也没有我们写过的值 ⇒ 风扇本来就在纯固件手里，
        // 固件自己的飓风（FMAX）直接生效，我们插一手反而是"重新接管"。
        //
        // ⚠️ 「临时满转」（未开曲线时点了最大转速）也走这条 early return（2026-11-25 审查）：
        //    EC 里确实是 100，但它**不归引擎**。这里一旦交回，`EcHal.ReleaseToEc` 会把
        //    `OemFanMax` 清掉 ⇒ 用户那颗按钮从「恢复自动」退回「最大转速」，而风扇还在 100%，
        //    等于把这个状态弄丢了，之后没有一键交回的入口。满转本来就是这个状态的效果，
        //    FN+1 进出都不需要动它。
        if (!CurveEnabled && (Running || _hw.DutyApplied is null || _hw.OemFanMax))
        {
            YieldHw = on;
            // 自定义风扇关着、EC 里也没我们写过的值 ⇒ FN+1 由 EC 固件自己的强冷曲线
            // 生效，界面据此挂「飓风 Max」。临时满转由 `OemFanMax` 表达；守护强接管
            // （Running）由软件自己钉 max_duty，两者都不算 EC 强冷，别挂假标签。
            _ecHurricane = on && !Running && _hw.DutyApplied is null && !_hw.OemFanMax;
            return;
        }

        if (YieldHw == on) return;                  // 状态没翻转：幂等

        var was = YieldHw;
        YieldHw = on;
        // 进入本方法时的代际号：`Stop` 在交回前先 `_gen++`，所以它一变就说明
        // 风扇已经还给固件了，这一笔交回一律作废（见 _hwGate 的注释）。
        var gen0 = _gen;

        try
        {
            if (on)
            {
                // ⚠️ 恢复值必须**无条件**记一次，而且**逐路**记：进强冷前两路恰好已经是
                //    MaxDuty 时也不能跳过，否则手动模式退出后拿不到原值。
                //    逐路取 EC 里真正在转的那份（`AppliedDutyAt`），而不是一个 `DutyApplied`：
                //    后者只给"三路里第一个非空"，拿它同时写两路会把手动设的另一路抹平
                //    （手动 60% / 40% ⇒ 退出强冷后 60% / 60%）。取不到才退回 LastDuty*。
                _dutyBeforeMax = _hw.AppliedDutyAt(0) ?? _hw.DutyApplied ?? LastDuty;
                _dutyBeforeMaxGpu = _hw.AppliedDutyAt(1) ?? LastDutyGpu;
                _dutyBeforeMaxSys = _hw.AppliedDutyAt(2) ?? LastDutySys;

                // 先立标志，再交回：Step 可能已经过了开头的 YieldHw 判断、正等着 _hwGate，
                // 进闸时会再验一次 _ecHurricane，避免它的 SetFans 盖掉这次交回。
                _ecHurricane = true;
                EnterHwGateOrThrow();
                try
                {
                    if (_gen != gen0) { YieldHw = was; _ecHurricane = false; return; }
                    _hw.ReleaseToEc();
                }
                finally { ExitHwGate(); }

                // 交回后引擎不再钉住任何 UFA：清掉缓存的转速与保护态，
                // 界面据此知道当前不是软件曲线在调，退出 Fn+1 后也能立刻重写第一拍。
                LastDuty = null;
                LastDutyGpu = null;
                LastDutySys = null;
                Protecting = false;
                ProtectTemp = null;
                _lastWrite = 0.0;
                _lastHeartbeat = _now();
                Console.WriteLine(Loc.T("[fancurve] FN+1：已交回 EC，由固件曲线执行一键强冷"));
            }
            else
            {
                var wasEc = _ecHurricane;
                _ecHurricane = false;
                if (!was || !wasEc)
                {
                    ClearBeforeMax();
                    return;
                }

                // 退出强冷：自定义风扇开着的曲线线程在跑 ⇒ 下一轮 Step 按温度重新写 UFA
                // （交回时 _lastWrite 已归零，不等 min_interval）；否则写回进强冷前的各路转速，
                // 避免 EC 停在交回值上。用户已关掉自定义风扇时一概不写。
                if (!Running && CurveEnabled)
                {
                    // ⚠️ 手动模式下绝不能退到曲线值（2026-11-18 用户报"手动风扇会乱跳"）：
                    //    只认 `_dutyBeforeMax*`（进强冷前 EC 里那几路值），一路都没记到就不写。
                    // ⚠️ 逐路写回（2026-12-10 修）：SYS 传 null 时 EcHal 会按 max(CPU,GPU)
                    //    覆盖它，用户手动钉的 SYS 转速就丢了。
                    if (FanMode == "manual")
                    {
                        var known = _dutyBeforeMax ?? _dutyBeforeMaxGpu ?? _dutyBeforeMaxSys;
                        if (known is null) { ClearBeforeMax(); return; }
                        EnterHwGateOrThrow();
                        try
                        {
                            if (_gen != gen0) { ClearBeforeMax(); return; }
                            _hw.SetFans(_dutyBeforeMax ?? known, _dutyBeforeMaxGpu ?? known, _dutyBeforeMaxSys);
                            LastDuty = _dutyBeforeMax ?? known;
                            LastDutyGpu = _dutyBeforeMaxGpu ?? known;
                            if (_dutyBeforeMaxSys is { } s0) LastDutySys = s0;
                        }
                        finally { ExitHwGate(); }
                    }
                    else
                    {
                        var prev = _dutyBeforeMax ?? CurveDutyAtCurrentTemp();
                        if (prev is null) { ClearBeforeMax(); return; }
                        var cpuBack = _dutyBeforeMax ?? prev;
                        var gpuBack = _dutyBeforeMaxGpu ?? prev;
                        EnterHwGateOrThrow();
                        try
                        {
                            if (_gen != gen0) { ClearBeforeMax(); return; }
                            _hw.SetFans(cpuBack, gpuBack, _dutyBeforeMaxSys);
                            LastDuty = cpuBack;
                            LastDutyGpu = gpuBack;
                            if (_dutyBeforeMaxSys is { } s1) LastDutySys = s1;
                        }
                        finally { ExitHwGate(); }
                    }
                    _lastWrite = _now();
                }
                ClearBeforeMax();
            }
        }
        catch (Exception e)
        {
            // 按键路径不许抛：交回失败时回滚让位，曲线继续按原逻辑跑，不留死值
            YieldHw = was;
            _ecHurricane = false;
            Console.Error.WriteLine(Loc.T("[fancurve] FN+1 交回 EC 失败，未能切换到 EC 一键强冷：") + e.Message);
        }
    }

    /// <summary>
    /// 销掉「进飓风前各路的转速」记录。
    /// 退出恢复写完之后调；代际作废（`Stop` 已把风扇交回固件）时也调 ——
    /// 留着它们，下一次退出会拿这份早就过期的记录去"恢复"，把已交回的风扇重新钉住。
    /// </summary>
    private void ClearBeforeMax()
    {
        _dutyBeforeMax = null;
        _dutyBeforeMaxGpu = null;
        _dutyBeforeMaxSys = null;
    }

    /// <summary>
    /// 退出飓风时的兜底转速：按 EC 当前温度从 CPU/GPU 曲线插值。
    /// 只在 `_dutyBeforeMax` 记不到时用（曲线没跑过、EC 里没写过值的现场）。
    /// 一路坏读数就退回另一路，两路都没有则退到下限 —— 绝不能返回 null 让调用方
    /// 什么都不写（那等于把风扇留在 100% 满速）。
    /// </summary>
    private int? CurveDutyAtCurrentTemp()
    {
        var (cpu, gpu) = _hw.Temps(TimeSpan.FromSeconds(TempFreshSeconds));
        var cpuCurve = CurveCpu;
        var gpuCurve = CurveGpu;
        var c = cpu is { } t && t > TempValidLo && t < TempValidHi && cpuCurve.Count > 0
            ? Interp(cpuCurve, t) : (int?)null;
        var g = gpu is { } t2 && t2 > TempValidLo && t2 < TempValidHi && gpuCurve.Count > 0
            ? Interp(gpuCurve, t2) : (int?)null;

        // 两条曲线都是空的（配置被改坏）⇒ 交回时也不写：这里写下的任何一个数字都会把
        // 风扇钉住，而没有曲线就说明我们本来就没有"该转多少"的依据。
        if (c is null && g is null && cpuCurve.Count == 0 && gpuCurve.Count == 0) return null;

        return c ?? g ?? MinDuty;
    }
}
