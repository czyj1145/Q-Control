using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Lights;

namespace QControl.App;

/// <summary>
/// AppState 分片：**键盘背光自动熄灭**。
///
/// 两个独立行为，各一个配置键（一个控件只表达一件事）：
///   · `auto_off_min` —— 闲置 N 分钟（键鼠无输入）熄灯。0 = 不做；
///   · `auto_off_on_lock` —— 锁屏时立刻熄灯（锁屏图片一出现就算锁）。
///
/// **跟着四套灯效档案走**（2026-11-19 用户要求）：这两个键存在 `perf.modes[档].light` 里，
/// 办公 / 游戏 / 狂暴 / 自定义各一份，切到哪一档就用哪一档的策略；
/// **某档没设过 = 不自动熄灭**（默认就不该自己动硬件），见 <see cref="EffectiveAutoOff"/>。
///
/// 恢复条件只有一条：**解锁了 且 最近 2 秒内有输入**。这条同时覆盖了
/// 「睡眠唤醒」—— GetLastInputInfo 的 tick 在休眠期间不累加，醒来闲置值仍然很大，
/// 所以唤醒后不会自己亮起来，直到用户真的动了键鼠（那时说明有人在用）。
///
/// ⚠️ 三条不能省的规矩：
///   ① **熄灯前必须看 EC 真值**（快照里的 `ec.backlight_level`），不能按配置猜 ——
///      用户按 FN+2 把灯关掉时我们什么都不用做，凭配置猜就会"熄"一个已经黑着的灯，
///      然后再"恢复"成亮的（凭空点亮）。
///   ② **恢复前必须再看一眼真值**：熄灯期间用户按 FN+2 / 点界面把灯打开了 ⇒
///      现在的档位不是 0，那就不许拿旧的 saved_level 覆盖（那是用户的动作）。
///   ③ 写 EC 慢（一条 ~46ms × 分区数 + 节流），**不占采样线程**：判断在采样拍里做，
///      实际写入丢独立线程，且失败后 30 秒冷却 —— 否则每次输入都重试一遍，
///      EC 命令队列会把采样和曲线一起拖住。
/// </summary>
public sealed partial class AppState
{
    /// <summary>
    /// 0 = 没熄；1 = 闲置熄灯；2 = 锁屏熄灯。
    /// ⚠️ volatile：判断在采样线程、真正的写入在后台 Task 里（收尾要回滚这个状态），
    ///    不标的话后台那次写入可能对采样线程不可见（表现为"熄了又立刻恢复"）。
    /// </summary>
    private volatile int _autoOffBy;

    /// <summary>熄灯前记下的档位（1/2）。-1 = 没有记录。</summary>
    private volatile int _autoOffSavedLevel = -1;

    /// <summary>用户手动写背光的代数。后台熄灯线程开工前比对，变了就放弃 —— 不抢用户的动作。</summary>
    private int _autoOffUserToken;

    /// <summary>写入失败后的冷却（TickCount64 毫秒）。</summary>
    private long _autoOffCooldownUntil;

    /// <summary>后台写入单飞。</summary>
    private int _autoOffBusy;

    /// <summary>"不允许写 EC"这个原因只记一次日志。</summary>
    private bool _autoOffDeniedLogged;

    private const long AutoOffCooldownMs = 30_000;

    /// <summary>
    /// 上一次恢复尝试没有当场成功（被写批单飞挡住 / 写失败 / 权限被挡）：冷却结束后
    /// **不等用户输入**直接再试。没有它，重试仍依赖"最近 2 秒内有输入"——用户熄灯后
    /// 动一下键鼠试试灯、然后停手等亮的话，没有任何路径会再点亮键盘（用户报的
    /// "熄灭之后有概率不会亮起来"的主因）。
    /// </summary>
    private volatile bool _autoOffRetryDue;

    /// <summary>恢复连续失败次数（只在后台写线程上动；到 <see cref="AutoOffRetryMax"/> 就销账）。</summary>
    private int _autoOffRetryFails;

    /// <summary>连续失败到这个数就放弃本次恢复：那已经是 EC 层面的持续故障，无限重试只会每 30 秒写一次坏 EC。</summary>
    private const int AutoOffRetryMax = 5;

    /// <summary>
    /// 上一拍的系统空闲毫秒数（只由采样线程读写）。本拍比它短 = 两拍之间发生过键鼠输入
    /// —— 这是恢复判据的"输入边沿"，不依赖拍间隔；采样拍被拖慢（EC 卡顿、满载）超过
    /// 2 秒窗口时，用户一次真实的"回来了"不会再被整拍跳过。
    /// </summary>
    private long _prevIdleMs;

    // 「最近有输入」的判据（2 秒）跟着判定一起搬进了 Core，见 AutoOffRule.IdleResetMs。

    /// <summary>
    /// 采样循环里每拍调一次（`Loop`）。只做判断 + 起后台写入，本身很快。
    /// </summary>
    private void TryAutoOffBacklight(JsonObject? snap)
    {
        var (minutes, onLock) = EffectiveAutoOff();
        var coolingDown = Environment.TickCount64 < _autoOffCooldownUntil;

        // 恢复写失败时状态会留着等重试（见 RestoreBacklightAsync）：冷却期内别每拍再起一个任务。
        // 熄灯写失败时状态已经回滚为 0，所以这里不会挡住正常的"到点再熄"。
        if (_autoOffBy != 0 && coolingDown) return;

        // 功能被关掉：如果灯正黑着，先恢复（用户关开关不等于喜欢黑着键盘）
        if (minutes <= 0 && !onLock)
        {
            if (_autoOffBy != 0) _ = RestoreBacklightAsync("功能已关闭");
            return;
        }

        var locked = SessionLocked();
        var idle = IdleMilliseconds();

        // 「有新输入」的边沿：本拍空闲比上拍短 = 两拍之间发生过键鼠输入。
        // 恢复判据不能只靠 idle<2s 的绝对窗口：采样拍被拖慢（EC 传输卡顿、系统满载）
        // 超过窗口时，一次真实的"回来了"会被整拍跳过 —— 表现为"动了一下灯不亮，再动才亮"。
        var inputFalling = idle < _prevIdleMs;
        _prevIdleMs = idle;

        // 判定顺序（先恢复、再冷却、锁屏优先于闲置）在 Core，见 AutoOffRule 的注释。
        switch (AutoOffRule.Decide(
                    offBy: _autoOffBy,
                    locked: locked,
                    idleMs: idle,
                    coolingDown: coolingDown,
                    minutes: minutes,
                    onLock: onLock,
                    retryDue: _autoOffRetryDue,
                    idleFalling: inputFalling))
        {
            case AutoOffAction.Restore:
                _ = RestoreBacklightAsync("已恢复");
                return;

            case AutoOffAction.TurnOffLock:
                _ = TurnOffBacklightAsync(2, snap);
                return;

            case AutoOffAction.TurnOffIdle:
                _ = TurnOffBacklightAsync(1, snap);
                return;

            default:
                return;
        }
    }

    /// <summary>
    /// **键盘上此刻显示的那一档**的自动熄灯策略：
    ///   · 这一档自己有（`perf.modes[档].light` 里的 `auto_off_min` / `auto_off_on_lock`）⇒ 用它；
    ///   · 没设过 ⇒ **不自动熄灭**（0 / false）。
    ///
    /// 没设过**不拿全局 `presets.light` 顶**（2026-11-19 用户定「默认改为不自动熄灭」）：
    /// 默认是一盏灯就不该自己灭 —— "会替你动硬件"的功能，默认必须关。
    /// 全局那两个键只留给老配置读、不再参与判定（界面上也没有编辑器了）。
    ///
    /// 判定用 <see cref="LiveBacklightKey"/> —— 与"这一档是不是当前档"、切档重放共用同一份口径
    /// （自定义接管开着时当前那一套是 `custom`）。读不到系统档时同样按"不熄"处理。
    /// </summary>
    private (int Minutes, bool OnLock) EffectiveAutoOff()
    {
        // LiveBacklightKey 要在取配置锁之前调（它会经 CurrentPerfKey 拿 AppState 锁，
        // 持配置锁再拿别的锁会撞上 ABBA 规矩）。
        if (LiveBacklightKey() is not { } key) return (0, false);
        // 采样拍每拍读一次，而界面 / HTTP 线程会原地改同一棵 `perf.modes`（SetAutoOff、
        // 记亮度、重放写档案都在 `_model.SyncRoot` 内）—— 无锁枚举会撞上 Collection was
        // modified，被 Loop 的 catch 吞掉后这一拍就不自动熄灯了。
        lock (_model.SyncRoot)
        {
            return BacklightModes.AutoOffOf(_model.Presets, key) is { } own
                ? (own.Minutes, own.OnLock)
                : (0, false);
        }
    }

    /// <summary>
    /// 写某一档的自动熄灯策略（`POST /api/backlight/auto-off`）。
    /// `mode` 为 null ⇒ 写当前这一档（自定义接管开着时就是 `custom`）。
    ///
    /// 只在写的是**当前这一档**时才作废旧状态机：改了别的档不影响现在的行为。
    /// 当前这一档从"熄灯"改成"不熄"而灯正黑着 ⇒ 立刻恢复（`ResetAutoOffState` 的语义）。
    /// </summary>
    internal JsonObject SetAutoOffForMode(string? mode, int minutes, bool onLock)
    {
        var key = BacklightModes.Key(mode) ?? LiveBacklightKey();
        if (key is null)
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = "读不到当前系统档，没法决定这份自动熄灭存进哪一档",
            };

        var value = new BacklightModes.AutoOff(minutes, onLock);
        bool written;
        lock (_model.SyncRoot)
        {
            written = BacklightModes.SetAutoOff(_model.Presets, key, value);
            if (written) _model.Save();
        }
        if (!written)
            return new JsonObject { ["ok"] = false, ["mode"] = key, ["error"] = "这一档写不进去（档位键不认识）" };

        var live = IsLiveBacklightMode(key);
        if (live) ResetAutoOffState();

        Console.WriteLine(Loc.T($"[light] 自动熄灭：把「{BacklightModes.Label(key)}」档设为 ")
                          + (minutes <= 0 && !onLock
                              ? Loc.T("不自动熄灭")
                              : (onLock ? Loc.T("锁屏 / 睡眠时熄") : Loc.T($"闲置 {minutes} 分钟熄")))
                          + (live ? Loc.T("（当前档，立即生效）") : Loc.T("（切到该档才生效）")));

        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = key,
            ["minutes"] = Math.Clamp(minutes, 0, 60),
            ["on_lock"] = onLock,
            ["live"] = live,
        };
    }

    /// <summary>
    /// 熄灯。`_autoOffBy` 立刻置位（乐观），失败在后台线程里回滚。
    /// 注意：置位前先确认 EC 真值是亮的 —— 黑着就别记状态，否则会"恢复"出一盏被用户关掉的灯。
    /// </summary>
    private Task TurnOffBacklightAsync(int kind, JsonObject? snap)
    {
        if (!Current.WritesAllowed)
        {
            // 只记一次：用户看到"设了没反应"时，日志里得有原因（每秒一条会把日志顶爆）
            if (!_autoOffDeniedLogged)
            {
                _autoOffDeniedLogged = true;
                Console.Error.WriteLine(Loc.T("[light] 自动熄灯没生效：现在不允许写 EC（") + Current.DenyHint() + "）");
            }
            return Task.CompletedTask;
        }

        var level = CurrentBacklightLevel(snap);
        if (level is null or 0) return Task.CompletedTask;

        // ⚠️ 顺序是「先抢单飞、再记状态」（2026-12-06 审查 B7）：`RunAutoOffWrite` 抢不到
        //    单飞时会**什么都不做直接返回**，状态要是先记成了"已熄灯"，这台机器就卡在
        //    `_autoOffBy != 0` 上 —— EC 一个字节都没写，界面/恢复逻辑都以为灯是黑的。
        //    抢不到就原样退出，下一拍再来。
        if (Interlocked.Exchange(ref _autoOffBusy, 1) == 1) return Task.CompletedTask;

        _autoOffSavedLevel = level.Value;
        _autoOffBy = kind;

        var token = Volatile.Read(ref _autoOffUserToken);
        return RunAutoOffWork(async () =>
        {
            var error = await Task.Run(() => WriteBacklightLevel(0)).ConfigureAwait(false);

            if (Volatile.Read(ref _autoOffUserToken) != token)
            {
                // 用户在写入期间动了背光 —— 但 **0 已经落地了**（这条 Task.Run 已完成），
                // 用户的颜色被这一笔盖掉。旧写法只清记账、什么都不补 ⇒ 键盘黑着且
                // 没有任何路径会再点亮它（用户看到"调色后灯自己灭了，还不回来"）。
                // 这里按用户**刚选的那一档**补回来；颜色走的是 presets 里用户刚更新的那份。
                //
                // ⚠️ 不能回落到硬编码的高亮档（老写法是 `_autoOffSavedLevel > 0 ? … : 2`）：
                //    `NotifyBacklightUserWrite` 早把 `_autoOffSavedLevel` 清成 -1 了，
                //    于是"用户刚把灯关掉（0）"也会被强行点亮到 2（2026-12-06 审查 B7）。
                if (error is null)
                {
                    int? want = null;
                    if (LiveBacklightKey() is { } key)
                    {
                        // 读配置要进锁：界面线程可能正在写同一棵树（同 B4 那类并发读）
                        lock (_model.SyncRoot)
                            want = BacklightModes.ForMode(_model.Presets, key)?.Level;
                    }
                    // want == 0 = 用户就是要关灯，别再写；读不到（null）才退回默认档 2。
                    if (want is not 0) WriteBacklightLevel(want ?? 2);
                }
                _autoOffBy = 0;
                _autoOffSavedLevel = -1;
                return;
            }

            if (error is not null)
            {
                _autoOffBy = 0;
                _autoOffSavedLevel = -1;
                _autoOffCooldownUntil = Environment.TickCount64 + AutoOffCooldownMs;
                Console.Error.WriteLine(Loc.T("[light] 自动熄灯失败：") + error);
                return;
            }

            Console.WriteLine(kind == 2
                ? Loc.T("[light] 锁屏：键盘背光已熄灭")
                : Loc.T("[light] 闲置：键盘背光已熄灭"));
        });
    }

    /// <summary>恢复。真正开跑之后，任何结局都把状态清掉 —— 反复重试只会把 EC 命令队列占满。</summary>
    private Task RestoreBacklightAsync(string why)
    {
        var saved = _autoOffSavedLevel > 0 ? _autoOffSavedLevel : 2;
        var token = Volatile.Read(ref _autoOffUserToken);

        // 写不了 EC（总闸 / 未提权）：状态留着，冷却后若权限回来还能恢复。
        // 直接销账的话，用户刚把 EC 控制打开，键盘却一直黑着，没有任何路径会再点亮它。
        // ⚠️ 必须挂重试待办：权限回来后不该等用户"恰好再动一次键鼠"才恢复。
        //    日志与熄灯路径共用"只记一次"的标志，否则冷却循环每 30 秒刷一行。
        if (!Current.WritesAllowed)
        {
            _autoOffCooldownUntil = Environment.TickCount64 + AutoOffCooldownMs;
            _autoOffRetryDue = true;
            if (!_autoOffDeniedLogged)
            {
                _autoOffDeniedLogged = true;
                Console.Error.WriteLine(Loc.T("[light] 自动熄灯后恢复没生效：现在不允许写 EC（")
                                        + Current.DenyHint() + Loc.T("），权限恢复后会自动再试"));
            }
            return Task.CompletedTask;
        }

        // ⚠️ 上一次自动写入还在飞（熄灯要逐区写，三区机型实测 ~1.4 秒）⇒ **状态先留着，下一拍再来**。
        //    2026-11-03 修：以前在起后台任务**之前**就把 _autoOffBy / _autoOffSavedLevel 清了，
        //    于是这次恢复一旦被单飞挡掉（RunAutoOffWrite 直接 return），熄灯那次写仍会落地，
        //    而恢复再也没有人安排 —— 键盘一直黑着，直到用户自己按 FN+2 / 点界面把灯打开。
        //    留着状态的代价只是"多试几拍"，写不了时由上面的分支收尾。
        //    ⚠️ 2027-01-03 补：被挡的这次恢复必须挂上重试待办 —— 不挂的话，写批落地后的
        //       重试仍要求"用户 2 秒内有输入"；熄灯后马上动一下键鼠试灯的用户恰好全撞进
        //       这个窗口，动完就停手，键盘从此黑到下一次输入。
        if (Volatile.Read(ref _autoOffBusy) == 1)
        {
            _autoOffRetryDue = true;
            return Task.CompletedTask;
        }

        // 这次恢复已实际开跑：消费掉重试待办；结局无论成败都有出口（失败由
        // NoteAutoOffRetryFailure 重新挂起，成功由 ClearAutoOffState 收尾）。
        _autoOffRetryDue = false;

        return RunAutoOffWrite(async () =>
        {
            try
            {
                // 熄灯期间灯被别的路径点亮了（FN+2 / 界面）⇒ 不覆盖用户的动作，
                // 这次恢复也不用再记着（用户已经自己做完了）。
                // ⚠️ 必须**现读 EC**（2026-12-15 修）：原来读的是采样快照 `_cache`，而它可能
                //    是熄灯写落地之前那一拍读到的旧档位（>0）—— 于是把"灯还黑着"误判成
                //    "用户已经点亮"，清掉自动熄灯状态却一个字节都不写，键盘一直黑着。
                //    现读失败就让它抛到 catch：保状态、冷却 30 秒后重试。
                var now = _ec.ReadBacklightLevel();
                if (now > 0)
                {
                    // 灯确实亮着（用户自己开的 / 系统恢复的）：把状态对齐成"亮着"再销账
                    _blSeenLit = true;
                    _blUserOff = false;
                    NoteLastKnownLevel(now);
                    ClearAutoOffState();
                    return;
                }

                if (Volatile.Read(ref _autoOffUserToken) != token) { ClearAutoOffState(); return; }

                var error = await Task.Run(() => WriteBacklightLevel(saved)).ConfigureAwait(false);
                if (error is not null)
                {
                    // ⚠️ 写失败时**保留**熄灯状态：一旦销账，采样线程再也看不到"需要恢复"，
                    //    键盘就会一直黑着（用户只会以为背光坏了）。重试交给待办：冷却 30 秒后
                    //    **不等输入**自动再试；这期间不重复写 EC。
                    NoteAutoOffRetryFailure(error);
                    return;
                }

                ClearAutoOffState();
                // 灯亮回来了：把状态对齐成"亮着"——清掉可能残留的"用户关灯"标记（否则自愈
                // 永远不敢补），并把"上次是亮着"写回盘上（否则下次启动按"上次关着灯"跳过）。
                _blSeenLit = true;
                _blUserOff = false;
                NoteLastKnownLevel(saved);
                Console.WriteLine(Loc.T($"[light] {why}：键盘背光已回到档位 {saved}"));

                // ⚠️ 灯亮回来时（2026-11-21）：上面只写回了**亮度**，颜色仍可能停在旧色 ——
                //    唤醒补写的 3s / 10s 两次会被「锁屏自动熄灭」挡掉（合盖睡眠醒来就是锁屏态）；
                //    自动熄灭期间切档的重放也会被挡掉（ApplyBacklightForMode 会挂同一份待办）。
                //    这里有待办就按当前档重放一次，颜色和档位一起回来。
                //    ⚠️ 重放写的是**档案里的** level（不是刚恢复的 `saved`）：两者正常是同一个值
                //    （FN 改亮度会被 ObserveBacklightLevel 记进档案），只有在"外部改过但没记上"
                //    的边缘情况才会差一档 —— 那种情况以档案为准是可接受的。
                //    待办**不在这里清**：写完 EC 由 ApplyBacklightForMode 销账，这次要是没写成
                //    （EC 写入被关、后面又被熄灯挡掉），下次解锁还能再试（直到待办满 10 分钟过期）。
                if (ResumeReplayPending()
                    && BacklightModes.ReplayKey(CurrentPerfKey(), BacklightCustomOverride) is { } target)
                {
                    Console.WriteLine(Loc.T("[light] 背光恢复：补一次本档灯效（先前那次重放被自动熄灭挡掉了）"));
                    ScheduleBacklightApply(target, "恢复后补写");
                }
            }
            catch (Exception e)
            {
                // 异常与写失败同样处理：保留状态，挂重试待办，冷却后不等输入自动再试
                NoteAutoOffRetryFailure(e.Message);
            }
        });
    }

    /// <summary>
    /// 一次恢复尝试没有成功（写失败 / 异常）：挂起"冷却后重试"的待办。
    ///
    /// 为什么不能只靠"下一拍再判恢复"：恢复判据要求"最近 2 秒内有输入"，用户熄灯后动一下
    /// 键鼠试灯、然后停手等亮的话，没有任何拍子会再给 Restore —— 键盘黑到下次输入。
    /// 连续失败到 <see cref="AutoOffRetryMax"/> 就销账：那已经是 EC 层面的持续故障，
    /// 无限重试只会每 30 秒往坏 EC 上写一笔；销账后"用户再动一下键鼠"与亮度自愈仍是出口。
    /// </summary>
    private void NoteAutoOffRetryFailure(string error)
    {
        var attempt = ++_autoOffRetryFails;
        var giveUp = attempt >= AutoOffRetryMax;
        _autoOffCooldownUntil = Environment.TickCount64 + AutoOffCooldownMs;
        if (giveUp) ClearAutoOffState();
        else _autoOffRetryDue = true;
        Console.Error.WriteLine(Loc.T("[light] 自动熄灯后恢复失败：") + attempt + "/" + AutoOffRetryMax
                                + " · " + error
                                + (giveUp
                                    ? Loc.T(" —— 连续失败，放弃本次恢复；再动一下键鼠或等亮度自愈仍会补")
                                    : Loc.T("，稍后自动重试")));
    }

    /// <summary>这次熄灯已经收尾（恢复成功 / 用户自己点亮 / 连续失败放弃）：销账，状态机回到"灯亮着"。</summary>
    private void ClearAutoOffState()
    {
        _autoOffBy = 0;
        _autoOffSavedLevel = -1;
        _autoOffRetryDue = false;
        _autoOffRetryFails = 0;
    }

    /// <summary>后台单飞执行（同一时刻只有一个自动熄灯/恢复动作）。</summary>
    private Task RunAutoOffWrite(Func<Task> work)
    {
        if (Interlocked.Exchange(ref _autoOffBusy, 1) == 1) return Task.CompletedTask;
        return RunAutoOffWork(work);
    }

    /// <summary>
    /// 已经在 <see cref="_autoOffBusy"/> 上的那一半：只管跑、收尾时放开单飞。
    /// 熄灯那条路要"先占位再记状态"，所以拆出这一层（见 <see cref="TurnOffBacklightAsync"/>）。
    /// </summary>
    private Task RunAutoOffWork(Func<Task> work)
    {
        return Task.Run(async () =>
        {
            try { await work().ConfigureAwait(false); }
            catch (Exception e) { Console.Error.WriteLine(Loc.T("[light] 自动背光异常：") + e.Message); }
            finally { Interlocked.Exchange(ref _autoOffBusy, 0); }
        });
    }

    /// <summary>
    /// 用户（界面 / FN 路径）动过背光：作废自动熄灯的状态与在飞的写入。
    /// 必须在**每一次成功的背光下发**之后调用，否则状态机会拿旧状态覆盖用户的选择。
    /// </summary>
    internal void NotifyBacklightUserWrite()
    {
        Interlocked.Increment(ref _autoOffUserToken);
        _autoOffBy = 0;
        _autoOffSavedLevel = -1;
    }

    /// <summary>
    /// 用户通过界面明确设定了亮度档（0/1/2）：把「用户关灯」这一位与跨进程「上次亮度」
    /// 同步成用户的选择。
    ///
    /// 为什么需要（2026-12-15）：这两份状态原来只在「采样拍看到 EC 外部变化」时更新，
    /// 而界面自己的写会进 1.5 秒静默期 —— 界面把灯点亮之后它们还停在旧值：
    /// `_blUserOff=true` 挡住亮度自愈，`backlight.json` 仍是 0，下次启动按「上次关着灯」
    /// 跳过不点亮。反过来界面点「关闭」时也必须有这一笔，否则自愈会把用户关掉的灯点回来。
    /// </summary>
    internal void NoteBacklightUserLevel(int level)
    {
        if (level <= 0)
        {
            _blUserOff = true;
            NoteLastKnownLevel(0);
            return;
        }
        _blSeenLit = true;
        _blUserOff = false;
        NoteLastKnownLevel(level);
    }

    /// <summary>
    /// 配置里的自动熄灯策略变了（设置页改键）：旧的"熄灯前档位"作废。
    /// 如果灯正黑着，先把它恢复 —— 只是清状态的话，下一拍会看到一个已经为 0 的档位，
    /// 既不会再熄（本来就是黑的）也不会再恢复（没有状态），键盘就一直黑着。
    /// </summary>
    internal void ResetAutoOffState()
    {
        if (_autoOffBy != 0)
        {
            // 恢复任务自己会清状态；这里**不要** token++，否则会把这次恢复自己作废
            _ = RestoreBacklightAsync("配置已变");
            return;
        }
        _autoOffSavedLevel = -1;
    }

    /// <summary>EC 里的当前档位（读快照；读不到返回 null，绝不猜）。</summary>
    private static int? CurrentBacklightLevel(JsonObject? snap)
    {
        if (snap?["ec"] is not JsonObject ec || ec["error"] is not null) return null;
        return Num(ec["backlight_level"]) is { } v ? (int)v : null;
    }

    internal bool CanWriteBrightnessOnly(int level, int? effect, IReadOnlyList<(int Addr, int[] Rgb)> zones)
    {
        var device = Current;
        if (device.KbZones != 3 || device.ExtraLightAddrs.Count != 0) return false;
        BacklightProfile? saved;
        lock (_model.SyncRoot)
            saved = BacklightModes.Snapshot(_model.Presets["backlight"] as JsonObject, level);
        return BacklightEffectSwitch.CanUseMiddleZone(device.Id, SystemProduct, level, effect, zones, saved);
    }

    /// <summary>
    /// 按 `presets.backlight` 里的分区颜色 / 灯效，把指定档位写到 EC。
    /// 返回 null = 成功；否则是一句给用户看的原因。
    ///
    /// 快捷控制在开灯状态下只调亮度。总开关切换及自动恢复仍提交完整配色。
    /// </summary>
    private string? WriteBacklightLevel(int level, bool levelOnly = false, JsonObject? receipt = null)
    {
        var effect = (int)(Num(_model.Get(JsonValue.Create(1), "backlight", "effect")) ?? 1);

        var zones = new List<(int Addr, int[] Rgb)>();
        if (_model.Get("backlight", "zones") is JsonArray arr && arr.Count > 0)
        {
            foreach (var node in arr)
            {
                if (node is not JsonObject zo) continue;
                if (Num(zo["addr"]) is not { } addr) continue;
                if (zo["rgb"] is not JsonArray rgb || rgb.Count != 3) continue;
                zones.Add(((int)addr, [
                    Math.Clamp((int)(Num(rgb[0]) ?? 255), 0, 255),
                    Math.Clamp((int)(Num(rgb[1]) ?? 255), 0, 255),
                    Math.Clamp((int)(Num(rgb[2]) ?? 255), 0, 255),
                ]));
            }
        }

        // 独立灯珠（Logo / 尾灯）必须**跟着同一次**熄 / 亮：以前只写键盘三区，
        // 锁屏或闲置熄灯后尾灯还亮着一条（ZERO 的尾灯在机身后侧，夜里很显眼）。
        // 颜色取 `presets.backlight` 里当前生效的那份 —— 与界面 force 全写同一来源；
        // 没记过颜色的机型自动跳过（ApplyExtraLights 只认 body 里出现的键）。
        // ⚠️ 流光溢彩时它会自己跳过（只走键盘），这里不用再判一次。
        var extras = new JsonObject();
        foreach (var name in Current.ExtraLightAddrs.Keys)
        {
            if (_model.Get("backlight", name) is JsonArray saved) extras[name] = saved.DeepClone();
            // 这一路自己的灯效也要带上：亮/灭只是档位变化，不该把它顺手改成键盘那一档的灯效
            if (_model.Get("backlight", name + "_effect") is JsonNode eff) extras[name + "_effect"] = eff.DeepClone();
            // 每颗灯自己的亮度档也带上：熄灯（level=0）时统一写 0，恢复时各回各的档
            if (level > 0 && _model.Get("backlight", name + "_level") is JsonNode ownLv)
                extras[name + "_level"] = ownLv.DeepClone();
        }

        try
        {
            // ⚠️ 写之前就先标记（2026-12-15）：三区逐条写要跨几个采样拍，只在写完之后才标
            //    的话，写批中途采样拍读到的 0（熄灯第一条落地了）会被当成"外部改成 0" ——
            //    记成用户关灯、把 backlight.json 写成 0，亮度自愈从此不补。
            MarkBacklightEcWrite();
            if (zones.Count > 0)
            {
                var single = levelOnly && CanWriteBrightnessOnly(level, effect, zones);
                var result = _ec.SetBacklightZones(level, zones, effect, brightnessOnly: single);
                if (receipt != null) receipt["wrote"] = result["wrote"]?.DeepClone();
            }
            // 键盘没有分区、只有独立灯珠的机型（ZERO NLZE）：亮度就靠写那两路带下去 ——
            // 0x0100 的 level 是 LED 引擎的全局档位，写哪一路 EC 都会把它记成当前亮度
            // （采集实证：写 addr 5 的 0→2 档，status@20 跟着变）。
            // 这种情况**不要**再发一条默认地址的整条写（默认 addr 6 在这台上没人证明过是什么）。
            else if (extras.Count == 0) _ec.SetBacklight(level, effect: effect);

            if (extras.Count > 0) ApplyExtraLights(extras, level, effect);

            // 恢复亮灯也是我们自己写的 EC ⇒ 下一拍读到的亮度变化不认成 FN 键
            MarkBacklightEcWrite();
            return null;
        }
        catch (Exception e)
        {
            return "下发背光失败：" + e.Message;
        }
    }

    /// <summary>
    /// 灯光总开关（`presets.backlight.enabled`）。关闭时先把开关落盘再写「灯效码 0 + 零亮度 + 黑色」：
    /// `EcHal.SetBacklight` 在总开关关闭期间把任何写入都强制成这一帧，FN 亮度键与后台重放都点不亮。
    /// 打开时恢复档案里的颜色 / 灯效与当前档位。返回 null = 成功，否则是错误说明。
    /// </summary>
    internal string? SetBacklightPower(bool on, int level, JsonObject receipt)
    {
        // 亮度从 50% 调到 100% 时总开关没变，失败也不能反转开关。
        var previous = _model.Get("backlight", "enabled") is not JsonValue previousValue ||
                       !previousValue.TryGetValue<bool>(out var enabled) || enabled;
        if (previous != on)
        {
            var saved = _model.Set(["backlight", "enabled"], JsonValue.Create(on));
            if (!saved.Ok) return saved.Error;
        }
        try
        {
            NotifyBacklightUserWrite();
            var lv = on ? Math.Clamp(level <= 0 ? 2 : level, 1, 2) : 0;
            var err = WriteBacklightLevel(lv, levelOnly: BacklightEffectSwitch.IsLevelChange(previous, on),
                receipt: receipt);
            if (err is null && !on)
            {
                // 键盘灯效为流光溢彩（7）时 ApplyExtraLights 按原厂边界跳过独立灯珠；
                // 但总开关关灯必须把 Logo / 尾灯也一起熄掉，这里逐路补一条全零。
                foreach (var addr in Current.ExtraLightAddrs.Values)
                    _ec.SetBacklight(0, 0, 0, 0, addr, effect: 0);
            }
            if (err is not null)
            {
                if (previous != on) _model.Set(["backlight", "enabled"], JsonValue.Create(previous));
                return err;
            }
            NoteBacklightUserLevel(lv);
            return null;
        }
        catch (Exception e)
        {
            if (previous != on) _model.Set(["backlight", "enabled"], JsonValue.Create(previous));
            return "切换灯光总开关失败：" + e.Message;
        }
    }

    // ================================================================ 平台探测

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    private const int WtsCurrentSession = -1;   // WTS_CURRENT_SESSION
    private const int WtsSessionInfoEx = 25;    // WTSSessionInfoEx

    [DllImport("wtsapi32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "WTSQuerySessionInformationW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSQuerySessionInformation(IntPtr server, int session, int infoClass,
        out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(IntPtr desktop);

    /// <summary>
    /// 距最后一次键鼠输入过了多久（毫秒）。
    /// 用 32 位 tick 做无符号减法：GetLastInputInfo 只给 32 位，跨 49.7 天回绕也成立。
    /// 取不到就返回 0（= 当作"刚有输入"，最保守：不会误熄灯）。
    /// </summary>
    private static long IdleMilliseconds()
    {
        try
        {
            var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
            if (!GetLastInputInfo(ref info)) return 0;
            return unchecked((uint)Environment.TickCount - info.Time);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// 当前是否处于锁屏。**WTS 是唯一判据**，查不到才落兜底：
    ///
    /// ① `WTSQuerySessionInformation(WTSSessionInfoEx)` 的 `SessionFlags` —— 主判据。
    ///    Windows 10/11 的锁屏是两段：先是**锁屏图片**（时间/日期/壁纸），这段仍在用户自己的
    ///    普通桌面上；按任意键才切到 Winlogon 安全桌面、出现 PIN 输入框。②那种"打不开输入桌面"
    ///    的判据只能认出**第二段**，于是熄灯要等到用户敲键盘唤起 PIN —— 2026-11-01 实测：
    ///    锁屏图片出现 3.5 秒后才认出锁屏（详见 DETAILS）。`SessionFlags` 在第一段就置 LOCKED，
    ///    第二段自然也在内：**WTS 答了（含"未锁"）就直接信**。
    /// ② <see cref="InputDesktopLocked"/> —— 兜底，只在 WTS 查不到（极老系统 / API 失败）时用。
    ///
    /// ⚠️ 以前是"两判据取或"：WTS 答"未锁"仍去 OpenInputDesktop/CloseDesktop 兜底一把。
    ///    但解锁态下兜底恒返回 false，那两次系统调用在 0.5 秒一拍的节奏里一天 ~17 万次全是白付
    ///    （占着采样线程）。WTS 覆盖两段锁屏后，"WTS=未锁而兜底=锁"没有真实场景；若真出现，
    ///    代价只是灯晚一拍不灭（用户看得见、可纠正），换来的是每拍省掉一对桌面句柄往返。
    /// </summary>
    private static bool SessionLocked()
    {
        var wts = SessionFlagsLocked();
        return wts is not null ? wts.Value : InputDesktopLocked();
    }

    /// <summary>
    /// WTS 会话标志（`WTS_SESSIONSTATE_LOCK = 0` / `UNLOCK = 1`）。null = 查不到，交给兜底判据。
    ///
    /// 结构 `WTSINFOEX`（Level 1）在 64 位下的实际布局 —— 用探针逐字节 dump 过：
    /// ```
    /// +0  DWORD                  Level            (= 1)
    /// +4  -(4 字节填充：union 里有 LARGE_INTEGER，按 8 字节对齐)
    /// +8  ULONG                  SessionId
    /// +12 WTS_CONNECTSTATE_CLASS SessionState
    /// +16 LONG                   SessionFlags
    /// +20 WCHAR[]                WinStationName   ("Console")
    /// ```
    /// ⚠️ 别按"Level 后面紧跟 SessionId"去读偏移 4 —— 那样读到的是填充 0，SessionState 读成
    /// SessionFlags，永远得到"未锁屏"（第一版探针就是这么被骗的）。
    /// </summary>
    private static bool? SessionFlagsLocked()
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!WTSQuerySessionInformation(IntPtr.Zero, WtsCurrentSession, WtsSessionInfoEx,
                    out buffer, out var bytes)) return null;
            if (buffer == IntPtr.Zero || bytes < 20) return null;
            if (Marshal.ReadInt32(buffer, 0) != 1) return null;      // 只认 Level 1 的布局

            var flags = Marshal.ReadInt32(buffer, 16);
            return flags == 0;                                        // 0 = WTS_SESSIONSTATE_LOCK
        }
        catch
        {
            return null;
        }
        finally
        {
            if (buffer != IntPtr.Zero) WTSFreeMemory(buffer);
        }
    }

    /// <summary>
    /// 兜底判据：能不能打开输入桌面。锁屏切到 Winlogon 桌面后，普通（管理员）进程打开会失败。
    /// **打开失败一律按"没锁屏"处理** —— 宁可少熄一次灯，也不能在用户干活时突然黑灯。
    /// </summary>
    private static bool InputDesktopLocked()
    {
        IntPtr handle = IntPtr.Zero;
        try
        {
            handle = OpenInputDesktop(0, false, 0x0100 /* DESKTOP_READOBJECTS */);
            if (handle != IntPtr.Zero) return false;

            // ERROR_ACCESS_DENIED = 被 Winlogon 桌面挡在外面 ⇒ 真的锁屏了
            var err = Marshal.GetLastWin32Error();
            return err == 5;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (handle != IntPtr.Zero) CloseDesktop(handle);
        }
    }
}
