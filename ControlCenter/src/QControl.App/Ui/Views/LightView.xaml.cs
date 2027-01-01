using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using QControl.App.Http.Contract;
using QControl.App.Ui.Controls;
using QControl.Core.Devices;
using QControl.Core.Lights;
using ShapePath = System.Windows.Shapes.Path;

namespace QControl.App.Ui.Views;

/// <summary>
/// 背光页：分区 tab + 键盘示意图 / 灯光开关 / 灯效 / 色盘 / 亮度。
///
/// **分区数不是固定的三区**：以 `caps.kb_zones`（来自机型档案）+ `presets.backlight.zones`
/// 为准，1/2/3/4… 都要能画。三区是本机 NL5 的标定结果，别的数量按色彩数均分示意。
///
/// 数据来源分两半，别混：
///   · **颜色与灯效** EC 读不回来（写进去就没人记得），所以真源是 `presets.backlight`
///     —— 首次进页从 <see cref="LocalApi.SavedBacklight"/> 取一次，之后以界面内存为准；
///   · **亮度档位**是真状态，走每秒快照的 `ec.backlight_level`。
///
/// 别"简化"的几条：
///   · 档位下发有 <see cref="SettleMs"/> 的待确认窗口：快照有 1.5~2.8s 采样延迟，
///     点完「50%」立刻点颜色，请求里的 level 会被旧快照回写 —— 背光被以 100% 重新点亮；
///   · **三区必须一起下发**（后端拿 zones 重建 presets，只发一区会把另两区丢掉）；
///   · 色盘拖动中只改本地预览，**松手才写 EC**（一次下发是 3 条命令，靠 EC 层的写批
///     连发压到 ~140ms，见 `EcHal.SetBacklightZones`；拖一格写一次会把这个预算吃光）；
///   · **分区联动**（原厂"神光同步"）是状态不是按钮：开着时调任一区全体一起变，
///     真源 `presets.backlight.sync`，开关在 tab 行右侧（见 <see cref="RenderSync"/>）；
///   · **按模式**：办公/游戏/狂暴加原厂第四套「自定义」各有档案（`perf.modes[档].light`），
///     切系统模式由后端重放该档配色 —— 常驻行为，不再有"按模式记忆"开关（它与「自定义」作用冲突）。
///     那四颗 chip 是"编辑哪一档"，**点前三颗 chip 不写 EC**，真调色才写；
///     没接管时 chip 会自动跟着系统档走（用户手动点别的档只是临时查看，下次切档自动回到当前档）；
///     点第四颗「自定义」= 接管，重放的是**自定义档案本身**。原厂点 Custom 就是加载 Custom 存档
///     （出厂默认白/常亮/50%），绝不拿当前灯色覆盖它 —— 别再把当前配色播种进 custom（见 <see cref="ModeChip_Click"/>）；
///   · 写失败一律回到真值（开关拨回去、档位重读），绝不停在用户点出来的样子。
/// </summary>
public partial class LightView : UserControl
{
    /// <summary>灯效码 → 名字。码来自原厂抓包（DT3D 高半字节），不要列 0~15。</summary>
    private static (long Code, string Name, Geometry Icon)[] AllEffects =>
    [
        (1, Loc.T("常亮"), Icons.EffSteady),
        (3, Loc.T("呼吸"), Icons.EffBreath),
        (6, Loc.T("多彩循环"), Icons.EffCycle),
        (7, Loc.T("流光溢彩"), Icons.EffWave),
    ];

    /// <summary>
    /// 这台机器允许的灯效（机型档案 `ec.kb_effects`，缺省 = 上面四种）。
    ///
    /// 有的 SKU 原厂就没有「流光溢彩」（雷神 ZERO NLZE 只有常亮 / 呼吸 / 多彩循环），
    /// 摆一颗点了没反应的按钮比不摆更糟 —— 所以清单跟着机型走，构造时定一次。
    /// </summary>
    private readonly (long Code, string Name, Geometry Icon)[] _effects;

    /// <summary>亮度档位 → 卡头/提示文案（与后端 server.BRI_SUBTITLE 一致）。</summary>
    private static string[] LevelNames => [Loc.T("关闭"), Loc.T("低亮"), Loc.T("高亮")];

    /// <summary>
    /// 自动熄灭的特殊码：只锁屏/睡眠熄，闲置不熄（<see cref="AutoOffChoices"/> 用一个下拉表达，
    /// 因为「闲置 X 分钟」与「锁屏就熄」对用户是**互斥的选择**而不是叠加）。
    /// </summary>
    private const int LockCode = -1;

    private static (int Code, string Label)[] AutoOffChoices =>
    [
        (0, Loc.T("不自动熄灭")),
        (1, Loc.T("闲置 1 分钟")),
        (3, Loc.T("闲置 3 分钟")),
        (5, Loc.T("闲置 5 分钟")),
        (10, Loc.T("闲置 10 分钟")),
        (LockCode, Loc.T("锁屏 / 睡眠时")),
    ];

    /// <summary>下发的档位在这段时间内不被旧快照覆盖（5000ms）。</summary>
    private const int SettleMs = 5000;

    private readonly LocalApi _api;
    private LocalApi.LightingSnapshot _lighting;

    /// <summary>最近一份快照 —— 刷新时用它重推档位，不必等下一次 tick。</summary>
    private StatusDto? _status;

    private readonly List<CardButton> _tabs = [];
    private readonly Dictionary<long, CardButton> _effButtons = [];
    private readonly List<(CardButton Button, int[] Rgb)> _pures = [];

    private int[][] _zones = [];
    private int _active;
    private long _effect = 1;
    private int _level = 2;
    private int _lastLevel = 2;          // 关灯前记住的档位，重新打开时恢复
    private bool _suppress;              // 渲染回写控件时不要触发写入
    private bool _busy;
    private bool _acceptNextKeyboardEdit;
    private BacklightEdit? _nextKeyboardEdit;
    private bool _autoOffSyncing;        // 下拉回写时不要触发写入（与 _suppress 分开：它只管 EC 那一组）
    private bool _autoOffBusy;

    /// <summary>
    /// 分区联动（原厂的「神光同步」）：开启后调任意一个区的颜色，其余分区跟着变。
    /// 真源是 `presets.backlight.sync`，缺省 false（= 各区独立，老行为）。
    /// </summary>
    private bool _sync;
    private bool _syncBusy;

    /// <summary>
    /// 神光同步（全同步总开关，`presets.backlight.sync_all`）：开启后调任意一路颜色，
    /// 键盘分区、Logo 灯与尾灯全部同色。与分区联动 / 灯珠联动并存，开启时覆盖它们。
    /// </summary>
    private bool _syncAll;

    /// <summary>灯光总开关（`presets.backlight.enabled`，缺键视为开；关闭时写灯效码 0 锁定）。</summary>
    private bool _power = true;

    /// <summary>
    /// 灯珠联动（Logo / 尾灯同色，`presets.backlight.sync_lights`）—— **和键盘的分区联动分开**。
    /// 键盘有流光溢彩、灯珠没有，一个开关管两边迟早出现"键盘转彩、灯珠被写成单色"的怪状态。
    /// 缺省 false（各自独立）。
    /// </summary>
    private bool _syncLights;

    /// <summary>
    /// 键盘之外的独立灯珠颜色（Logo / 尾灯）。**只有机型档案声明了才有条目**；
    /// 和键盘分区表完全分开，避免再次出现"探针把 7/8 当分区、页面冒出五个 tab"。
    /// </summary>
    private readonly Dictionary<string, int[]> _extraColors = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Button> _extraButtons = new(StringComparer.Ordinal);

    /// <summary>
    /// 每颗独立灯珠**自己**的灯效（`presets.backlight.logo_effect / tail_effect`）。
    /// 没记过 = 跟键盘那一档（老配置行为不变）。
    ///
    /// 为什么要分开记：`0x0100` 每条命令自带 `dt3d`（灯效&lt;&lt;4|亮度），EC 本来就按地址记灯效。
    /// 共用键盘一份的后果就是"改 Logo 的灯效，尾灯跟着一起变"（2026-12-04 报的 bug）。
    /// </summary>
    private readonly Dictionary<string, long> _extraEffects = new(StringComparer.Ordinal);

    /// <summary>
    /// 每颗独立灯珠**自己**的亮度档（`presets.backlight.logo_level / tail_level`）。
    /// 没记过 = 跟键盘那一档（老配置行为不变）。`0x0100` 每条命令自带 `dt3d`，EC 按地址记档位。
    /// </summary>
    private readonly Dictionary<string, int> _extraLevels = new(StringComparer.Ordinal);

    /// <summary>亮度滑块指向某一路的档位：键盘（null）用键盘档，灯珠用它自己的档（没设过跟键盘）。</summary>
    private int LevelFor(string? extra) => extra is { } name && _extraLevels.TryGetValue(name, out var lv)
        ? Math.Clamp(lv, 0, 2)
        : _level;

    /// <summary>亮度滑块当前指向的档位：编辑键盘时是键盘档，编辑灯珠时是那颗灯自己的档。</summary>
    private int ActiveLevel => LevelFor(_activeExtra);

    /// <summary>
    /// 上一次拖滑块改的是哪一路（null = 键盘）。防抖定时器到点时按**排程时**的目标下发：
    /// 拖完键盘立刻点灯珠 / 拖完灯珠立刻切走，改的仍是当时拖的那一路。
    /// </summary>
    private string? _brightTarget;

    /// <summary>
    /// 无分区机型（只有亮度）把 Logo / 尾灯摆成左上方那排 tab —— 与三区机型的 A/B/C 同一个位置、
    /// 同一种样式（原厂界面也是这么排的，2026-12-02 用户给的原厂截图）。
    /// </summary>
    private readonly Dictionary<string, CardButton> _extraTabs = new(StringComparer.Ordinal);

    /// <summary>
    /// 哪几路独立灯珠的颜色是**我们记过的**（`presets.backlight.logo / tail` 存在）。
    ///
    /// 为什么需要：EC 读不回灯的颜色。没记过的机型（第一次运行）界面上只能先摆白色做预览，
    /// 但那不是"它现在的颜色"。调亮度 / 换灯效时如果把预览色一起写下去，等于用户只点了亮度、
    /// 灯却被改成了白色。所以**没记过颜色的那一路不跟着这些批量下发**，
    /// 等用户真的在色盘上给它选一次色再开始写。
    /// </summary>
    private readonly HashSet<string> _extraKnown = new(StringComparer.Ordinal);
    private string? _activeExtra;   // null = 色盘正在改键盘分区；否则是 Logo / 尾灯
    /// <summary>上一次摆出来的灯珠集合指纹（见 <see cref="LoadFromPresets"/>）。</summary>
    private string _extraSig = "";

    /// <summary>原厂第四套的「自定义接管」（`presets.backlight.custom_override`）。</summary>
    private bool _customOverride;
    private bool _customBusy;

    /// <summary>正在编辑哪一档的灯效（null = 首帧还没选，按当前系统档读；可以是第四套 `custom`）。</summary>
    private string? _editMode;

    /// <summary>上一拍的系统模式（用来识别"切档了"，以及编辑目标要不要跟着漂）。</summary>
    private string? _lastCurMode;

    /// <summary>
    /// 键盘上此刻正在显示的是哪一套（与后端 `AppState.LiveBacklightKey` 同口径：
    /// 自定义接管开着时就是 `custom`）。**亮度条只有在这一档才跟着 EC 走** ——
    /// 编辑别的档时，EC 里的亮度是"现在这档的"，拿它显示会骗人。
    /// </summary>
    private string? LiveKey => _customOverride ? "custom" : BacklightModes.Key(_lastCurMode);

    /// <summary>正在编辑的这一档是不是键盘上正在显示的那一套（null = 还不知道，按当前档算）。</summary>
    private bool EditingLive => _editMode is null || _editMode == LiveKey;

    /// <summary>左栏底部四颗模式按钮：芯片本体 + 名字 + 状态行（● 当前 / ◆ 接管中）。</summary>
    private sealed record ModeChip(CardButton Chip, TextBlock Name, TextBlock State);

    private readonly Dictionary<string, ModeChip> _modeChips = [];

    private DispatcherTimer? _brightTimer;
    private long? _levelWant;
    private long _levelWantAt;

    internal LightView(LocalApi api)
    {
        _api = api;
        _lighting = api.Lighting(null);
        InitializeConsole(new ConsoleLayout(this));

        // 本机没有的灯效一颗都不摆（清单来自机型档案）
        var allowed = _lighting.Effects;
        _effects = AllEffects.Where(e => allowed.Contains((int)e.Code)).ToArray();

        BuildTabs();
        BuildEffects();
        BuildPures();
        BuildAutoOff();
        BuildModes();
        BuildExtraLights();
        // 联动开关的初始形态（它要看"默认选中的是谁"：无分区机型默认落在第一颗灯珠上）
        RenderSyncLayout();
        ApplyBrightnessOnlyLayout();

        Wheel.Picked += OnWheelPicked;
        BrightSlider.ValueChanged += Bright_ValueChanged;
        BrightSlider.IsMoveToPointEnabled = true;   // 点轨道直接跳

        // 主题变化由 MainWindow 统一转发（ApplyTheme）—— 页面自己不订全局事件，
        // 原因见 MainWindow.OnThemeChanged 的注释（关窗 Unloaded 不触发 ⇒ 订阅泄漏 ⇒
        // 下一个窗口切主题时调到死线程上的控件 ⇒ 闪退）。

        // 颜色/灯效是**配置**（presets.backlight，纯内存读，不碰 EC），构造时就能取；
        // 档位是真状态，得等快照 —— 那个在 Update 里。先读配置也是为了别让首帧
        // 显示白色的假数据（用户在这 1 秒内点颜色会拿白色覆盖自己的配置）。
        LoadFromPresets(_lighting);

        // 截图专用：读完配置（`_extraColors` 这时才有内容）再落到指定那颗灯珠上
        // （`--ui-shot-target logo|tail`）。只改渲染状态，截图实例的写入口本来就是关的。
        if (ShotTarget is { } shot && _extraColors.ContainsKey(shot))
        {
            _activeExtra = shot;
            RenderZones();
            // 灯效按钮/标签也是按当前编辑目标算的：这段跑在 LoadFromPresets 之后，
            // 不补这两句就会把键盘那一档的选中态画到灯珠页上（键盘流光溢彩时一颗都不亮）。
            SyncPreview();
            RenderEffectSelection();
            RenderExtras();
            // 只服务这一张截图；同进程再开一页不该继续停在这颗灯珠上。
            ShotTarget = null;
        }

        // 构造函数可能跑在 Dispatcher 消息循环起来之前（--page light 截图路径），
        // 首帧快照放 Loaded 之后再取。
        // ⚠️ 只在**还没吃到过任何快照**时补这一帧：页面每次被切回可见（PageHost.Content
        //    换回来）都会再触发一次 Loaded，无条件 Update(null) 会把档位打回「读取中…」
        //    再等下一拍才恢复 —— 和散热页风扇圈那个问题是同一处（见 CoolView 构造里的注释）。
        Loaded += (_, _) =>
        {
            if (_status is null) Update(null);
        };
    }

    // ================================================================ 写入

    /// <summary>
    /// 下发一次背光。**所有分区必须一起发**（后端据此重建 `presets.backlight.zones`）。
    /// 走 <see cref="LocalApi.Post"/> → `UiActions` → `PostHandlers`：守卫、副作用（落 presets）、
    /// 403 与 200+ok:false 的语义全都只有一份。
    ///
    /// <paramref name="force"/> = 让 EC 层**全写**（不按颜色 diff 跳过）。用在档位/灯效变化、
    /// 恢复默认、全部同色、开启联动这些"要绝对对齐"的动作上；日常调色保持 false，
    /// 那时只发真正变了的区 —— 单区调色就一条命令，灯直接变，不会闪。
    ///
    /// 返回是否写成功；开启分区联动要等配色提交后才保存开关。
    /// </summary>
    private async Task<bool> ApplyAsync(string? okMessage, bool force = false, bool zonesOnly = false,
                                        bool syncAll = false, int? address = null, bool brightnessOnly = false)
    {
        _busy = true;
        ResetButton.IsEnabled = false;
        try
        {
            // 记下这次下发的档位：快照在 SettleMs 内不拿旧值盖它。
            // 只有编辑当前档才真写 EC；别的档走 deferred，根本没有"待确认"可言。
            if (EditingLive)
            {
                _levelWant = _level;
                _levelWantAt = Environment.TickCount64;
            }

            // 单区调色由后端 BacklightZones.Apply 按地址合并，不依赖 EC 颜色缓存是否完整。
            // 没有分区的机型（只有亮度 + Logo/尾灯）一个都不发 —— 后端按"无 zones"走独立灯珠支路。
            var zones = new JsonArray();
            var addrs = _lighting.Zones;
            if (addrs.Length != _zones.Length)
            {
                _levelWant = null;
                Toast(Loc.T("键盘分区已变化，请重新加载背光页"),false);
                return false;
            }
            if (_zones.Length > 0)
            {
                int? single = !force && EditingLive && _status?.Device?.Id == "quanta-nl5"
                    && _lighting.Extras.Count == 0 && address.HasValue
                    ? new BacklightEdit(okMessage ?? "", address).SingleIndex(addrs, _sync || _syncAll,
                        _brightTimer?.IsEnabled == true)
                    : null;
                for (var i = 0; i < _zones.Length; i++)
                {
                    if (single.HasValue && i != single.Value) continue;
                    var rgb = _zones[i];
                    zones.Add(new JsonObject
                    {
                        ["addr"] = addrs[i],
                        ["rgb"] = new JsonArray(rgb[0], rgb[1], rgb[2]),
                    });
                }
            }

            var body = new JsonObject
            {
                ["level"] = _level,
                ["effect"] = _effect,
            };
            if (zones.Count > 0) body["zones"] = zones;
            if (zonesOnly) body["zones_only"] = true;
            // 独立灯珠：改它自己时必带；灯效/亮度/恢复默认这类 force 操作也要带上，
            // 否则键盘换灯效了、独立灯珠还停在旧灯效上。
            // ⚠️ 但**没记过颜色的那一路不带**：色块上那个白色只是预览，不是它现在的颜色，
            //    跟着亮度一起写下去等于"只点了亮度，灯却变白"（EC 读不回颜色，见 _extraKnown）。
            if (!zonesOnly && _extraColors.Count > 0)
                foreach (var (name, rgb) in _extraColors)
                {
                    if (_activeExtra != name && !_extraKnown.Contains(name)) continue;
                    body[name] = new JsonArray(rgb[0], rgb[1], rgb[2]);
                    // 这一路自己设过灯效才带（没设过由后端沿用配置里的，仍是最初那份"跟键盘"）；
                    // 神光同步下发时若键盘当前是流光溢彩（7），必须显式给灯珠它能用的灯效，
                    // 否则后端拿 7 下发会按原厂边界整颗跳过，灯珠颜色就留在旧值上。
                    if (_extraEffects.TryGetValue(name, out var eff)) body[name + "_effect"] = eff;
                    else if (_syncAll || syncAll) body[name + "_effect"] = EffectForLight(name);
                    // 每颗灯自己的亮度档：设过才带（没设过由后端沿用键盘那一档）
                    if (_extraLevels.TryGetValue(name, out var lv)) body[name + "_level"] = lv;
                }
            // 告诉后端这一笔算**哪一档**的改动：
            // 用户在办公档页面里调色、而系统正跑游戏档时，这笔要记进办公档的档案。
            if (_editMode is not null) body["mode"] = _editMode;
            // 非当前档：滑块摆的是这一档档案里记的亮度，用户拖它就是对这一档的明确设定。
            // 后端 deferred 路径默认忽略 level（防"用当前档亮度覆盖别的档"），这里必须显式声明。
            if (!EditingLive) body["level_explicit"] = true;
            if (force) body["force"] = true;
            if (brightnessOnly && EditingLive && _lighting.Extras.Count == 0)
                body["brightness_only"] = true;

            // 本次请求已带上滑块的最终值，不再让定时器补发一次。
            if (_brightTarget is null && _lighting.Extras.Count == 0) _brightTimer?.Stop();
            var submittedMode = _editMode;
            _acceptNextKeyboardEdit = !force && !_syncBusy && _lighting.Extras.Count == 0;

            // 预览用已加载的分区。提交时在后台核对当前地址，机型档案变化时停止下发。
            var result = await Task.Run(() => addrs.SequenceEqual(_api.KbZoneAddrs)
                ? _api.Post("/api/ec/backlight", body)
                : ActResult.Fail(Loc.T("键盘分区已变化，请重新加载背光页")));

            // 下发回到界面线程收尾（Toast / 重画标签 / 复位按钮）：卡在这里同样会冻住整个界面
            UiHeartbeat.Step(Loc.T("背光:下发收尾"));

            if (result.Ok)
            {
                if (_nextKeyboardEdit is { } next && IsLoaded && _editMode == submittedMode &&
                    _power && !_syncBusy && addrs.SequenceEqual(_lighting.Zones))
                {
                    _nextKeyboardEdit = null;
                    return await ApplyAsync(next.Message, address: next.Address);
                }
                // 编辑的不是「键盘上现在这一档」⇒ 后端只落了档案、没写 EC（见 PostHandlers）。
                // 文案必须说清楚，否则用户会以为"点了没反应"（2026-11-19 报的正是"应该不变"）。
                if (result.Raw?["deferred"] is JsonValue dfv && dfv.TryGetValue<bool>(out var deferred) && deferred)
                {
                    _levelWant = null;               // 没写 EC，别再护着这个档位
                    var stored = result.Raw?["stored"] is JsonValue sv && sv.TryGetValue<string>(out var sk)
                        ? sk : _editMode;
                    if (okMessage is not null) Toast(Loc.T($"{okMessage} · 已记进「{BacklightModes.Label(stored)}」档")
                          + Loc.T("（切到该档才生效，键盘现在不变）"), true);
                    SyncPreview();
                    return true;
                }

                // 回包里确实有 dt3d，但那是 EC 那一字节的原始十六进制（effect<<4|level），
                // 拖一次亮度就弹一次机器码不是回执；要看它去 --probe-backlight（EcProbe 会打）。
                if (okMessage is not null) Toast(okMessage, true);
                SyncPreview();
                return true;
            }

            _levelWant = null;                       // 没写成功就别再护着这个值
            Toast(result.Why(Loc.T("背光写入失败")), false);
            return false;
        }
        finally
        {
            _acceptNextKeyboardEdit = false;
            _nextKeyboardEdit = null;
            _busy = false;
            ResetButton.IsEnabled = _power;
        }
    }

    /// <summary>
    /// 只下发**独立灯珠**（颜色 + 每一颗自己的灯效），不动键盘三区。
    ///
    /// 为什么单开一条路：走 <see cref="ApplyAsync"/> 会连键盘三区一起发，而且带的是键盘那一档的
    /// `effect` —— 用户只改了 Logo，尾灯和键盘却被重写一遍，这就是"改 Logo 带动尾灯"。
    /// 后端对"没有 zones、点名了灯珠"的请求只写点名的那几颗（`PostHandlers.EcBacklightLightsOnly`）。
    /// </summary>
    /// <param name="names">要写哪几颗；灯珠联动开灯时一次给两颗。</param>
    private async Task<bool> ApplyLightsAsync(string? okMessage, params string[] names)
    {
        var body = new JsonObject { ["level"] = _level };
        var count = 0;
        foreach (var name in names)
        {
            if (!_extraColors.TryGetValue(name, out var rgb)) continue;
            // 第一次改这颗灯时就把它的灯效定下来：此后切键盘的灯效不再带着它一起漂
            var eff = EffectForLight(name);
            _extraEffects[name] = eff;
            body[name] = new JsonArray(rgb[0], rgb[1], rgb[2]);
            body[name + "_effect"] = eff;
            if (_extraLevels.TryGetValue(name, out var lv)) body[name + "_level"] = lv;
            count++;
        }
        if (count == 0) return false;

        _busy = true;
        ResetButton.IsEnabled = false;
        try
        {
            if (_editMode is not null) body["mode"] = _editMode;
            if (!EditingLive) body["level_explicit"] = true;

            var result = await Task.Run(() => _api.Post("/api/ec/backlight", body));
            if (result.Ok)
            {
                // 编辑的不是键盘上这一档 ⇒ 后端只记档案（`deferred`），别装作灯已经变了
                if (result.Raw?["deferred"] is JsonValue dfv && dfv.TryGetValue<bool>(out var deferred) && deferred)
                {
                    var stored = result.Raw?["stored"] is JsonValue sv && sv.TryGetValue<string>(out var sk)
                        ? sk : _editMode;
                    if (okMessage is not null) Toast(Loc.T($"{okMessage} · 已记进「{BacklightModes.Label(stored)}」档（切到该档才生效）"), true);
                    return true;
                }

                if (okMessage is not null) Toast(okMessage, true);
                return true;
            }

            Toast(result.Why(Loc.T("灯珠写入失败")), false);
            return false;
        }
        finally
        {
            _busy = false;
            ResetButton.IsEnabled = _power;
        }
    }

    private void Toast(string text, bool ok) => (Window.GetWindow(this) as MainWindow)?.Toast(text, ok);

    // ================================================================ 颜色换算

    // HSV→RGB 已收进 Core（ColorMath）：「背景色块」与「调色盘」共用同一套数学，
    // 别再在这里写第二份 —— 两份实现一旦分叉，同一色相会显示成两个颜色。

    private static SolidColorBrush Frozen(Color c)
    {
        var brush = new SolidColorBrush(c);
        brush.Freeze();
        return brush;
    }
}
