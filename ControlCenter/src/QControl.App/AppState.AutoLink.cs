using System.Diagnostics;
using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.App;

/// <summary>
/// AppState 分片：**进程联动** + **自动切档的崩溃恢复**（2026-11-28 加）。
///
/// 两件事共用一套状态文件，因为它们吵的是同一个旋钮：
/// <list type="number">
/// <item>进程联动（`presets.perf.link`）：配置里的进程一在跑就切到目标档，退出后还回原来那档。</item>
/// <item>崩溃恢复：自动切档的"原来那一档"以前只记在内存里（`_autoPerfBefore`）。
///   程序崩一次 / 被任务管理器结束，插回电时就再也不知道该恢复成什么，
///   用户会看到"笔记本一直卡在办公模式"。现在落盘，开机补一次。</item>
/// </list>
///
/// 三条纪律（与拔电切办公同源）：
///   · 走四道门：机型/总闸 → 管理员 → arm → 写；写完**读回 APMD** 才算成功；
///   · 不改 `presets.perf.last_mode`（自动切档不是用户的选择）；
///   · 用户中途自己换过档就不恢复（<see cref="ProcessLinkPolicy.RestoreTarget"/>）。
///
/// ⚠️ 进程判定放在采样拍上（每 2 拍扫一次，≈2~4 秒），不另起线程 ——
///    和拔电切档同一个时钟，关着界面也照样生效。
/// </summary>
public sealed partial class AppState
{
    /// <summary>每几拍扫一次进程表（插电 1 秒/拍、电池 2 秒/拍 ⇒ 2~4 秒一次）。</summary>
    private const int LinkTickEvery = 2;

    /// <summary>命中多少拍才切（≈10 秒）：加载器/更新器反复开关子进程不该让档位跳。</summary>
    private const int LinkHoldOnTicks = 5;

    /// <summary>未命中多少拍才恢复（≈30 秒）：退到主菜单又进游戏很常见，别急着还档。</summary>
    private const int LinkHoldOffTicks = 15;

    private int _linkOnStreak;
    private int _linkOffStreak;
    private bool _autoStateRestored;
    private int _linkTick;

    /// <summary>
    /// 还档失败后的重试冷却（<see cref="Environment.TickCount64"/> 毫秒，单调时钟）。
    /// 写失败时状态记录要留着（否则机器永久停在联动档），但也不能每 2 秒刷一条失败日志。
    /// </summary>
    private const int LinkRestoreRetryMs = 30_000;
    private long _linkRestoreRetryAt;

    // ================================================================ 配置

    /// <summary>`presets.perf.link` 整块（缺省 = null ⇒ 功能不存在）。</summary>
    /// ⚠️ 取**副本**：<c>ModelStore.Get</c> 给的是活引用，而 <c>Set(["perf","link",…])</c> 是原地改
    ///    那棵对象 —— 采样拍在锁外读它，撞上一次写入就可能读到半棵（新增键时字典还会扩容）。
    ///    这三个读取方都只读不写，克隆一份最省事。
    private JsonObject? LinkCfg => _model.Get("perf", "link")?.DeepClone() as JsonObject;

    /// <summary>目标档位键（office / game / beast），默认游戏模式。</summary>
    private string LinkTarget
    {
        get
        {
            var t = Str(LinkCfg?["target"]);
            return t is "office" or "game" or "beast" ? t : "game";
        }
    }

    /// <summary>触发进程名单（认文件名，忽略大小写与 `.exe`）。</summary>
    private List<string> LinkProcesses
        => (LinkCfg?["processes"] as JsonArray)?.Select(n => Str(n) ?? "")
                                                 .Where(s => s.Length > 0)
                                                 .ToList()
           ?? [];

    // ================================================================ 状态文件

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
    /// 开机后补一次"把上次自动切过去的档位还回来"。
    /// 只补一次（`_autoStateRestored`）；EC 还没就绪时直接跳过，下一拍不再试 ——
    /// 因为这段最多等 30 秒，等不到就说明这次开机不该动硬件。
    /// </summary>
    /// <param name="plugged">
    /// 这一拍的供电形态（true = 插着适配器 / false = 电池 / null = 读不到）。
    /// 拔电那笔账（`reason="ac"`）**只在还插着电时**才该撤销，见下面的注释。
    /// </param>
    /// <returns>这一拍有没有真的写过档位（true ⇒ 快照里的档位仍是旧值，调用方别再按它判断）。</returns>
    private bool RestoreAutoStateOnStartup(string? currentMode, bool? plugged)
    {
        if (_autoStateRestored) return false;
        if (currentMode is null) return false;        // EC 这一拍没读到档位：再等

        if (LoadAutoState() is not { } st)
        {
            _autoStateRestored = true;
            return false;
        }

        if (st.Reason == "ac")
        {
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

        var why = $"上次（{st.At}）自动切到「{ModeLabelOf(st.Target)}」后程序没来得及还回去";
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

    // ================================================================ 进程联动

    /// <summary>采样拍里调（每 <see cref="LinkTickEvery"/> 拍一次真扫进程表）。</summary>
    private void WatchProcessLink(string? currentMode)
    {
        var cfg = LinkCfg;
        if (cfg is null) return;

        // 功能关掉时：如果我们正按它切过档，就还回去（不然档位会永远停在目标档）
        if (!Truthy(cfg["enabled"]))
        {
            _linkOnStreak = _linkOffStreak = 0;
            if (LoadAutoState() is { Reason: "link" } off2)
            {
                var back = ProcessLinkPolicy.RestoreTarget(currentMode, off2.Target, off2.Prev);
                if (back is null)
                {
                    // 当前档不是我们切的（或没记原档）：这笔账留着只会开机时白清一次。
                    ClearAutoState();
                    _linkRestoreRetryAt = 0;
                }
                else if (Environment.TickCount64 >= _linkRestoreRetryAt)
                {
                    Console.WriteLine(Loc.T($"[link] 联动已关闭：把档位还回 {ModeLabelOf(back)}"));
                    // ⚠️ 先写成功再销账（2026-12-08 审查）：以前无条件 ClearAutoState()，
                    //    EC 写入被拒 / 回读不一致时机器永久停在联动档，且没有任何重试路径。
                    if (SwitchModeForAuto(back, "联动关闭后还档", "restore") == AutoWrite.Done)
                    {
                        ClearAutoState();
                        _linkRestoreRetryAt = 0;
                    }
                    else
                        _linkRestoreRetryAt = Environment.TickCount64 + LinkRestoreRetryMs;
                }
            }
            return;
        }

        var wanted = LinkProcesses;
        if (wanted.Count == 0) return;          // 名单是空的：什么都不会触发（界面上有提示）

        var matched = ProcessLinkPolicy.Matches(RunningProcessNames(), wanted);
        if (matched)
        {
            _linkOnStreak++;
            _linkOffStreak = 0;
        }
        else
        {
            _linkOffStreak++;
            _linkOnStreak = 0;
        }

        if (matched && ProcessLinkPolicy.ShouldActivate(_linkOnStreak, LinkHoldOnTicks))
        {
            _linkOnStreak = 0;
            if (LoadAutoState() is { Reason: "link" } active && active.Target == LinkTarget) return;  // 已经在目标档

            if (currentMode == LinkTarget)
            {
                // 已经是目标档：记一笔（prev 留空 ⇒ 退出时不会去"还"一个我们没改过的档）
                SaveAutoState("link", LinkTarget, null);
                return;
            }

            if (SwitchModeForAuto(LinkTarget, $"检测到联动进程（{string.Join(" / ", wanted.Take(3))}）",
                    "link", prev: currentMode) == AutoWrite.Done)
                _linkRestoreRetryAt = 0;         // 新的一轮联动开始，上一轮还档的冷却不再有意义
            return;
        }

        if (!matched && ProcessLinkPolicy.ShouldRestore(_linkOffStreak, LinkHoldOffTicks))
        {
            _linkOffStreak = 0;
            if (LoadAutoState() is not { Reason: "link" } st) return;

            var back = ProcessLinkPolicy.RestoreTarget(currentMode, st.Target, st.Prev);
            if (back is null)
            {
                Console.WriteLine(Loc.T($"[link] 联动进程已退出，但当前档位是 {currentMode ?? "?"}（不是我们切的），不还档"));
                ClearAutoState();
                _linkRestoreRetryAt = 0;
                return;
            }
            // 上一次还档失败还在冷却：保留状态，等 EC / 权限恢复后再试。
            if (Environment.TickCount64 < _linkRestoreRetryAt) return;
            Console.WriteLine(Loc.T($"[link] 联动进程已退出：{ModeLabelOf(st.Target)} → {ModeLabelOf(back)}"));
            // ⚠️ 销账必须排在写入成功之后（同上）：清了再写，写失败就再也找不到原档了。
            if (SwitchModeForAuto(back, "联动进程已退出，还回原档", "restore") == AutoWrite.Done)
            {
                ClearAutoState();
                _linkRestoreRetryAt = 0;
            }
            else
                _linkRestoreRetryAt = Environment.TickCount64 + LinkRestoreRetryMs;
        }
    }

    /// <summary>只认文件名：拿进程名就够，避免为了取路径去做昂贵的 MainModule 访问。</summary>
    private static List<string> RunningProcessNames()
    {
        var list = new List<string>(256);
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try { list.Add(p.ProcessName); }
                catch { /* 个别进程读不到名字，跳过 */ }
                finally { p.Dispose(); }
            }
        }
        catch
        {
            // 枚举失败 = 这一拍没命中，不该让采样挂掉
        }
        return list;
    }

    /// <summary>
    /// 自动切档的统一执行体（拔电联动 / 进程联动 / 开机恢复 / 还档都走这里）：
    /// 四道门 → arm → 写 → 读回 APMD → 记账。
    ///
    /// `prev` 只有"进程联动第一次切过去"时才传（拔电那条自己记在 <see cref="_autoPerfBefore"/>）。
    /// </summary>
    /// <summary>结果说明见 <see cref="AutoWrite"/>；写档阶段的失败返回 Retry（可能只是通道瞬时占用）。</summary>
    /// <param name="bootReplay">开机重放：静默恢复，不弹 OSD（用户没做任何操作，弹出来像 bug）。</param>
    private AutoWrite SwitchModeForAuto(string target, string why, string reason, string? prev = null,
                                        bool bootReplay = false)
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
            // "还档"本身不该再记一笔（记了会留下一条 reason=restore 的残账，开机时白清一次）
            if (reason != "restore") SaveAutoState(reason, target, prev);
            SyncPlanFor(target);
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
