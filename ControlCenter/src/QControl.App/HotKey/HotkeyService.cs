using System.Text.Json.Nodes;
using QControl.App.Osd;
using QControl.Core.FanCurve;
using QControl.Core.Model;
using QControl.Hal.Ec;
using QControl.Hal.Sensors;
using QControl.Hal.Sys;

namespace QControl.App.HotKey;

/// <summary>
/// FN 快捷键 → OSD 提示的整条链路：WMI 事件 → 帧差分 → 提示条。
///
/// 两类事件、两条路：
///   · `GMC_WMIEvent`：FN 背光 / FN 性能模式等。事件**不带可识别信息**
///     （EventDetail 里那几个字节映射关系不明），只能"按完之后读一次 EC，
///     和上一帧比，谁变了就是谁" —— 也就是阶梯式差分。
///   · `WMI2Event`（CBWMI 设备）：FN+1 飓风模式。事件**自带** FMAX 状态
///     （EVID=0x30，BUFF[0x1E] 交替），一次按键一个事件，不需要差分。
///
/// ⚠️ 阶梯式差分**一律现场读 EC**，绝不用 `/api/status` 的缓存帧：
///    采样周期 1~2.8 秒，事件到达时手上那帧常常是**变化前**的；拿旧帧比基线
///    会把"回到过去"当成新变化 —— 用户报的「从低亮切高亮，却显示低亮」就是它。
/// ⚠️ 每级读到变化就停：EC 命令之间有 0.45s 节流，三级全读一遍要 2 秒多。
/// ⚠️ 两级都落空时**不是没救**：EC 有时慢一步（FN+3 的 APMD 约 0.7s 后才变），
///    所以还要在 +0.6s / +1.2s 现场补读两眼。
/// </summary>
internal sealed class HotkeyService : IDisposable
{
    // ---- 事件类与字段偏移（2026-10-14 真机实证）----
    private const string GmcClass = "GMC_WMIEvent";
    private const string CbwmiClass = "WMI2Event";
    private const byte FanEvid = 0x30;      // BUFF[0] = EVID

    /// <summary>
    /// `WMI2Event` 里 `EVID = 0x33` = **Fn 锁（FnLock）**，状态在 BUFF[27]（0 = 多媒体键优先 / 1 = F1~F12 优先）。
    ///
    /// 2026-12-01 真机实测：连按三次 Fn+Esc，这一位 01 → 00 → 01 严格交替；
    /// 同一次按键只来一条事件，且**不改变** `0x0200` 任何字节、也不产生 GMC 事件。
    /// 原厂 ControlCenter 里没有 FnLock 代码（只有 OSD 服务里两张没用上的图），所以这套是实测出来的。
    /// </summary>
    private const byte FnLockEvid = 0x33;
    private const int FnLockStateOffset = 27;
    private const int FanFmaxOffset = 0x1E; // BUFF[0x1E] = FMAX（1 = 飓风，0 = 自动）

    /// <summary>
    /// `GMC_WMIEvent.EventDetail[1]` = 哪个 `_QBx` 触发的。
    /// 2026-10-19 真机对照：FN+2（背光）→ 0x00，FN+3（性能模式）→ 0x07，
    /// 与 DSDT 的 `_QB7`（`PERM+1` + `GWMI.PEMR=1`）对得上。
    /// ⚠️ 之前一直以为 EventDetail 不带可识别信息（PROTOCOL 10.3）—— 那是只看了
    ///    全零样本的结论，靠逐事件记录才发现这一位是有值的。
    /// </summary>
    private const byte DetailPerfKey = 0x07;

    /// <summary>
    /// `GMC_WMIEvent.EventDetail[1] == 0x06` = 摄像头 / 触控板 / 麦克风 / FnLock 共用的那一族事件。
    /// 族里只有 `[6]` 在 1/2 之间跳，**没有键 ID**（2026-11-25 实测 + 2026-11-30 真机复核）。
    /// </summary>
    private const byte CameraEvid = 0x06;

    // ---- 补读节奏（与早先实现的 OSD_RETRY_* 一致）----
    private static readonly TimeSpan RetryTail = TimeSpan.FromSeconds(1.6);
    private static readonly TimeSpan RetryStep = TimeSpan.FromSeconds(0.6);
    private const int RetryLockWaitMs = 3000;   // 阶梯本身 2s+，等太短补读会被饿死

    /// <summary>
    /// FN+3 的档位循环顺序 = **界面上从低到强的排列**（办公 → 游戏 → 狂暴）。
    ///
    /// ⚠️ **绝不能**按 APMD 数值递增取下一档：APMD 的数值方向恰好是反的
    ///    （beast=0 · game=1 · office=2），`(apmd+1)%3` 算出来的正是「倒着切」——
    ///    2026-10-23 用户报的就是它。循环方向只认这张表，不认数值。
    /// </summary>
    private static readonly string[] PerfOrder = ["office", "game", "beast"];

    /// <summary>OSD 文案表（与界面 MODES_LABEL 一致）。</summary>
    private static readonly Dictionary<string, string> ModeLabel = new()
    {
        ["office"] = "办公模式",
        ["game"] = "游戏模式",
        ["beast"] = "狂暴模式",
    };

    private static readonly Dictionary<int, string> BriSubtitle = new()
    {
        [0] = "关闭",
        [1] = "低亮",
        [2] = "高亮",
    };

    private readonly EcHal _ec;
    private readonly FanCurveEngine _fan;
    private readonly ModelStore _model;
    private readonly object _gate = new();
    private readonly object _recentLock = new();
    private readonly List<JsonObject> _recent = new();
    private readonly object _dedupeLock = new();

    private WmiEventWatcher? _gmc;
    private WmiEventWatcher? _cbwmi;

    // 差分基线：键 = backlight / perf / fan1 / fan2
    private readonly Dictionary<string, object?> _prev = new();
    private byte[] _prevRaw = [];          // 0x0200 整段原始缓冲区（找"未映射字段"的变化）
    private string? _gmcLastDetail;        // 最近一条 GMC 事件的 EventDetail（hex）
    /// <summary>
    /// "这一轮阶梯跑完后还要再来一轮"。用 int + Interlocked 而不是 bool：
    /// 置位在**抢不到 _gate** 的那条线程上、清零+判读在持锁线程上，两边不在同一个原子操作里，
    /// 单纯 bool 会出现"持锁线程刚读到 false、另一条线程正好写 true"⇒ 那次按键的变化没人消费，
    /// 要等下一次按 FN 才被差分出来（表现：偶尔按了没提示条）。
    /// </summary>
    private int _again;

    private volatile bool _perfPending;     // 本事件是 FN+3，还没处理

    /// <summary>
    /// 程序自己正在写的是哪一档（非 null = 拔电自动切档 / 进程联动 / 开机恢复 / 还档）。
    ///
    /// <para>
    /// 台阶式差分只能看见"EC 档位变了"，分不出是用户按了 FN 还是我们自己自动切的；
    /// 不挡的话，自动切完档后随便来一个 GMC 事件（哪怕只是按一下亮度键）就会把那次
    /// 自动档位当成"用户选择"写进 `presets.perf.last_mode` —— 下次开机就按办公 / 游戏档
    /// 恢复，GPU 功耗墙被压回默认值，用户必须再手动点一次狂暴模式。
    /// 所以自动写档前后由 AppState 通过 <see cref="BeginAutoPerfMode"/> /
    /// <see cref="EndAutoPerfMode"/> 标住：期间差分看到目标档只更新基线，不记 `last_mode`、
    /// 也不重复弹 OSD（调用方自己已经弹过）。
    /// </para>
    /// </summary>
    private string? _autoPerfKey;

    /// <summary>自动写档开始：告诉差分这一档不是用户按 FN 选的。</summary>
    internal void BeginAutoPerfMode(string key)
    {
        lock (_gate) _autoPerfKey = key;
    }

    /// <summary>
    /// 自动写档结束：成功时把差分基线同步成新档（下一拍不会把这次写入当成变化），
    /// 失败时只清除标记，基线不动（用户下一次按 FN 照常能被差分出来）。
    /// </summary>
    internal void EndAutoPerfMode(string key, bool applied)
    {
        lock (_gate)
        {
            if (_autoPerfKey == key) _autoPerfKey = null;
            if (applied && !string.IsNullOrEmpty(key)) _prev["perf"] = key;
        }
    }

    /// <summary>
    /// 一次 FN+3 会被 DSDT 抛成好几个事件（轮询里 Notify）。它们彼此只差几十到几百毫秒，
    /// 用这个窗口合并成"一次按键"：窗口内只有**第一个**事件置 <see cref="_perfPending"/>。
    /// </summary>
    /// <remarks>
    /// 为什么必须在**置位处**合并，而不是在消费处按时间戳去重（2026-12-09 修）：
    /// 消费是串行的 —— 第一个事件在 WMI 回调线程上跑完整轮（写档 ≈ 1.5 s + 阶梯 ≈ 0.9 s），
    /// 后面的事件先被 <see cref="_perfPending"/> 记下来，等阶梯跑完才轮到它们；
    /// 那时距"上一轮结束"早过了任何 800 ms 量级的去重门 ⇒ 同一次按键翻第二档。
    /// 表现就是"办公直接跳狂暴、中间的档看不到"。
    /// </remarks>
    private const int PerfKeyMergeMs = 1200;

    /// <summary>最近一次 FN+3 事件到达的时刻（合并窗口的基准）。</summary>
    private DateTime _lastPerfKeyAt = DateTime.MinValue;

    /// <summary>上一轮切档的**开始**时刻（见 <see cref="TryCyclePerfMode"/>）。</summary>
    private DateTime _lastPerfCycle = DateTime.MinValue;

    /// <summary>两轮切档之间的最小间隔。从"本轮开始"计时 —— 整轮耗时（写 + 读回 + 电源计划）不算额外等待。</summary>
    private const int PerfCycleDedupMs = 800;

    private string? _lastKey;
    private DateTime _lastAt = DateTime.MinValue;

    /// <summary>
    /// 事件帧按原厂语义解出来的几个字节（2026-11-30 反编译 ControlCenter v3.0.0.25 得到）：
    /// `[0]`=背光档位 / `[4]==1` HDMI / `[5]==0x9F` 适配器 / `[6]` 摄像头状态 /
    /// `[7]` 性能键 / `[8]` 打开控制中心。**只做诊断与"背光即时提示"**，
    /// 不拿它认键（认错了就写错 EC，见 <see cref="DetailPerfKey"/> 的说明）。
    /// </summary>
    private JsonObject? _lastFrame;

    /// <summary>
    /// 背光事件已经用帧里的档位直接弹过 OSD 时，在此时间点之前**忽略** EC 差分读到的背光变化。
    ///
    /// 为什么需要：EC 的 `backlight_level` 有时比事件慢一拍。先按帧弹了"高亮"，
    /// 差分随后读到旧值 → 又弹一条"低亮"，用户看到的是"按一下闪两下、最后那条还是错的"。
    /// </summary>
    private DateTime _briSuppressUntil = DateTime.MinValue;

    private long _retryUntilTicks;
    private int _retryBusy;

    private volatile bool _fanHwMax;
    private volatile bool _fanHwMaxKnown;
    private string? _hotkeyError;
    private string? _cbwmiError;

    public HotkeyService(EcHal ec, FanCurveEngine fan, ModelStore model, OsdWindow osd,
                         Func<bool> vendorUiRunning, Func<bool>? probing = null,
                         Func<IReadOnlyList<Guid>>? oemPlanGuids = null)
    {
        _ec = ec;
        _fan = fan;
        _model = model;
        Osd = osd;
        _vendorUiRunning = vendorUiRunning;
        _probing = probing ?? (static () => false);
        _oemPlanGuids = oemPlanGuids ?? (static () => []);
    }

    /// <summary>
    /// 原厂方案的 GUID 白名单（机型档案 `power.oem_plans`）：FN 换档时判「当前计划是不是原厂那条」
    /// 用，与界面按钮 / 后端自动切档同一个判据（<see cref="QControl.Core.Power.PowerPlanFollow"/>）。
    /// </summary>
    private readonly Func<IReadOnlyList<Guid>> _oemPlanGuids;

    /// <summary>
    /// 采集/观察是否正在进行（`AdoptStep &gt; 0 || Observing`）。
    ///
    /// <para>
    /// 采集的前提是"我们不要在写"：FN+3 会写 0x0300、FN+1 会写 UFA=100 —— 这两下要是
    /// 落在采样/扫速/加负载那几段里，帧就被自己的写入带偏了，而且用户在包里看不出来。
    /// 所以采集期间**只提示不动作**（2026-12-06）。
    /// </para>
    /// </summary>
    private readonly Func<bool> _probing;

    /// <summary>原厂界面进程（`ControlCenter.exe`）在不在跑 —— 它在的时候 FN+3 由它同步，我们不能抢。</summary>
    private readonly Func<bool> _vendorUiRunning;

    public OsdWindow Osd { get; }

    /// <summary>FN 事件总数（GMC）。`/api/osd.events` 用的就是它。</summary>
    public long Events => _gmc?.Count ?? 0;

    /// <summary>FN+1 飓风镜像：null = 还没收到过事件（与早先实现同语义）。</summary>
    public bool? FanHwMax => _fanHwMaxKnown ? _fanHwMax : null;

    // ---------------------------------------------------------------- 生命周期

    public void Start()
    {
        _gmc = new WmiEventWatcher(GmcClass);
        if (!_gmc.Start(OnGmcEvent))
        {
            _hotkeyError = _gmc.LastError;
            // ⚠️ 必须落到日志里（2026-12-10 审查）：这两个错误原文只进 `/api/osd` 的 JSON，
            //    而界面没有任何一处读它。订阅失败时用户按 FN 键毫无反应，既看不出是坏了、
            //    也无从判断坏在哪 —— 项目口径是"报障要根因"，静默失败不合格。
            Console.Error.WriteLine(Loc.T($"[hotkey] FN 事件订阅失败（{GmcClass}）：{_hotkeyError}")
                                    + Loc.T(" —— 快捷键不会触发，性能模式/背光/风扇的按键联动全部失效"));
        }

        _cbwmi = new WmiEventWatcher(CbwmiClass);
        if (!_cbwmi.Start(OnCbwmiEvent))
        {
            _cbwmiError = _cbwmi.LastError;
            Console.Error.WriteLine(Loc.T($"[hotkey] 摄像头键订阅失败（{CbwmiClass}）：{_cbwmiError}")
                                    + Loc.T(" —— 摄像头物理键不会有反应，其余 FN 组合键不受影响"));
        }

        // 基线在后台建：两次 EC 读约 0.9s，不能挡在启动路径上
        Task.Run(CaptureBaseline);
    }

    private void CaptureBaseline()
    {
        try
        {
            // ⚠️ 与事件路径共用一把锁：建基线时不能有差分在改 _prev
            lock (_gate)
            {
                var st = _ec.ReadStatus();
                if (ToInt(st["backlight_level"]) is { } bl) _prev["backlight"] = bl;
                if (ToInt(st["fan1_rpm"]) is { } f1) _prev["fan1"] = f1;
                if (ToInt(st["fan2_rpm"]) is { } f2) _prev["fan2"] = f2;

                var (key, _) = _ec.PerfModeKey(_ec.ReadPerfApmd());
                if (!string.IsNullOrEmpty(key)) _prev["perf"] = key;
            }

            // 摄像头键的基线单独建：读不到就保持"未就绪"，事件路径会现场补一次，
            // 绝不在基线为空时拿同族事件去动摄像头（见 TryCameraKey）。
            InitCameraLatch(log: true);
        }
        catch (Exception e)
        {
            _hotkeyError = "基线建立失败：" + e.Message;
        }
    }

    public void Dispose()
    {
        try { _gmc?.Dispose(); } catch { }
        try { _cbwmi?.Dispose(); } catch { }
        try { Osd.Dispose(); } catch { }
    }

    // ---------------------------------------------------------------- GMC：差分

    private void OnGmcEvent(byte[] detail)
    {
        _gmcLastDetail = string.Join(" ", detail.Take(32).Select(b => b.ToString("X2")));
        _lastFrame = DecodeFrame(detail);

        // 背光档位能在帧里直接读到（见 DecodeFrame），先记下来、进锁之后再弹：
        // 只认 1/2 —— `0` 既可能是"关闭"，也可能是别的事件的零填充，交给 EC 差分确认。
        // ⚠️ 还要排除性能键：帧索引一旦对不上，把 Fn+3 认成背光就会天天弹错卡（先保稳）。
        int? bri = detail.Length > 8 && detail[0] is 1 or 2
                   && (detail.Length <= 1 || detail[1] != DetailPerfKey)
                   && detail[4] == 0 && detail[5] == 0 && detail[6] == 0
                   && detail[7] == 0 && detail[8] == 0
            ? detail[0]
            : null;

        // FN+3：一次按键会连抛好几个事件，按到达时刻合并成一次（见 PerfKeyMergeMs）
        if (detail.Length > 1 && detail[1] == DetailPerfKey)
        {
            lock (_dedupeLock)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastPerfKeyAt).TotalMilliseconds >= PerfKeyMergeMs)
                    _perfPending = true;
                _lastPerfKeyAt = now;
            }
        }

        // 摄像头键：原厂逻辑在 `evid==0x06` 那一族事件里看第 7 个字节（0 基 index 6）。
        // ⚠️ 触控板/麦克风/FnLock 抛的是同一族事件、同一个字节也在 1/2 之间跳，
        //    事件里没有键 ID —— 唯一的判据是「EC 相机位变了」（基线建好后缓存的位），
        //    见 TryCameraKey；基线没建好时先补读，绝不拿同族事件盲猜。
        if (detail.Length > 6 && detail[1] == CameraEvid && detail[6] is 1 or 2)
            TryCameraKey(detail[6]);

        if (!Monitor.TryEnter(_gate))
        {
            // 上一轮阶梯还在跑（一次按键会抛好几个事件）：不排队、不阻塞，
            // 只记一笔"还要再来一轮"，让当前阶梯跑完再补。
            Volatile.Write(ref _again, 1);
            return;
        }

        var found = false;
        try
        {
            if (bri is { } level)
            {
                // 灯光总开关关闭（灯效码 0 锁定）期间不弹背光 OSD：按 Fn 亮度键灯依然是黑的，
                // 弹「低亮 / 高亮」与实际状态相反；总开关打开恢复后差分基线正常。
                if (BacklightMasterLocked())
                {
                    _briSuppressUntil = DateTime.UtcNow.AddSeconds(1.2);
                }
                else
                {
                    // 帧里就有答案就别等 EC：这是 OSD "跟手"的唯一来源（差分最慢要 1 秒多）
                    var same = _prev.TryGetValue("backlight", out var oldBri) && Equals(oldBri, level);
                    if (!same)
                    {
                        var sub = BriSubtitle.TryGetValue(level, out var s) ? s : $"档位 {level}";
                        ShowOsd("backlight", "键盘背光", sub, level > 0 ? "ok" : "off", level, 3);
                        _prev["backlight"] = level;             // 差分别再弹一次
                        _briSuppressUntil = DateTime.UtcNow.AddSeconds(1.2);
                        found = true;
                    }
                }
            }

            while (true)
            {
                if (_perfPending)
                {
                    _perfPending = false;
                    TryCyclePerfMode();      // 写完 APMD 之后，LadderOnce 就能读到新档位
                }
                // ⚠️ 用 |= 而不是 =：这一拍"帧里已弹过背光"不能被后面的阶梯结果抹掉，
                //    否则会白跑一次补读（虽然 1.2s 的抑制窗口挡住了重复提示条）。
                found |= LadderOnce();
                // 交换成 0 再判：读到 0 = 这一轮期间没人要求重跑 ⇒ 收工
                if (Interlocked.Exchange(ref _again, 0) == 0) break;
            }
        }
        finally
        {
            Monitor.Exit(_gate);
        }

        if (!found) ScheduleRetry();
    }

    /// <summary>
    /// FN+3（性能模式）→ **我们自己切档**。
    ///
    /// 为什么必须自己写：`_QB7` 只把 EC RAM 里的 `PERM` 加一，把 `PERM` 同步成
    /// `APMD`（唯一可读的那个）的是原厂 `ControlCenter.exe`。原厂不跑时，键按下去
    /// 没有任何可读变化 —— 这就是用户报的「FN+3 用不了」。
    ///
    /// 所以我们做原厂做的那一步：读当前 APMD → 翻成档位键 → 按**界面顺序**
    /// （office→game→beast→office，见 <see cref="PerfOrder"/>）算出下一档 → 走
    /// **和界面按钮完全相同**的写路径（arm 0x0300 → SetPerfMode）。写完 LadderOnce
    /// 立刻能读到新 APMD，OSD 与 `last_mode` 落盘都由既有的差分/回调完成，不另开一条路。
    ///
    /// ⚠️ 原厂界面在跑时**必须让位**（它自己会把 PERM 同步成 APMD），否则一次按键
    ///    两个人都写 = 连跳两档。
    /// ⚠️ EC 写入总闸关着 / 非管理员 → 如实弹一条失败提示，绝不假装切了。
    /// </summary>
    private void TryCyclePerfMode()
    {
        // 按键级的合并已经在 OnGmcEvent 里按到达时刻做过（见 PerfKeyMergeMs）——
        // 真正的新按键才会走到这里。这里的门只挡"两轮切档挨得太近"，防止一轮没走完又起一轮。
        // ⚠️ 时间戳在**进门时**就记下（不是 finally）：否则一轮跑了一秒多，去重门从结束时刻算，
        //    等于给"整轮耗时"白送一个窗口（2026-11-19 的连跳两档就是从这里来的）。
        lock (_dedupeLock)
        {
            if ((DateTime.UtcNow - _lastPerfCycle).TotalMilliseconds < PerfCycleDedupMs) return;
            _lastPerfCycle = DateTime.UtcNow;
        }

        CyclePerfModeCore();
    }

    private void CyclePerfModeCore()
    {
        if (_vendorUiRunning())
        {
            // 原厂界面负责同步，我们只等差分读到结果（读不到就是它也没在同步）
            return;
        }

        if (_probing())
        {
            // 采集期间不切档：那一下写进 EC 会把正在采的帧带偏（见 _probing 的说明）。
            ShowOsd("perf", "性能模式", "采集中，先不改档位", "warn");
            Console.WriteLine(Loc.T("[hotkey] 采集中，FN+3 切档已忽略"));
            return;
        }

        if (!_ec.WritesAllowed)
        {
            ShowOsd("perf", "性能模式", "EC 写入已关闭", "warn");
            return;
        }
        if (!_ec.IsAdmin())
        {
            ShowOsd("perf", "性能模式", "需要管理员权限", "warn");
            return;
        }

        try
        {
            var apmd = _ec.ReadPerfApmd();            // 0=beast 1=game 2=office
            // 先翻成键，再按键的顺序走 —— 直接用 APMD 数值递增会倒着切（见 PerfOrder）
            var curKey = _ec.PerfModeKey(apmd).Key;
            var nextKey = NextPerfKey(curKey);
            // SetPerfMode 吃的是界面索引 1/2/3（1=office 2=game 3=beast），不是 APMD
            var index = nextKey switch { "office" => 1, "game" => 2, _ => 3 };

            _ec.Arm((ushort)_ec.Spec.Sub("perf"));
            var r = _ec.SetPerfMode(index);
            if (r["ok"]?.GetValue<bool>() != true)
            {
                ShowOsd("perf", "性能模式", "切换失败：" + (r["error"]?.GetValue<string>() ?? "未知原因"), "warn");
                return;
            }

            // 与界面按钮同口径：EC 切成功之后才跟电源计划（失败就不动系统计划，
            // 免得出现"计划是新档、EC 还是旧档"）。已是该计划则不发 —— 每次
            // setactive 都会让 Windows 整套重放一遍方案。
            FollowPowerPlan(nextKey);

            // 成功路径原来一个字都不留（2026-12-09）：排障时只能靠 /api/osd 的内存记录，
            // 而它只留最近 30 条、重启就清空。切档是用户可见的动作，值得一行。
            Console.WriteLine($"[hotkey] FN+3：{curKey ?? "未知档位"} → {nextKey}"
                              + $"（APMD={ToInt(r["apmd"])?.ToString() ?? "?"}）");
        }
        catch (WriteDeniedException e)
        {
            ShowOsd("perf", "性能模式", "切换被拒绝：" + e.Message, "warn");
        }
        catch (Exception e)
        {
            ShowOsd("perf", "性能模式", "切换失败：" + e.Message, "warn");
        }
    }

    /// <summary>
    /// 下一档（环形）。认不出当前档位（APMD 不是有效值 / model.json 缺 perf.modes）
    /// 时从最弱的办公开始，不按数值瞎跳。
    /// </summary>
    private static string NextPerfKey(string? current)
    {
        var i = current is null ? PerfOrder.Length - 1 : Array.IndexOf(PerfOrder, current);
        if (i < 0) i = PerfOrder.Length - 1;      // 未知键 = 当作"在最后一档"，下一档从头发起
        return PerfOrder[(i + 1) % PerfOrder.Length];
    }

    /// <summary>
    /// 阶梯式差分：0 级读 0x0200（背光 / 转速）→ 1 级读 0x0300（APMD）。
    /// 返回 true = 本轮已经弹过提示（不用再补读）。
    /// </summary>
    private bool LadderOnce()
    {
        if (_prev.Count == 0) return false;      // 基线还没建好

        // ---- 0 级：0x0200 ----
        var rawDiff = new JsonObject();
        try
        {
            var st = _ec.ReadStatus();
            rawDiff = DiffRaw(st);
            var cur = new Dictionary<string, object?>();
            if (ToInt(st["backlight_level"]) is { } bl) cur["backlight"] = bl;
            if (ToInt(st["fan1_rpm"]) is { } f1) cur["fan1"] = f1;
            if (ToInt(st["fan2_rpm"]) is { } f2) cur["fan2"] = f2;
            if (cur.Count > 0 && Fire(cur, "event", rawDiff)) return true;
        }
        catch (Exception e)
        {
            _hotkeyError = "0x0200 补读失败：" + e.Message;
        }

        // ---- 1 级：0x0300 APMD ----
        try
        {
            var (key, _) = _ec.PerfModeKey(_ec.ReadPerfApmd());
            if (!string.IsNullOrEmpty(key))
            {
                var cur = new Dictionary<string, object?> { ["perf"] = key };
                if (Fire(cur, "event", rawDiff)) return true;
            }
        }
        catch (Exception e)
        {
            _hotkeyError = "APMD 补读失败：" + e.Message;
        }

        // 落空也要把 raw 差分记下来：FN+3 这类"改了 EC 但没改我们能读的那几个字段"
        // 的按键，唯一线索就在这里（PERM 不在 0x0300 读组里）。
        AddRecent("event", null, 0,
                  rawDiff.Count > 0
                      ? "两级全落空，但 0x0200 原始缓冲区有变化（见 raw）"
                      : "快路径两级全落空（0x0200/0x0300 都没变）→ 等现场补读",
                  rawDiff);
        return false;
    }

    /// <summary>
    /// 拿 cur 和基线比：合并基线（有变化没变化都要合并）→ 有变化就弹**第一条**。
    ///
    /// ⚠️ 无变化也必须合并基线：风扇转速一直在 ±几十转地飘，不吸收的话会慢慢累积，
    ///    某次按 FN 时突然越过阈值，平白弹一个「风扇」出来。
    /// ⚠️ 一次事件只弹一条（背光优先于性能模式）：逐条弹会连闪两次。
    /// </summary>
    /// <summary>灯光总开关锁定中（`presets.backlight.enabled=false`）：不弹背光 OSD。</summary>
    private bool BacklightMasterLocked()
        => _model.Get("backlight", "enabled") is JsonValue ev && ev.TryGetValue<bool>(out var on) && !on;

    private bool Fire(Dictionary<string, object?> cur, string source, JsonObject? rawDiff = null)
    {
        var changed = new Dictionary<string, (object? Old, object? New)>();
        var noise = 0;
        foreach (var (key, value) in cur)
        {
            if (value is null) continue;
            // 只有"真的变了"才算；风扇/温度这类天然在动的字段只记 noise 计数，
            // 不进 changed（进 recent 会把真正有用的记录挤掉）
            if (!_prev.TryGetValue(key, out var old) || Equals(old, value)) continue;
            if (key is "fan1" or "fan2" or "cpu_t") { noise++; continue; }
            changed[key] = (old, value);
        }

        // 合并基线（先合并再弹：弹窗失败也不该让基线停在旧值）
        foreach (var (key, value) in cur)
            if (value is not null) _prev[key] = value;

        if (changed.Count > 0 || (rawDiff?.Count ?? 0) > 0)
            AddRecent(source, changed, noise, null, rawDiff);

        // 帧里已经弹过背光（见 OnGmcEvent）：这一窗户里的背光变化一律不信 ——
        // EC 慢一拍读到的是旧值，弹出来就是"按一下闪两下、后一条还是错的"。
        if (changed.ContainsKey("backlight")
            && (DateTime.UtcNow < _briSuppressUntil || BacklightMasterLocked()))
            changed.Remove("backlight");

        if (changed.ContainsKey("backlight"))
        {
            var lv = changed["backlight"].New is int i ? i : 0;
            var sub = BriSubtitle.TryGetValue(lv, out var s) ? s : $"档位 {lv}";
            ShowOsd("backlight", "键盘背光", sub, lv > 0 ? "ok" : "off", lv, 3);
            return true;
        }

        if (changed.ContainsKey("perf"))
        {
            var key = changed["perf"].New as string ?? "";
            // 我们自己自动切的档（拔电切办公 / 进程联动 / 开机恢复 / 还档）不是用户选择：
            // 基线已在上面合并，不再写 last_mode（否则下次开机会按自动档恢复，GPU 功耗被限）。
            if (_autoPerfKey is { } autoKey && autoKey == key) return true;
            var label = ModeLabel.TryGetValue(key, out var s) ? s : key;
            ShowOsd("perf", "性能模式", label, null, PerfLevel(key), 3);
            RememberPerfMode(key);
            return true;
        }

        return false;
    }

    /// <summary>
    /// 用户在原厂/固件侧按 FN 换了档位，也是一次"用户选择"：记进 `presets.perf.last_mode`。
    ///
    /// <para>
    /// 2026-12-07 起：开机**固定**按这个键重放一次档位（`AppState.RestoreLastModeOnBoot`），
    /// 没有开关 —— EC 的 APMD 不跨重启保持，而固件按档位限 GPU 的 TGP，不补这一下
    /// 开机显卡只有 100 W（G16 Pro：默认 100 W / 狂暴 145 W）。
    /// 它与「开机一个字节都不写」的关系：**没有 `last_mode` 的机器仍然零写入**
    /// （用户从没选过档就不猜），有值才回放他自己选过的那一档。
    /// </para>
    /// <para>
    /// 因此这个键只由**用户动作**更新（界面 / `/api/ec/perf` / 这里的 FN 差分），
    /// 自动切档（拔电切办公 / 进程联动）一律不写它 —— 否则下次开机就恢复成一个
    /// 用户没选过的档。也别再加"每次开机固定某个档"的配置，那等于替他做决定。
    /// </para>
    /// </summary>
    private void RememberPerfMode(string key)
    {
        try
        {
            _fan.ObservePerfMode(key);
            _model.Set(["perf", "last_mode"], JsonValue.Create(key));
        }
        catch (Exception e)
        {
            _hotkeyError = "记录性能模式失败：" + e.Message;
        }
    }

    // ---------------------------------------------------------------- 补读

    /// <summary>
    /// 阶梯落空后隔一会儿现场再看两眼（+0.6s / +1.2s）。
    ///
    /// 单飞 + 续期：新事件只把截止时间往后推，线程只有一个；新事件不该因为
    /// "上一轮补读还没退"而丢掉自己的机会。
    /// </summary>
    private void ScheduleRetry()
    {
        var until = DateTime.UtcNow.Add(RetryTail).Ticks;
        while (true)
        {
            var current = Interlocked.Read(ref _retryUntilTicks);
            if (until <= current) break;
            if (Interlocked.CompareExchange(ref _retryUntilTicks, until, current) == current) break;
        }

        if (Interlocked.CompareExchange(ref _retryBusy, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    await Task.Delay(RetryStep).ConfigureAwait(false);
                    if (DateTime.UtcNow.Ticks >= Interlocked.Read(ref _retryUntilTicks)) break;
                    if (!Osd.Enabled) return;      // OSD 关着就不必补读了

                    if (!Monitor.TryEnter(_gate, RetryLockWaitMs)) continue;
                    bool found;
                    try { found = LadderOnce(); }
                    finally { Monitor.Exit(_gate); }
                    if (found) return;
                }
            }
            finally
            {
                Interlocked.Exchange(ref _retryBusy, 0);
            }
        });
    }

    // ---------------------------------------------------------------- 摄像头

    private int _cameraBusy;
    private DateTime _cameraAt = DateTime.MinValue;

    /// <summary>
    /// 上一拍的 EC 相机位（`0x0202` Dat5）。**只由我们自己更新** —— 这就是原厂
    /// `CameraStatus` 的镜像：他们也在窗口加载时读一次、之后自己记，而不是每次现场读。
    ///
    /// 为什么要缓存：现场读永远是"事件之后"的值（和 `[6]` 一模一样），拿它跟事件比
    /// 永远相等 ⇒ 判据永不成立（2026-11-30 真机：8 次按键一次都没触发）。
    /// 真正能用的信号是"这一位**变了**" —— 它只随摄像头键翻，触控板/麦克风/FnLock 不动它。
    ///
    /// ⚠️ 取值：-1 = 基线还没建（事件来了要现场补读），0 = 这台没有摄像头能力（永远放过），
    /// 1/2 = 当前档。跨线程读写一律走 Volatile/Interlocked。
    /// </summary>
    private int _cameraLatch = -1;

    /// <summary>相机位基线是否已建立（0/1）。基线没建好时绝不拿同族事件猜摄像头键。</summary>
    private int _cameraReady;

    /// <summary>这次按键从"进回调"到"提示条弹出"用了多久（诊断用，见 [camera] 日志）。</summary>
    private long _cameraT0;

    /// <summary>
    /// 读一次 EC 相机位建立基线。读到 0 也算"建立完成，但没这个能力"；
    /// 读不到（异常 / 字段缺失）就保持未就绪，让下一次事件再试。
    /// </summary>
    private bool InitCameraLatch(bool log)
    {
        try
        {
            var hw = _ec.ReadHardwareStatus();
            if (hw["camera"] is not JsonValue v || !v.TryGetValue<uint>(out var c) || c > 0xFF)
                return false;
            Interlocked.Exchange(ref _cameraLatch, (int)c);   // 0 = 无能力，后续直接放过
            Volatile.Write(ref _cameraReady, 1);
            return true;
        }
        catch (Exception e)
        {
            if (log) Console.WriteLine(Loc.T("[camera] 建相机位基线失败（不影响其它功能）：") + e.Message);
            return false;
        }
    }

    /// <summary>
    /// 摄像头键 → 禁用/启用摄像头设备。
    ///
    /// <para>
    /// 判据的来源是原厂（反编译 ControlCenter v3.0.0.25）：它在窗口加载时读一次
    /// `0x0202` 的相机位，之后**自己记着**，事件里拿 `[6]` 跟这个**缓存值**比。
    /// 照抄成"每次现场读"就不成立了 —— 现场读到的永远是事件之后的值，
    /// 跟 `[6]` 一模一样，判据永不成立（2026-11-30 真机 8 次按键全部落在这一支）。
    /// </para>
    ///
    /// <para>
    /// 所以这里改成看**这一位有没有变**：`Dat5` 只随摄像头键翻，触控板/麦克风/FnLock
    /// 那一族事件不动它。变了就是摄像头键，目标状态 = 1 开 / 2 关。
    /// 每次仍打 `[camera]` 日志（b6 / 位的变化 / 设备在位），真机上分不清时靠它定位。
    /// </para>
    /// </summary>
    private void TryCameraKey(byte b6)
    {
        // 基线在后台建，监听器却已经开了 —— 开机头一拍可能先来事件。这时现场补读一次：
        // 一次 EC 往返只落在这一段冷路径上，换来"绝不在没有基线时拿触控板事件动摄像头"。
        if (Volatile.Read(ref _cameraReady) == 0) InitCameraLatch(log: false);
        if (Volatile.Read(ref _cameraReady) == 0) return;   // 连基线都读不到，宁可不弹

        var latch = Volatile.Read(ref _cameraLatch);
        if (latch <= 0) return;                            // 0 = 这台没有摄像头能力（旧版也有这道门）

        // 快速否决，**不读 EC**：事件里的 `[6]` 在触发那一刻就等于 EC 的相机位，
        // 与缓存相同 ⇒ 这一位没翻过 ⇒ 不是摄像头键（触控板/麦克风/FnLock 全走这条）。
        // 为什么要省这一下：EC 通道有节流、还要排在采样后面，一次读就能把提示条拖慢 0.5~1 秒。
        if (b6 == latch) return;

        // 一次按键抛 3~4 个事件，只处理第一个（缓存一更新，后面的自然走上面的快速否决）
        lock (_dedupeLock)
        {
            if ((DateTime.UtcNow - _cameraAt).TotalMilliseconds < 600) return;
            _cameraAt = DateTime.UtcNow;
        }
        if (Interlocked.CompareExchange(ref _cameraBusy, 1, 0) != 0) return;
        _cameraT0 = Environment.TickCount64;

        _ = Task.Run(() =>
        {
            try { CameraKeyCore(b6); }
            catch (Exception e) { Console.WriteLine(Loc.T("[camera] 处理失败：") + e.Message); }
            finally { Interlocked.Exchange(ref _cameraBusy, 0); }
        });
    }

    private void CameraKeyCore(byte b6)
    {
        // 关键路径上**不读 EC**：`[6]` 在触发那一刻就等于 EC 的相机位（实测 8/8 次一致），
        // 拿它直接当目标状态（1=开、2=关），设备操作走完再回头核对一次。
        // 之前是先读 0x0202 → 再动设备，那一次往返就要 150~300ms（EC 有节流、还排在采样后面）。
        var target = b6 == 1;
        Interlocked.Exchange(ref _cameraLatch, b6);   // 先记下来：同一次按键的后续事件立刻走快速否决

        var r = CameraSwitch.Set(target);
        var ok = r["ok"]?.GetValue<bool>() == true;
        Console.WriteLine($"[camera] {(target ? "启用" : "禁用")}：ok={ok} changed={r["changed"]} "
                          + Loc.T($"耗时={Environment.TickCount64 - _cameraT0}ms ")
                          + (r["error"]?.GetValue<string>() ?? ""));
        ShowOsd("camera", "摄像头", ok ? (target ? "已开启" : "已关闭")
                                       : "操作失败：" + (r["error"]?.GetValue<string>() ?? "未知原因"),
                ok ? (target ? "ok" : "off") : "warn");

        // 后台核对：`[6]` 与 EC 位万一不一致（这版固件没见，但别的机型未可知），
        // 以 EC 为准修正缓存并留一行日志 —— 不能把错当成"判据不成立"吞掉。
        _ = Task.Run(() =>
        {
            try
            {
                var hw = _ec.ReadHardwareStatus();
                if (hw["camera"] is JsonValue v && v.TryGetValue<uint>(out var c) && c <= 0xFF
                    && (int)c != b6)
                {
                    Console.WriteLine(Loc.T($"[camera] 注意：事件 [6]={b6} 与 EC 相机位={c} 不一致，以 EC 为准"));
                    Interlocked.Exchange(ref _cameraLatch, (int)c);   // 0 = 后续一律放过
                }
            }
            catch { /* 核对失败不影响本次操作 */ }
        });
    }

    // ---------------------------------------------------------------- CBWMI：FN+1

    /// <summary>
    /// FN+1 飓风模式。固件自己已经在切风扇了（飓风优先级高于 UFA 钉值），
    /// 所以这里**不写 EC**，只做四件事：镜像 FMAX、曲线让位、弹 OSD、记诊断。
    ///
    /// ⚠️ 不走 1.5s 去重：那是为「按一次 FN 抛好几个 GMC 事件」准备的。
    ///    CBWMI 一次按键一个事件（FMAX 严格交替），去重反而会吞掉快速连按的中间态。
    /// </summary>
    private void OnCbwmiEvent(byte[] detail)
    {
        // 诊断：每个 CBWMI 事件都留前 32 字节（含无线/触控板那些我们不认识的）
        _lastDetail = string.Join(" ", detail.Take(32).Select(b => b.ToString("X2")));

        // Fn 锁（Fn+Esc）：独立的一类事件，见 FnLockEvid 的说明
        if (detail.Length > FnLockStateOffset && detail[0] == FnLockEvid)
        {
            var lockedOn = detail[FnLockStateOffset] != 0;
            var prevLock = _fnLock;
            _fnLock = lockedOn ? 1 : 0;
            AddRecent("cbwmi", new Dictionary<string, (object?, object?)>
            {
                ["fn_lock"] = (prevLock < 0 ? null : prevLock == 1, lockedOn),
            }, 0, "Fn+Esc → " + (lockedOn ? "F1~F12 优先" : "多媒体键优先"));

            // 每次按键都带当前状态，所以不用先建基线：第一次按就能弹（重复事件由 1.5s 去重挡住）
            ShowOsd(lockedOn ? "fnlock" : "fnlock_off", "Fn 键锁",
                    lockedOn ? "已锁定（F1~F12 优先）" : "已解锁（多媒体键优先）",
                    lockedOn ? "ok" : "off");
            return;
        }

        if (detail.Length <= FanFmaxOffset || detail[0] != FanEvid) return;
        _fanEvents++;

        var max = detail[FanFmaxOffset] != 0;
        // 镜像先记、再判采集窗口：FN+1 改的是固件自己的 FMAX 状态，采集期间我们
        // 只是"不跟着写 UFA"，并不是"没收到这次按键"。若在这里早退，采样线程会在
        // 采集结束后拿旧镜像重放 ApplyHwMax —— 用户已经按回自动，风扇却被钉到满转。
        var prev = FanHwMax;
        _fanHwMax = max;
        _fanHwMaxKnown = true;

        // 采集期间不接管风扇：ApplyHwMax 会写 UFA=100（曲线没在跑时也一样，见它的说明），
        // 那一下会把扫速/加负载的转速样本带偏。只记状态，不动硬件。
        if (_probing())
        {
            ShowOsd("fan", "风扇", "采集中，先不动风扇", "warn");
            Console.WriteLine(Loc.T("[hotkey] 采集中，FN+1 已忽略（不写 UFA）"));
            return;
        }

        // 立刻执行飓风：把转速钉到满转（退出时恢复）。幂等，见 FanCurveEngine.ApplyHwMax。
        // ⚠️ 不再只翻 `YieldHw` 标志位 —— 曲线没在跑（手动 / 已自停）时那样等于没反应，
        //    而且 2026-10-20 实测固件 max 经常被 UFA 压掉，不能赌它。
        try { _fan.ApplyHwMax(max); } catch { }

        AddRecent("cbwmi", new Dictionary<string, (object?, object?)>
        {
            ["fan_hw_max"] = (prev, max),
        }, 0, "FN+1 → " + (max ? "最大（飓风）" : "自动"));

        if (prev != max)
            Osd.Show("fan", "风扇", max ? "最大（飓风）" : "自动", max ? "warn" : "off");
    }

    // ---------------------------------------------------------------- OSD

    /// <summary>
    /// 弹一条 OSD。同一内容 1.5 秒内不重复（按一次 FN 会抛好几个 GMC 事件）。
    /// 返回 false = 没弹（osd 关着 / 窗口起不来 / 被去重）。
    /// </summary>
    public bool ShowOsd(string kind, string title, string subtitle,
                        string? tone = null, int? level = null, int? steps = null)
    {
        if (!Osd.Enabled) return false;

        var key = $"{title}\u0001{subtitle}";
        lock (_dedupeLock)
        {
            var now = DateTime.UtcNow;
            if (key == _lastKey && (now - _lastAt).TotalSeconds < 1.5) return false;
            _lastKey = key;
            _lastAt = now;
        }
        return Osd.Show(kind, title, subtitle, tone, level, steps);
    }

    /// <summary>档位键 → OSD 档位号（1=办公 / 2=游戏 / 3=狂暴），决定图标与身份色。认不出返回 0（退回通用闪电）。</summary>
    internal static int PerfLevel(string? key) => key switch
    {
        "office" => 1,
        "game" => 2,
        "beast" => 3,
        _ => 0,
    };

    // ---------------------------------------------------------------- 诊断

    private void AddRecent(string source, Dictionary<string, (object? Old, object? New)>? changed,
                           int noise, string? note, JsonObject? raw = null)
    {
        var obj = new JsonObject
        {
            ["ts"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
            ["src"] = source,
        };
        if (changed is { Count: > 0 })
        {
            var c = new JsonObject();
            foreach (var (key, (oldV, newV)) in changed)
                c[key] = new JsonArray(ToNode(oldV), ToNode(newV));
            obj["changed"] = c;
        }
        if (noise > 0) obj["noise"] = noise;
        // 事件自带的那几个字节：FN+2 和 FN+3 如果不同，就能直接认键
        if (source == "event" && _gmcLastDetail is not null) obj["detail"] = _gmcLastDetail;
        if (source == "event" && _lastFrame is not null) obj["frame"] = _lastFrame.DeepClone();
        if (raw is { Count: > 0 }) obj["raw"] = raw.DeepClone();
        if (note is not null) obj["note"] = note;

        lock (_recentLock)
        {
            _recent.Add(obj);
            if (_recent.Count > 30) _recent.RemoveRange(0, _recent.Count - 30);
        }
    }

    /// <summary>最近几次 FN 事件的明细（只留最近 14 条，更早的直接丢）。</summary>
    public JsonArray Recent(int take = 14)
    {
        var arr = new JsonArray();
        lock (_recentLock)
        {
            foreach (var item in _recent.Skip(Math.Max(0, _recent.Count - take)))
                arr.Add(item.DeepClone());
        }
        return arr;
    }

    /// <summary>
    /// 把事件帧按原厂语义解出几个字节，**只做诊断**。
    ///
    /// 为什么只做诊断：原厂的判据是"`[7]!=0` 就是性能键"，但本机一直是靠
    /// `EventDetail[1]==0x07` 认的 —— 两套索引对不上时，信错了就是**按一下别的键把性能档切了**。
    /// 所以这里只把字节摆出来（`/api/osd` 的 `last_frame` + `recent[].frame`），
    /// 等用户按一遍真实的 Fn 键、把帧对上之后再决定要不要拿它驱动行为。
    /// </summary>
    private static JsonObject? DecodeFrame(byte[] d)
    {
        if (d.Length < 9) return null;
        return new JsonObject
        {
            ["b0"] = d[0],   // 背光档位（0/1/2）
            ["b4"] = d[4],   // ==1 → HDMI 插入
            ["b5"] = d[5],   // ==0x9F(159) → 适配器插入
            ["b6"] = d[6],   // 1=摄像头开 / 2=关
            ["b7"] = d[7],   // !=0 → 性能模式键
            ["b8"] = d[8],   // !=0 → 打开控制中心键
        };
    }

    // ---------------------------------------------------------------- 状态

    /// <summary>`/api/osd.hotkey`：GMC 监听器状态。</summary>
    public JsonObject HotkeyState() => new()
    {
        ["available"] = _gmc?.Available ?? false,
        ["running"] = _gmc?.Running ?? false,
        ["count"] = _gmc?.Count ?? 0,
        ["last"] = _gmc?.LastAt,
        ["last_detail"] = _gmcLastDetail,
        ["last_frame"] = _lastFrame?.DeepClone(),
        ["error"] = _gmc?.LastError ?? _hotkeyError,
    };

    /// <summary>`/api/osd.cbwmi`：WMI2（FN+1）监听器状态。</summary>
    public JsonObject CbwmiState() => new()
    {
        ["available"] = _cbwmi?.Available ?? false,
        ["running"] = _cbwmi?.Running ?? false,
        ["count"] = _cbwmi?.Count ?? 0,
        ["fan_events"] = _fanEvents,
        // Fn 锁：null = 还没收到过 Fn+Esc
        ["fn_lock"] = _fnLock < 0 ? null : _fnLock == 1,
        ["last"] = _cbwmi?.LastAt,
        ["last_detail"] = _lastDetail,
        ["error"] = _cbwmi?.LastError ?? _cbwmiError,
    };

    private long _fanEvents;
    private string? _lastDetail;

    /// <summary>Fn 锁状态：-1 = 还没收到过事件；0 = 多媒体键优先；1 = F1~F12 优先。</summary>
    private int _fnLock = -1;

    // ---------------------------------------------------------------- 原始缓冲区差分

    /// <summary>
    /// 把 0x0200 的**整段原始缓冲区**和上一次比，列出变化的偏移。
    ///
    /// 为什么需要这个：`ReadStatus()` 只映射了 cpu_temp / gpu_temp / fan1 / fan2 /
    /// backlight 五个字段，**其余字节没人看**。FN+3 改的 PERM 就藏在 EC RAM 里，
    /// 0x0300 读组只暴露 APMD —— 所以"两级全落空"不等于"什么都没发生"。
    /// 先把变化摆出来，才能判断有没有可用的按键识别信号。
    ///
    /// 首次调用只建立基线（返回空）；只记前 12 个偏移，避免连按刷屏。
    /// </summary>
    private JsonObject DiffRaw(JsonNode? status)
    {
        var diff = new JsonObject();
        if (status?["raw"] is not JsonValue v || !v.TryGetValue<string>(out var hex))
            return diff;

        var now = hex.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                     .Select(x => Convert.ToByte(x, 16)).ToArray();
        if (_prevRaw.Length == now.Length && now.Length > 0)
        {
            for (var i = 0; i < now.Length && diff.Count < 12; i++)
            {
                if (_prevRaw[i] == now[i]) continue;
                // 已映射的字段（温度/转速/背光）每秒都在小幅度变，排掉才不会把
                // 真正要找的"未映射字节"淹掉
                if (IsMappedOffset(i)) continue;
                diff[$"0x{i:X2}"] = new JsonArray($"0x{_prevRaw[i]:X2}", $"0x{now[i]:X2}");
            }
        }
        _prevRaw = now;
        return diff;
    }

    /// <summary>
    /// 切档后把 Windows 电源计划切到该档位配置的那一个（找不到/已是它则什么都不做）。
    ///
    /// 2026-12-13 起**有条件**：当前用的计划不在原厂那套（办公 / 游戏 / 高性能）里就保留不动 ——
    /// 用户按 FN 换了档，不该把手里的「平衡」「节能」或自建方案一起换掉。
    /// 判据与界面按钮 / 后端自动切档是同一个函数（<see cref="QControl.Core.Power.PowerPlanFollow"/>）。
    /// </summary>
    private void FollowPowerPlan(string key)
    {
        static string? S(JsonNode? n)
            => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

        try
        {
            var want = S(_model.Get("perf", "modes", key, "plan"))?.Trim();
            if (string.IsNullOrEmpty(want)) return;

            var pd = PowerPlans.List();
            var active = S(pd["active"]);
            if (pd["plans"] is not JsonArray plans) return;

            // ⚠️ 与自动切档 / 界面按钮**同一条口径**：同名多条时由 PickByName 给确定性答案。
            //    这里以前是"遇到第一个同名就 break"，而本机「高性能」就有两条 ——
            //    同一个档位会因为触发路径不同（按 FN / 点界面 / 拔电自动切）落到不同计划，
            //    排障时对不上时间线（2026-11-26 审查）。
            var candidates = plans.OfType<JsonObject>()
                .Select(p => new QControl.Core.Power.PlanRow(S(p["guid"]), S(p["name"]), S(p["source"])))
                .ToList();

            var modeNames = QControl.Core.Power.PowerPlanFollow.ModePlanNames(
                _model.Get("perf", "modes")?.DeepClone());
            if (!QControl.Core.Power.PowerPlanFollow.ShouldFollow(
                    candidates, active, modeNames, _oemPlanGuids()))
                return;

            var guid = PowerPlans.PickByName(candidates.Select(c => (c.Guid, c.Name)), want, active, out _);
            if (string.IsNullOrEmpty(guid)) return;
            if (string.Equals(guid, active, StringComparison.OrdinalIgnoreCase)) return;

            PowerPlans.SetActive(guid);
        }
        catch
        {
            // 电源计划跟不动不影响 EC 已切过去的档位，静默即可
        }
    }

    /// <summary>这个偏移是不是已被 layout 映射（那些字段本来就在差分里管）。</summary>
    private bool IsMappedOffset(int offset)
    {
        foreach (var (_, (start, length)) in _ec.Spec.Layout)
            if (offset >= start && offset < start + Math.Max(1, length)) return true;
        return false;
    }

    // ---------------------------------------------------------------- 小工具

    private static JsonNode? ToNode(object? value) => value switch
    {
        null => null,
        int i => JsonValue.Create(i),
        long l => JsonValue.Create(l),
        bool b => JsonValue.Create(b),
        string s => JsonValue.Create(s),
        uint u => JsonValue.Create(u),
        _ => JsonValue.Create(value.ToString()),
    };

    /// <summary>
    /// EC 读数是 `uint`，也可能是 `int/double/string`（不同来源）。逐个类型试，
    /// **不要**只试 double —— `JsonValue.TryGetValue<double>()` 不跨数值类型转换。
    /// </summary>
    private static int? ToInt(JsonNode? node)
    {
        if (node is not JsonValue v) return null;
        if (v.TryGetValue<int>(out var i)) return i;
        if (v.TryGetValue<uint>(out var u)) return (int)u;
        if (v.TryGetValue<long>(out var l)) return (int)l;
        if (v.TryGetValue<double>(out var d)) return (int)Math.Round(d);
        if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var parsed)) return parsed;
        return null;
    }
}
