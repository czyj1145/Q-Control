using System.Text.Json.Nodes;
using QControl.Hal.Msr;
using QControl.Core.Power;

namespace QControl.App;

/// <summary>
/// AppState 分片：**自动切档的崩溃恢复**（2026-11-28 加，2026-12-29 收口）。
///
/// 自动切档（拔电切办公、还档、开机重放）的「原来那一档」以前只记在内存里
/// （<c>_autoPerfBefore</c>）。程序崩一次 / 被任务管理器结束，插回电时就再也不知道
/// 该恢复成什么，用户会看到「笔记本一直卡在办公模式」。现在落盘，开机补一次。
///
/// 三条纪律（与拔电切办公同源）：
///   · 走四道门：机型/总闸 → 管理员 → arm → 写；写完**读回 APMD** 才算成功；
///   · 不改 `presets.perf.last_mode`（自动切档不是用户的选择）；
///   · 用户中途自己换过档就不恢复（<see cref="ProcessLinkPolicy.RestoreTarget"/>）。
///
/// ⚠️ 旧版「进程联动」（`presets.perf.link`，无界面、默认关闭）已由自定义自动化规则
///    取代并移除；状态文件里可能残留的 `reason="link"` 记录开机时直接作废，不再据此写 EC。
///    进程类自动化统一走 <see cref="AppState.Automation"/>。
/// </summary>
public sealed partial class AppState
{
    /// <summary>开机崩溃恢复只补一次。</summary>
    private bool _autoStateRestored;

    private readonly record struct AutoState(string Reason, string Target, string? Prev, string At);

    private static string AutoStatePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "Q-Control", "auto-switch.json");

    private static AutoState? LoadAutoState()
    {
        try
        {
            if (!File.Exists(AutoStatePath)) return null;
            if (JsonNode.Parse(File.ReadAllText(AutoStatePath)) is not JsonObject n) return null;
            var target = Str(n["target"]);
            if (target is null) return null;
            return new AutoState(Str(n["reason"]) ?? "auto", target, Str(n["prev"]), Str(n["at"]) ?? "");
        }
        catch
        {
            return null;
        }
    }

    private static void SaveAutoState(string reason, string target, string? prev)
    {
        try
        {
            var dir = Path.GetDirectoryName(AutoStatePath)!;
            Directory.CreateDirectory(dir);
            var n = new JsonObject
            {
                ["reason"] = reason,
                ["target"] = target,
                ["prev"] = prev,
                ["at"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            };
            // 原子写：采样线程写完就可能被强杀 / 断电，直接覆盖会让下次启动读到半截 JSON，
            // 于是"自动切过档"这条账整个丢了 —— 用户起来发现卡在联动那一档没人还。
            // 与 SelfHealBook / CpuPowerJournal 同一条规矩：临时文件 + Move。
            var tmp = AutoStatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, n.ToJsonString(),
                    new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(tmp, AutoStatePath, overwrite: true);
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 临时文件留着不影响状态 */ }
                throw;
            }
        }
        catch
        {
            // 存不上不影响这次切换本身，只是丢了"崩溃后能还回去"这条保险
        }
    }

    private static void ClearAutoState()
    {
        try
        {
            if (File.Exists(AutoStatePath)) File.Delete(AutoStatePath);
        }
        catch
        {
            // 删不掉就留着：下次开机恢复时会因为"当前档不是目标档"而自己作废
        }
    }

    // ================================================================ 开机补一次

    /// <summary>
    /// 开机后补一次"把上次拔电自动切过去的档位还回来"。
    /// 只补一次（`_autoStateRestored`）；EC 还没就绪时直接跳过，下一拍不再试 ——
    /// 因为这段最多等 30 秒，等不到就说明这次开机不该动硬件。
    /// </summary>
    /// <param name="currentMode">
    /// 这一拍的档位（null = EC 这一拍没读到档位：再等）。
    /// </param>
    /// <param name="plugged">
    /// 这一拍的供电形态（true = 插着适配器 / false = 电池 / null = 读不到）。
    /// 拔电那笔账（`reason="ac"`）**只在还插着电时**才该撤销，见下面的注释。
    /// </param>
    /// <returns>这一拍有没有真的写过档位（true ⇒ 快照里的档位仍是旧值，调用方别再按它判断）。</returns>
    private bool RestoreAutoStateOnStartup(string? currentMode, bool? plugged)
    {
        if (_autoStateRestored) return false;
        if (currentMode is null) return false;

        if (LoadAutoState() is not { } st)
        {
            _autoStateRestored = true;
            return false;
        }

        // 旧版进程联动已移除：清掉它遗留的残账，不再按它动硬件。
        if (st.Reason != "ac")
        {
            _autoStateRestored = true;
            ClearAutoState();
            return false;
        }

        // ⚠️ 拔电自动切档（`reason="ac"`）在**电池上重启程序**时不能撤销（2026-12-10 修）。
        //    那笔账记的是"拔电前那一档"（通常是高性能档），在电池上把它还回去 =
        //    纯电池供电下平白把机器拉回高性能档：多耗电、更热、更吵，而用户什么都没做。
        //    更糟的是插回适配器那一刻的"恢复"从此没人做 —— `_autoPerfBefore` 只活在内存里，
        //    重启后是空的，这笔账又被这里清掉了。
        //    所以：仍用电池 ⇒ **留着这笔账**，交给 `WatchPowerSource` 的回插分支去还。
        if (plugged == false)
        {
            _autoStateRestored = true;
            Console.WriteLine(Loc.T($"[auto] 上次（{st.At}）拔电自动切到「{ModeLabelOf(st.Target)}」后没来得及还回去；")
                              + Loc.T("现在仍在用电池，先不动它（插回适配器时再恢复）"));
            return false;
        }

        // 读不到供电形态（`ACLineStatus` = 255 / `GetSystemPowerStatus` 失败：刚唤醒、
        // ACPI 电池驱动重载）时**不能猜** —— 照"插着电"处理会把机器在电池上拉回高性能档，
        // 正是上面那条要防的事。判不了就下一拍再看，只在开机窗口内等；超时按"不动硬件"收场，
        // 账留着，交给回插分支（与电池上重启同一条路）。
        if (plugged is null)
        {
            if (Environment.TickCount64 - _startedTick <= BootModeRestoreWindowMs) return false;
            _autoStateRestored = true;
            Console.WriteLine(Loc.T($"[auto] 上次（{st.At}）拔电自动切到「{ModeLabelOf(st.Target)}」后没来得及还回去；")
                              + Loc.T("一直读不到供电形态，先不动它（插回适配器时再恢复）"));
            return false;
        }

        _autoStateRestored = true;

        var want = ProcessLinkPolicy.RestoreTarget(currentMode, st.Target, st.Prev);
        if (want is null)
        {
            Console.WriteLine(Loc.T($"[auto] 上次记录（{st.Reason}：{st.Target}←{st.Prev ?? "?"}）已不成立：")
                              + Loc.T($"当前档位是 {currentMode}，不动它"));
            ClearAutoState();
            return false;
        }

        var why = $"上次（{st.At}）拔电自动切到「{ModeLabelOf(st.Target)}」后程序没来得及还回去";
        Console.WriteLine(Loc.T($"[auto] {why}：{currentMode} → {ModeLabelOf(want)}"));
        if (SwitchModeForAuto(want, $"开机恢复：{why}", "restore", bootReplay: true) != AutoWrite.Done)
        {
            // 失败也清掉：反复重试只会在日志里刷屏，用户自己切一下更直接
            ClearAutoState();
            return false;
        }
        ClearAutoState();
        return true;
    }

    /// <summary>
    /// 自动切档的统一执行体（拔电联动 / 开机恢复 / 还档都走这里）：
    /// 四道门 → arm → 写 → 读回 APMD → 记账。
    /// </summary>
    /// <param name="bootReplay">开机重放：静默恢复，不弹 OSD（用户没做任何操作，弹出来像 bug）。</param>
    /// <param name="syncPlan">是否跟性能模式联动 Windows 电源计划；开机/唤醒恢复在有规则生效或
    /// 只补 EC 档位时不跟，免得覆盖用户/规则刚设的计划。</param>
    private AutoWrite SwitchModeForAuto(string target, string why, string reason, string? prev = null,
                                        bool bootReplay = false, bool syncPlan = true)
    {
        var dev = Current;
        if (!dev.WritesAllowed) return AutoFail(why, "EC 写入未开启（机型未适配，或「EC 控制」被关掉）", retry: false);
        if (!_ec.WritesEnabled) return AutoFail(why, "进程内部 EC 总闸是关的", retry: false);
        if (!Truthy(dev.Caps()["perf_modes"])) return AutoFail(why, "本机型没有性能模式可切", retry: false);
        if (ModeNumber(target) is not { } number) return AutoFail(why, $"不认识的目标档位「{target}」", retry: false);
        if (!_ec.IsAdmin()) return AutoFail(why, "EC 写入需要管理员权限", retry: false);

        // 开机恢复 / 还档是在重放用户自己选过的档位：同步原厂 ModeBeforeDC，免得原厂软件
        // 稍后启动时按它记下的旧值把 EC 覆盖回去。拔电切办公不走这里（它刻意不镜像原厂键）。
        var mirrorOem = reason == "restore";
        _hotkey.BeginAutoPerfMode(target);
        var applied = false;
        try
        {
            _ec.Arm(PerfCmd, ttl: 10);
            var written = _ec.SetPerfMode(number, mirrorOem: mirrorOem);
            if (!Truthy(written["ok"]))
                return AutoFail(why, "EC 拒绝写入：" + (Str(written["error"]) ?? "原因未知"), retry: true);

            var want = ApmdOf(target);
            var got = (int)_ec.ReadPerfApmd();
            if (want is { } w && got != w)
                return AutoFail(why, $"写入后回读不一致（期望 APMD {w}，实际 {got}）", retry: true);

            applied = true;
            // "还档"本身不该再记一笔（记了会留下一条 reason=restore 的残账，开机时白清一次）；
            // 自动化规则自己管理还档，不写共用状态文件，避免和拔电切档互相覆盖。
            if (reason is not ("restore" or "automation")) SaveAutoState(reason, target, prev);
            if (syncPlan) SyncPlanFor(target);
            if (PowerModePolicy.AutoSwitchShowsOsd(bootReplay))
                _hotkey.ShowOsd("perf", "性能模式", ModeLabelOf(target), null,
                                HotKey.HotkeyService.PerfLevel(target), 3);
            Console.WriteLine(Loc.T($"[auto] {why}：已切到 {ModeLabelOf(target)}（APMD={got}）"));
            return AutoWrite.Done;
        }
        catch (Exception e)
        {
            return AutoFail(why, e.Message, retry: true);
        }
        finally
        {
            _hotkey.EndAutoPerfMode(target, applied);
        }

        AutoWrite AutoFail(string w, string reasonText, bool retry)
        {
            Console.Error.WriteLine(Loc.T($"[auto] {w}，切到「{ModeLabelOf(target)}」失败：{reasonText}"));
            return retry ? AutoWrite.Retry : AutoWrite.GaveUp;
        }
    }
}
