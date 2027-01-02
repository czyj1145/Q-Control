using System.Text.Json.Nodes;
using QControl.Core.Model;
using QControl.Core.Localization;

namespace QControl.Core.FanCurve;

public sealed partial class FanCurveEngine
{
    // ================================================================ 循环

    private void Sleep(double seconds)
    {
        if (_sleep is not null) _sleep(seconds);
        else Thread.Sleep(TimeSpan.FromSeconds(seconds));
    }

    /// <summary>
    /// 这一轮还是"当前那一代的循环"吗。
    /// `gen &lt; 0`（单测直接调 <see cref="Step"/> 那种情况）= 不判代际；
    /// 真正的循环必须三件事同时成立：代际号没被换掉、`Running` 还是 true、没人在停。
    /// </summary>
    private bool StillOwner(int gen)
        => gen < 0 || (gen == _gen && Running && !_stop);

    private void Loop(int gen)
    {
        // 曲线线程是散热安全阀：满载时不能排在普通线程后面等时间片（1 秒一轮的节奏一乱，
        // 温度墙与回落的反应都会滞后）。常驻进程整体已抬到 High，这里再高一级保证节拍。
        try { Thread.CurrentThread.Priority = ThreadPriority.AboveNormal; } catch { /* 仅调度优化 */ }
        // gen = 启动时颁发的代际号。stop→start 时旧线程可能正睡在 sleep 里，
        // 醒来发现 _stop 已清、Running 已真 —— 靠代际号让它下一轮自检退出，
        // 否则两个循环会并发写 EC（2026-10-14 修）。
        //
        // fastRetry：接管初期的快速重试计数（见下）。上限保证"温度一直读不到"时
        // 不会 0.2 秒一轮永远空转。
        var fastRetry = 0;
        while (!_stop && Running && _gen == gen)
        {
            if (!Step(gen)) break;

            // 刚接管、一帧都还没写成：EC 温度快照多半还没被采样线程刷出来，
            // 这一轮是"什么都不做"的空转。按 1 秒一拍等下去，接管的手感就全花在
            // 等采样上了（实测开机时 Running=true 到首次写 EC 之间有 1.6 秒空窗，
            // 期间界面显示「运行中」而 duty 是空的）。这里改成 0.2 秒快跑几次，
            // 一旦写成过一帧就回到 1 秒的正常节奏。
            var firstFrame = LastDuty is null && LastDutyGpu is null;
            if (firstFrame && fastRetry < 10)
            {
                fastRetry++;
                Sleep(0.2);
            }
            else
            {
                if (!firstFrame) fastRetry = 0;
                Sleep(1.0);
            }
        }
    }

    /// <summary>
    /// 跑一轮。返回 false = 循环该退出了（已自停）。
    ///
    /// 从 <see cref="Loop"/> 里拆出来是为了**可测**：真机循环要跑几十分钟才能撞上
    /// "温度墙 + 迟滞 + 节流"的组合，这里注入假硬件 + 假时钟就能一秒跑完 150 轮。
    /// 这里只算一轮、不睡；节拍由调用方（后台线程）控制。
    /// </summary>
    internal bool Step(int gen = -1)
    {
        try
        {
            return StepCore(gen);
        }
        catch (FanWriteDeniedException e)
        {
            // 确定性失败（开关被关 / 权限没了 / 固件拒绝 UFA），不是抖动：每一轮都会同样失败。
            Halt(e.Message.Length > 0 ? e.Message : "EC 写入被拒绝");
            // 固件明确拒绝 0x0205（不是档案没声明、也不是总闸/权限）：把软件曲线总开关复位为关，
            // 避免下次启动或 30 秒自愈再次撞上同一台不认 UFA 的固件。下次用户手动开启仍可重试。
            if (_hw.WriteRejected) ResetEnabledAfterWriteRejected();
            return false;
        }
        catch (Exception e)
        {
            // 一次 EC 失败不该断掉整个循环，但**不能无限吞**：
            // 持续性失败会让 Running 恒 True、界面恒显"运行中"而一个字节都没写。
            _failStreak++;
            if (_failStreak >= FailHaltRounds)
            {
                Halt($"曲线循环连续 {_failStreak} 轮异常（约 {FailHaltRounds} 秒），已自动停止：{e.Message}");
                return false;
            }
            return true;
        }
    }

    /// <summary>Step 的本体（不含异常兜底）。</summary>
    private bool StepCore(int gen)
    {
            // ⚠️ 代际自检（2026-11-12 修）：`Stop()` 只在 `while` 条件上判代际，
            //    一个**已经进入 Step 的旧线程**会把这一轮完整跑完 —— 读温度 → 算占空比
            //    → SetFans → 把 LastDuty / Protecting 写回去。GmWmi 一次往返是秒级
            //    （严格串行 + 0.45s 节流），所以这个窗口不是微秒级：
            //    切手动之后旧一轮仍会写一次 EC、把 `LastDuty` 重新置成非 null，
            //    甚至把刚被 Stop 清掉的 `Protecting` 再立起来。
            if (!StillOwner(gen)) return false;

            _model.ReloadIfChanged();          // 热生效：记事本改完即生效

            // 写入开关被关掉 → 立刻自停，不等下一轮写 EC 才报错。
            // 两个理由：① 写入间隔最长 6 秒，那期间界面显示"运行中"是假显示；
            //           ② 只靠捕异常的话，某些实现下 set_fans 什么错都不抛。
            // ⚠️ 这条必须排在飓风分支**之前**：飓风现在也要写 EC（见下），
            //    开关关着时同样应该自停，而不是"让位中所以不写不算错"。
            if (!_hw.WritesEnabled)
            {
                Halt("EC 写入开关已关闭，0x0205（风扇）写入被拒，曲线已自动停止；重启控制中心即可恢复接管");
                return false;
            }

            // 固件飓风 max（FN+1）：自定义风扇开着时已在 ApplyHwMax 里交回 EC，
            // 强冷期间曲线线程一个字节都不写，让 EC 自己的一键强冷曲线生效；
            // 退出 Fn+1 后 _ecHurricane 清掉，下一轮自然按温度重新接管。
            //
            // 只有「没交回、但仍标着 YieldHw」的守护强接管场景（Start(force:true)）
            // 才走下面自己写 MaxDuty 的旧路径 —— 那台机器的固件调速已被证明失效。
            if (YieldHw)
            {
                if (_ecHurricane) return true;
                if (LastDuty != MaxDuty || LastDutyGpu != MaxDuty)
                {
                    // ⚠️ 与 ApplyHwMax 的交回走同一把闸（2026-12-24 修）：
                    //    强冷已交回 EC 时才过开头那句 _ecHurricane，若交回正排在 _hwGate 前，
                    //    闸外这一笔 SetFans(MaxDuty) 会落在交回之后，把 UFA 重新钉在 100%；
                    //    而引擎因 _ecHurricane 停写、再没人纠正。闸内重验强冷态与代际。
                    lock (_hwGate)
                    {
                        if (_ecHurricane || !StillOwner(gen)) return false;
                        _hw.SetFans(MaxDuty, MaxDuty);
                        LastDuty = MaxDuty;
                        LastDutyGpu = MaxDuty;
                        _lastWrite = _now();
                        LastError = null;
                        _failStreak = 0;
                    }
                }
                return true;
            }

            // ⚠️ 必须带 max_age：EC 读连续失败时快照不会被覆盖，无限陈旧的温度会让
            //    曲线一直按旧值输出（风扇看着在跑但跟不上）。超过 10 秒当作没有 → 本轮不写。
            var (cpu, gpu) = _hw.Temps(TimeSpan.FromSeconds(TempFreshSeconds));

            // ⚠️ 合理性校验（2026-10-14 修）：EC 回全 0 buffer 时 cpu_temp=0 是
            //    "合法解析值"但只可能是坏数据。旧代码只判 None，0 会一路插值到低于
            //    曲线首点 = min_duty(30%)，把 EC 钉死在低转速。
            //    坏读数不进 LastTemp，Stop 也就不会拿它交回。
            //
            // 2026-10-23 双曲线后**分路校验**：CPU 读数坏只影响 CPU 风扇
            //    （该路传 null = 保持 EC 当前值），GPU 照常调速。
            var cpuOk = cpu is { } c && c > TempValidLo && c < TempValidHi;
            var gpuOk = gpu is { } g && g > TempValidLo && g < TempValidHi;

            // 第三路（SYS）：温度来自另一条子命令（0x0207 a2），而**控制**要额外满足
            // "配置里有 curve_sys"。没配就是不控制 —— 此时 EcHal.On 三风扇机型让 SYS 跟
            // max(CPU,GPU)，两风扇机型直接 255（= 忽略），都是既有行为，一个字节都不变。
            var sysRaw = _hw.SysTemp(TimeSpan.FromSeconds(TempFreshSeconds));
            var sysRawOk = sysRaw is { } s0 && s0 > TempValidLo && s0 < TempValidHi;

            var (sys, sysOk, sysControlled, sysCurve) = ResolveSysTemp(
                cpu, cpuOk, gpu, gpuOk, sysRaw, sysRawOk);

            if (!cpuOk && !gpuOk && !sysControlled)
            {
                HandleNoValidTemp(gen);
                return true;
            }

            ResetTempFailSafe();

            LastTempCpu = cpuOk ? cpu : null;
            LastTempGpu = gpuOk ? gpu : null;
            // ⚠️ `LastTempSys` 的语义是"**被 SYS 曲线用上的**温度"，只在那一路真受控时才有值。
            //    没有 curve_sys 就不该有值；真传感器时它是 a2，判定为镜像（或 a2 读不到）时
            //    它是 CPU/GPU 里更热那一路 —— 那正是曲线当时用的数。
            LastTempSys = sysControlled ? sys : null;
            LastTemp = LastTempCpu;                 // 兼容字段 = CPU 那一路

            // ---- 温度保护：达到墙直接顶到 max_duty，回落到（墙-迟滞）以下才恢复曲线 ----
            // 释放侧也带迟滞（进入无迟滞、退出有迟滞的施密特思路），
            // 防止温度在墙边抖动时风扇 100%↔85% 反复横跳。
            // 保护看的是 CPU/GPU 的最高值（任一边摸到墙都得管），与走哪条曲线无关。
            // ⚠️ 该路读数坏就用 **null**（本轮不写这一路，保持 EC 当前值），
            //    不要退化成 `LastDuty ?? MinDuty`：首轮 LastDuty 还是 null 时那个兜底
            //    会把这一路直接钉在 min_duty(30%) 上 —— 正是上面注释里要防的事故形态
            //    （2026-10-31 修。只有一边读数坏、另一边正常时才会走到，原测试两条都坏，
            //     所以一直是绿的）。
            var (dutyCpu, dutyGpu, dutySys) = ComputeDuties(cpu, cpuOk, gpu, gpuOk, sys, sysControlled, sysCurve);

            // 迟滞**分路**判：只有真正变了的那一路才推动写入；
            // 保护中是"跳变"不是"缓调"：差值小于迟滞也要立刻写。
            // duty 为 null = 这一路没有有效目标 ⇒ 永远不写。
            var needCpu = dutyCpu is { } dc
                          && (LastDuty is null
                              || Math.Abs(dc - LastDuty.Value) >= Hysteresis
                              || (Protecting && dc != LastDuty.Value));
            var needGpu = dutyGpu is { } dg
                          && (LastDutyGpu is null
                              || Math.Abs(dg - LastDutyGpu.Value) >= Hysteresis
                              || (Protecting && dg != LastDutyGpu.Value));
            var needSys = dutySys is { } ds
                          && (LastDutySys is null
                              || Math.Abs(ds - LastDutySys.Value) >= Hysteresis
                              || (Protecting && ds != LastDutySys.Value));
            // ⚠️ 时钟可能被往回调（NTP 校时 / 用户改时间 / 时区工具）：`_now() - _lastWrite`
            //    变成负数后，旧写法 `>= MinInterval` 会**在整个回拨区间里恒为 false** ——
            //    曲线显示"运行中"、duty 纹丝不动，连温度墙都进不去（它同样被这里门控）。
            //    负值一律当作"早该写了"。
            var nowTs = _now();
            var sinceWrite = nowTs - _lastWrite;
            var enoughTime = sinceWrite < 0 || sinceWrite >= MinInterval;

            // 接管心跳：即使温度稳定、目标没变，也每 10 秒重新确认一次。
            // 固件或睡眠唤醒可能把 0x0206 接管标志和 0x0205 目标一起清掉；只在目标变化时写
            // 会一直停在"运行中"而 EC 已回到固件控制。先清接管缓存，下一次 SetFans 会重写 0x0206=1。
            var hbElapsed = nowTs - _lastHeartbeat;
            var heartbeatDue = Running
                               && (hbElapsed < 0 || hbElapsed >= ControlHeartbeatSeconds)
                               && (dutyCpu is not null || dutyGpu is not null || dutySys is not null);
            if (heartbeatDue) _hw.ResetFanControlCache();

            // 温度保护是**跳变**，不参与缓调节流：进入保护那一拍就要拉满。
            // （旧实现保护也要等满 min_interval，最长 6 秒后才真升速 —— 而这 6 秒正是最热的时候。）
            if (Protecting && (needCpu || needGpu || needSys)) enoughTime = true;
            if (heartbeatDue) enoughTime = true;

            if ((needCpu || needGpu || needSys || heartbeatDue) && enoughTime)
            {
                int? sysSlot;
                // 闸内再确认代际：检查与写入必须原子，否则 Stop 可能在两者之间插进来
                // 完成交回，然后这笔写入把 UFA 又盖回去（见 _hwGate 注释）。
                lock (_hwGate)
                {
                    // 同上：真正落 EC 之前再确认自己仍是当前那一代
                    if (!StillOwner(gen)) return false;
                    // 本轮在闸外算完之后，FN+1 可能已经交回 EC —— 别把它的交回盖掉
                    if (_ecHurricane) return true;

                    // 没变的那路传 null ⇒ EcHal 保持 EC 里的当前值，不会把另一路刷下来。
                    // 心跳时把当前有效目标全部重写，让 EC 丢掉的 UFA 恢复。
                    //
                    // ⚠️ **SYS 是例外**（2026-12-10 修）：`EcHal.SetFans(sys: null)` 不是
                    //    "别动这一路"——三风扇机型会把它改成 `max(CPU, GPU)`，两风扇写 255。
                    //    所以 SYS 归曲线管时，CPU/GPU 一变转速就把 SYS 的独立目标顶掉了：
                    //    SYS 曲线要 45%、CPU 一升到 70% ⇒ SYS 被顺手写成 70%（用户看到的是
                    //    "系统风扇跟着 CPU 跑、SYS 曲线没生效"）。
                    //    只要这一路归我们管就**始终带上目标值**：没到迟滞就沿用上一笔写过的值，
                    //    既不改动它、也不让同一帧里的 CPU 写入顺手把它改掉。
                    sysSlot = sysControlled
                        ? ((needSys || heartbeatDue) ? dutySys : (LastDutySys ?? dutySys))
                        : null;
                    _hw.SetFans((needCpu || heartbeatDue) && dutyCpu is not null ? dutyCpu : null,
                                (needGpu || heartbeatDue) && dutyGpu is not null ? dutyGpu : null,
                                sysSlot);
                }
                if ((needCpu || heartbeatDue) && dutyCpu is not null) LastDuty = dutyCpu!.Value;
                if ((needGpu || heartbeatDue) && dutyGpu is not null) LastDutyGpu = dutyGpu!.Value;
                if (sysControlled && (needSys || heartbeatDue) && sysSlot is not null)
                    LastDutySys = sysSlot.Value;
                _lastWrite = nowTs;
                _lastHeartbeat = nowTs;
                LastError = null;
                _failStreak = 0;

                // 补上待播报事件的实际转速：界面要告诉用户「切到狂暴后
                // 风扇目标从 50% 变成 75%」，光说换了曲线没有量。
                var sw = _switch;               // 先取本地引用：ack 可能刚把它置 null
                if (sw is not null) sw["duty"] = LastDuty;
            }
            return true;
    }

    private (double? Sys, bool SysOk, bool SysControlled, List<CurvePoint> SysCurve) ResolveSysTemp(
        double? cpu, bool cpuOk, double? gpu, bool gpuOk, double? sysRaw, bool sysRawOk)
    {
        // ---- 先判 a2 到底是"独立 SYS 传感器"还是"固件拿另一路温度填的字节" ----
        //
        // 现场（2026-12-13，隐星 G16 采集包）：CPU 60/61℃、GPU 47/48℃ 时，a2 四次采样
        // **全部等于 GPU 温度**（47/47、48/48、48/48、47/47）—— 这个字节就是 GPU 温度的副本。
        // 只听它 ⇒ CPU 比 GPU 热十几度，SYS 还是按 GPU 那个数在跑。
        //
        // 怎么区分（只有一种可靠样本）：**CPU 与 GPU 明显不同**的那几拍。两路差不多时
        // a2 等于谁都说明不了问题（凉机三路都停在 45 上下，相等是常态）。
        //   · 这种样本里 a2 恒等于其中一路 ⇒ 是镜像（固件拿那一路填的）；
        //   · a2 与两路都不等 ⇒ 是真的独立传感器，照旧按它自己的温度算。
        // 判据要求"镜像样本占压倒多数"（≥3 拍且 ≥4 倍于例外），容忍两帧读取时差
        // 造成的偶发 1℃ 不一致。
        if (sysRawOk && cpuOk && gpuOk && Math.Abs(cpu!.Value - gpu!.Value) >= SysEchoDelta)
        {
            if (sysRaw == cpu || sysRaw == gpu) _sysEchoHits++;
            else _sysOwnHits++;
        }
        var sysEcho = SysTempEcho;
        if (sysEcho && !_sysEchoLogged)
        {
            _sysEchoLogged = true;
            Console.WriteLine(Loc.T("[fancurve] SYS 温度判定：0x0207 的 a2 恒等于 CPU/GPU 温度")
                              + Loc.T($"（{_sysEchoHits} 拍镜像 / {_sysOwnHits} 拍例外），")
                              + Loc.T("按三路里最热那一路调速"));
        }

        var sys = sysRaw;
        var sysOk = sysRawOk;

        // ⚠️ 镜像 / 读不到 ⇒ 退到 **CPU 与 GPU 里更热的那一路**；真传感器 ⇒ 照旧用它。
        //    取最热是**安全方向**：第三路本来就是散热兜底，按更热的数跑只会更凉、不会更热。
        //
        // ⚠️ 只有**这台机器真有第三路**（`HasSysChannel`）才这么算：两风扇机上
        //    `curve_sys` 常常是导入原厂曲线时顺手写进来的（`debug_sys_curve` 那套），
        //    让它"控制"等于对外报一个永远写不下去的 duty（`EcHal` 里 UFA3 恒 255）。
        if (_hw.HasSysChannel && (!sysOk || sysEcho))
        {
            sys = MaxOf(cpuOk ? cpu : null, gpuOk ? gpu : null);
            sysOk = sys is not null;
        }
        var sysCurve = CurveSys;
        var sysControlled = sysOk && sysCurve.Count > 0;

        return (sys, sysOk, sysControlled, sysCurve);
    }

    private void ResetTempFailSafe()
    {
            // 有任意一路有效温度：清掉"无有效温度"的计时；若之前已为安全交回固件，
            // 清掉旧目标与节流，让本拍按正常曲线重新接管。
            if (_noTempSince is not null || _tempFailSafe)
            {
                _noTempSince = null;
                if (_tempFailSafe)
                {
                    _tempFailSafe = false;
                    LastDuty = null;
                    LastDutyGpu = null;
                    LastDutySys = null;
                    Protecting = false;
                    ProtectTemp = null;
                    _lastWrite = 0.0;
                    _lastHeartbeat = _now();
                    Console.WriteLine(Loc.T("[fancurve] 温度读数恢复，软件曲线重新接管"));
                }
            }

    }

    private (int? Cpu, int? Gpu, int? Sys) ComputeDuties(
        double? cpu, bool cpuOk, double? gpu, bool gpuOk, double? sys, bool sysControlled, List<CurvePoint> sysCurve)
    {
        int? dutyCpu;
        int? dutyGpu;
        int? dutySys;
        // ⚠️ 保护用的温度也必须**先过合理性校验**（2026-11-12 修）：以前传的是原始
        //    cpu/gpu，一路读到 `0xFFFFFFFF` / 负值这类坏值时 ptemp 恒 ≥ 墙 ⇒
        //    两路永久顶到 max_duty、而且永远退不出来（释放条件要求 ptemp 落回墙以下），
        //    界面横幅还会显示"测得 4294967295 °C"。坏的那一路按"没有读数"处理。
        var ptemp = ProtectTempOf(cpuOk ? cpu : null, gpuOk ? gpu : null);
        var wall = Wall;
        if (ptemp is not null && (ptemp >= wall || (Protecting && ptemp >= wall - Hysteresis)))
        {
            dutyCpu = MaxDuty;
            dutyGpu = MaxDuty;
            // 保护是保险丝：SYS 只要在由曲线控制，也一起顶满（它也是散热的一部分）。
            dutySys = sysControlled ? MaxDuty : null;
            Protecting = true;
            ProtectTemp = ptemp;
        }
        else
        {
            // ⚠️ 曲线为空（`curve_cpu: []`）时**不能**交给 Interp：它给空曲线的语义是
            //    "返回下限"，接管后会把这一路死死钉在 min_duty=30%（约 1500 RPM），
            //    直到温度撞墙才顶到 100% —— 正是 2026-10-13 那次事故的形态。
            //    （空数组不会被 Cfg 的双曲线迁移补上：迁移只补 null，不补 `[]`。）
            //    SYS 那一路早在上面用 `sysCurve.Count > 0` 守住了，这里补齐 CPU/GPU。
            var cpuCurve = CurveCpu;
            var gpuCurve = CurveGpu;
            dutyCpu = cpuOk && cpuCurve.Count > 0 ? Interp(cpuCurve, cpu!.Value) : null;
            dutyGpu = gpuOk && gpuCurve.Count > 0 ? Interp(gpuCurve, gpu!.Value) : null;
            dutySys = sysControlled ? Interp(sysCurve, sys!.Value) : null;
            Protecting = false;
            ProtectTemp = null;
        }

        return (dutyCpu, dutyGpu, dutySys);
    }

    /// <summary>
    /// 没有任何一路有效温度时的安全兜底：计时达到 <see cref="NoTempReleaseSeconds"/>
    /// 就主动交回 EC 固件，避免 UFA 停在最后一次写入的低目标上。
    /// 温度恢复后由 <see cref="Step"/> 重新接管；期间曲线线程继续运行以等待读数。
    /// </summary>
    private void HandleNoValidTemp(int gen)
    {
        var now = _now();
        if (_noTempSince is null || now < _noTempSince.Value) _noTempSince = now;
        if (_tempFailSafe) return;
        if (now - _noTempSince.Value < NoTempReleaseSeconds) return;

        // 没写过 UFA（或已交回过）：EC 本来就由固件调速，不需要发交回命令。
        if (_hw.DutyApplied is null)
        {
            _tempFailSafe = true;
            LastDuty = null;
            LastDutyGpu = null;
            LastDutySys = null;
            _lastWrite = 0.0;
            _lastHeartbeat = now;
            Console.WriteLine(Loc.T("[fancurve] 连续 18 秒没有有效温度读数，保持 EC 固件调速；温度恢复后重新接管"));
            return;
        }

        lock (_hwGate)
        {
            if (!StillOwner(gen)) return;
            _hw.ReleaseToEc();
        }

        _tempFailSafe = true;
        LastDuty = null;
        LastDutyGpu = null;
        LastDutySys = null;
        Protecting = false;
        ProtectTemp = null;
        _lastWrite = 0.0;
        _lastHeartbeat = now;
        Console.WriteLine(Loc.T("[fancurve] 连续 18 秒没有有效温度读数，已交回 EC 固件并停写；温度恢复后重新接管"));
    }

    // ================================================================ 温度选择

    /// <summary>
    /// 保护专用 = CPU/GPU 取最高，**与两路曲线刻意不同**：
    /// 曲线是控制策略（各听各的），保护是保险丝（任一边摸到墙都得管）。
    /// 只想防一边就把墙调高 —— 绝不会再出现"只听 CPU 所以 GPU 烧到 100 也不加速"。
    /// </summary>
    public static double? ProtectTempOf(double? cpu, double? gpu) => MaxOf(cpu, gpu);

    private static double? MaxOf(double? a, double? b)
    {
        if (a is null) return b;
        if (b is null) return a;
        return Math.Max(a.Value, b.Value);
    }
}
