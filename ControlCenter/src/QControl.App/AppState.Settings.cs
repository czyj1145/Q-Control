using System.Diagnostics;
using System.Globalization;
using System.Management;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Display;
using QControl.Core.Ec;
using QControl.Core.FanCurve;
using QControl.App.HotKey;
using QControl.App.Mem;
using QControl.App.Osd;
using QControl.Core.Model;
using QControl.Hal.Ec;
using QControl.Hal.Nvml;
using QControl.Hal.Sensors;
using QControl.Hal.Sys;
using QControl.Hal.Wmi;

namespace QControl.App;

/// <summary>
/// AppState 分片：**用户设置与周边硬件**。
/// `GET/POST /api/app/settings`、检查更新、区间日志、OSD、显卡超频、原厂自启抑制。
/// </summary>
public sealed partial class AppState
{
    /// <summary>
    /// `GET /api/app/settings`：设置页要的全部开关现状。
    ///
    /// 三个 EC 值（`ec_capable` / `ec_default` / `ec_writes`）**必须一起给**，
    /// 界面才能把开关画对 —— 让它自己推默认值，就会在"未适配机型"上画出一个
    /// 看起来能开、实际被硬拦的开关（10-18 踩过）。
    /// </summary>
    public JsonObject AppSettings()
    {
        bool? auto = null;
        string? err = null;
        try
        {
            auto = Autostart.IsOn();
        }
        catch (Exception e)
        {
            err = "读取开机自启失败：" + e.Message;
        }

        var dev = Current;
        return new JsonObject
        {
            ["ok"] = err is null,
            ["error"] = err,
            ["autostart"] = auto,
            ["start_mode"] = Str(_model.Get("ui", "start_mode")) ?? "window",
            ["theme"] = Str(_model.Get("ui", "theme")) ?? "dark",
            ["language"] = Loc.NormalizeSetting(Str(_model.Get("ui", "language"))),
            ["ec_capable"] = dev.EcCapable,
            ["ec_default"] = dev.EcDefault,
            ["ec_writes"] = dev.WritesAllowed,
            ["ec_user"] = dev.EcOverride,
            ["device_verified"] = dev.Verified,
            // 这台机器本身标定过没有（档案 verified ∧ 型号名命中 calibrated_for）。
            // 和 `device_verified` 分开：那个是档案属性，同模具的别的型号会继承它；
            // 设置页拿这个位把「EC 控制」置灰并提示去采集（2026-12-08）。
            ["device_trusted"] = dev.MachineTrusted,
            ["device_name"] = dev.Name,
            // FN 快捷键提示条（OSD）：`osd` 是老布尔（兼容用），`osd_mode` 是真正的五选一
            ["osd"] = ReadOsdMode() is not (OsdWindow.ModeVendor or OsdWindow.ModeOff),
            ["osd_mode"] = ReadOsdMode(),
            ["vendor_kill_on_start"] = Truthy(_model.Get(JsonValue.Create(false), "vendor", "kill_on_start")),
            ["vendor_block_autostart"] = Truthy(_model.Get(JsonValue.Create(false), "vendor", "block_autostart")),
            // 日志：自动记录开关 + 触发温度（2026-10-21；真源在 presets.log）
            ["log_auto"] = Logging.LogCapture.AutoOn,
            ["log_auto_temp"] = Logging.LogCapture.AutoTemp,
            ["log_dir"] = Logging.FileLog.DirectoryPath,
        };
    }

    // ================================================================ 锁定 Win 键

    /// <summary>
    /// EC 侧的锁状态（`0x0200` 写 a6=1）。EC **只管内建键盘**：外接 USB/蓝牙键盘
    /// 根本不经过 EC，所以这一半必须配 <see cref="_winLock"/> 的全局键盘钩子一起用。
    /// </summary>
    private volatile bool _winEcLocked;

    /// <summary>
    /// 现在**真的**在拦 Win 键吗 —— 两条腿任一在拦就算（不是"用户上次点了开"）。
    /// 设置页每拍对一次（托盘也能切这个开关），所以只读字段、不做任何 IO。
    /// </summary>
    public bool WinKeyLocked => _winEcLocked || _winLock.Locked;

    /// <summary>当前生效的通道：`ec+hook` / `ec` / `hook` / `none` —— 诊断与界面提示用。</summary>
    public string WinKeyBackendName => (_winEcLocked, _winLock.Locked) switch
    {
        (true, true) => "ec+hook",
        (true, false) => "ec",
        (false, true) => "hook",
        _ => "none",
    };

    /// <summary>
    /// `POST /api/keyboard/win-lock`：锁定 / 解锁 Win 键。`body: {locked: true|false}`。
    ///
    /// <para>
    /// **两套一起上，各管一半**（2026-11-22 实测后的结论）：
    /// <list type="bullet">
    /// <item><b>EC</b>（<c>0x0200</c> 写 a6=1，原厂 <c>SetWinKey</c> 同一套编码）——
    ///   跑在固件/EC 层，**只管笔记本内建键盘**。好处是不依赖我们进程活着、锁着时
    ///   连钩子都不用装；坏处是外接 USB / 蓝牙键盘完全不经过 EC，一点都拦不到
    ///   （用户实测："只锁了笔记本键盘"）。</item>
    /// <item><b>全局键盘钩子</b>（<see cref="Input.WinKeyLock"/>）—— <c>WH_KEYBOARD_LL</c>
    ///   在系统输入层吞键，**所有键盘都拦**，包括外接的。代价是只在本进程运行时有效，
    ///   且会让反作弊软件起疑。</item>
    /// </list>
    /// 所以锁定 = EC 写 1 + 装钩子；解锁 = EC 写 0 + 摘钩子。任一条失败不影响另一条生效，
    /// 回包里 <c>backend</c> 如实说明这次到底哪条腿站住了。
    /// </para>
    ///
    /// <para>
    /// ⚠️ EC 这条**没有读回通道**（读侧 a6 是亮度档），状态记在原厂注册表 <c>WinKey</c>，
    /// 重启后靠它重放（见 <see cref="RestoreWinKeyLock"/>）。
    /// ⚠️ 退出时会主动解锁（EC 写 0 + 摘钩子）：这是会吃掉键盘按键的功能，
    /// 关掉控制中心还留一个没人知道的死 Win 键，比它带来的便利糟得多。
    /// </para>
    /// </summary>
    public JsonObject SetWinKeyLock(bool on)
    {
        // ① EC：内建键盘（固件层，跨进程有效）
        var ecOk = false;
        string? ecError = null;
        try
        {
            _ec.SetWinKeyLock(on);
            _winEcLocked = on;
            ecOk = true;
        }
        catch (Exception e)
        {
            ecError = $"{e.GetType().Name}: {e.Message}";
            Console.WriteLine(Loc.T($"[winkey] EC 写失败（{ecError}）—— 内建键盘这一半没锁上"));
        }

        // ② 钩子：外接键盘（系统输入层，进程内）
        var hookOk = _winLock.Set(on);

        if (!ecOk && !hookOk)
        {
            Console.WriteLine(Loc.T($"[winkey] 锁定 Win 键失败：EC 与钩子都没成功（{_winLock.Error}）"));
            try { _hotkey.ShowOsd("win", "Win 键", "锁定失败", "warn"); } catch { }
            return new JsonObject
            {
                ["ok"] = false,
                ["error"] = _winLock.Error ?? ecError ?? "EC 与键盘钩子都没成功",
                ["locked"] = WinKeyLocked,
                ["backend"] = WinKeyBackendName,
            };
        }

        // 提示条：锁没锁上必须当场看见 —— 用户是按"打游戏别误触"的心态点的开关，
        // 而外接键盘那一半只在钩子成功时才生效，不写清楚他会以为全锁了。
        try
        {
            var sub = on
                ? (hookOk ? "已锁定（含外接键盘）" : "已锁定（仅内建键盘）")
                : "已解锁";
            _hotkey.ShowOsd("win", "Win 键", sub, on ? "ok" : "off");
        }
        catch (Exception e)
        {
            Console.WriteLine(Loc.T("[winkey] OSD 提示失败：") + e.Message);
        }

        Console.WriteLine(Loc.T($"[winkey] Win 键 → {(on ? "锁定" : "解锁")}")
            + Loc.T($"（EC {(ecOk ? "ok" : "失败")} / 钩子 {(hookOk ? "ok" : "失败")}")
            + Loc.T($"，吞掉 {_winLock.Blocked} 次）"));
        return new JsonObject
        {
            ["ok"] = true,
            ["locked"] = WinKeyLocked,
            ["ec"] = ecOk,
            ["hook"] = hookOk,
            ["ec_error"] = ecError,
            ["backend"] = WinKeyBackendName,
            ["blocked"] = _winLock.Blocked,
            ["seen"] = _winLock.Seen,
            ["thread_alive"] = _winLock.ThreadAlive,
        };
    }

    /// <summary>
    /// 启动时把上次的 Win 键锁重放一遍（`Start()` 里调）。
    ///
    /// <para>
    /// 为什么需要：EC 的锁**不随程序退出消失**。程序崩了、或热重启而 EC 状态还在时，
    /// 界面会显示"未锁"而内建键盘其实还锁着 —— 那是撒谎。真值记在原厂注册表
    /// <c>WinKey</c>（原厂自己也是这么记的），这里读出来重放：EC 写 1 + 装钩子。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 读不到（没装原厂 / 非 NL5）就**什么都不做**，绝不主动去锁 —— 默认永远是不锁。
    /// </para>
    /// </summary>
    private void RestoreWinKeyLock()
    {
        bool? stored;
        try
        {
            stored = EcHal.StoredWinKeyLock;
        }
        catch (Exception e)
        {
            Console.WriteLine(Loc.T($"[winkey] 读注册表失败，跳过 Win 键恢复：{e.Message}"));
            return;
        }
        if (stored is not true) return;

        var ecOk = false;
        try
        {
            _ec.SetWinKeyLock(locked: true);
            _winEcLocked = true;
            ecOk = true;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T($"[winkey] 恢复 EC 锁失败（{e.GetType().Name}: {e.Message}）"));
        }

        var hookOk = _winLock.Set(true);          // 外接键盘那一半
        Console.WriteLine(Loc.T($"[winkey] 按注册表恢复：内建键盘 EC {(ecOk ? "已锁" : "未锁")}")
                          + Loc.T($" / 外接键盘钩子 {(hookOk ? "已锁" : "未锁")}"));
    }

    /// <summary>
    /// `POST /api/app/settings`：设置页那几个开关。
    ///
    /// 界面**每次只发自己那一个键**，所以这里按 key 逐个处理、逐个回结果 ——
    /// 一个开关失败不该把别的开关也判成失败（旧实现是共用一个 ok）。
    ///
    /// `autostart` 已接真（托盘做完之后）：走计划任务，非管理员**如实失败**。
    /// `vendor_block_autostart` 还不能做，如实拒绝并说明原因。
    /// </summary>
    public JsonObject SetAppSettings(JsonObject body)
    {
        var outObj = new JsonObject { ["ok"] = true };
        var saveErrors = new List<string>();

        // ⚠️ 必须看返回值（2026-12-09）：model.json 被手改成坏文件时 `ModelStore` 会**拒写**
        //    并返回 Fail —— 一个字节都不落盘。丢着不看，界面就报"已保存"、重启后全丢，
        //    正是本项目最忌讳的"界面在骗人"。
        void Save(IReadOnlyList<string> path, JsonNode? value)
        {
            var r = _model.Set(path, value);
            if (r.Ok) return;
            outObj["ok"] = false;
            if (r.Error is { Length: > 0 } why) saveErrors.Add(why);
        }

        if (body["autostart"] is JsonValue av && av.TryGetValue<bool>(out var autoOn))
        {
            // 早先实现同口径：这里只开合自启，不碰「启动方式」（那是另一个键）。
            // 自启一律拉起 `--tray`（静默进托盘），与"默认最小化到托盘"一致。
            var (ok, detail) = Autostart.Set(autoOn, Autostart.TrayCommand(Port));
            if (ok)
            {
                outObj["autostart"] = autoOn;
                // 记下用户的明确意图：关过就不再被「默认开启」重新打开
                Save(["ui", "autostart_off"], JsonValue.Create(!autoOn));
                outObj["note"] = detail;
            }
            else
            {
                // ⚠️ 失败时不写 autostart_off：那是"用户的选择"，写入失败不等于选择
                outObj["ok"] = false;
                outObj["error"] = detail;
                outObj["autostart"] = Autostart.IsOn();   // 回读实际状态给界面对齐
            }
        }

        if (body["start_mode"] is JsonValue sv && sv.TryGetValue<string>(out var rawMode))
        {
            // 非法值一律按 window（与早先实现同语义：只有 tray / window 两个合法值）
            var m = rawMode is "tray" or "window" ? rawMode : "window";
            Save(["ui", "start_mode"], JsonValue.Create(m));
            outObj["start_mode"] = m;
        }

        if (body["accent"] is JsonValue color && color.TryGetValue<string>(out var accent) &&
            Ui.AccentSpec.TryNormalize(accent, out var normalized))
        {
            Save(["ui", "accent"], JsonValue.Create(normalized));
            outObj["accent"] = normalized;
        }
        if (body["rounded"] is JsonValue style && style.TryGetValue<bool>(out var rounded))
        {
            Save(["ui", "rounded"], JsonValue.Create(rounded));
            outObj["rounded"] = rounded;
        }

        // ---- 自定义背景图（presets.ui.wallpaper）----
        // wallpaper = 所选图片的完整路径：拷进 state\ 后只记文件名（用户删原图不影响）。
        // wallpaper_clear = 恢复默认：删文件 + 清键。失败如实报 error，界面必须回真值。
        if (body["wallpaper"] is JsonValue wv && wv.TryGetValue<string>(out var wallpaperSrc)
            && wallpaperSrc.Length > 0)
        {
            var wpError = ImportWallpaper(wallpaperSrc);
            if (wpError is { Length: > 0 })
            {
                outObj["ok"] = false;
                outObj["error"] = wpError;
            }
            else outObj["wallpaper"] = true;
        }
        if (body["wallpaper_clear"] is JsonValue wcv && wcv.TryGetValue<bool>(out var wpClear) && wpClear)
        {
            var wpError = ClearWallpaper();
            if (wpError is { Length: > 0 })
            {
                outObj["ok"] = false;
                outObj["error"] = wpError;
            }
            else outObj["wallpaper_clear"] = true;
        }

        if (body["theme"] is JsonValue tv && tv.TryGetValue<string>(out var rawTheme))
        {
            // ⚠️ auto 必须**原样存下来**（而不是解析成当前生效色）—— 否则下次启动
            //    就变成"写死的一档"，用户选的"跟随系统"丢了。解析成生效色是界面的事。
            var t = rawTheme is "dark" or "light" or "auto" ? rawTheme : "dark";
            Save(["ui", "theme"], JsonValue.Create(t));
            outObj["theme"] = t;
        }

        // 界面语言：auto = 跟随系统（中文/繁中→中文，其余→英文）；zh / en 手动指定。
        // 这里同时切进程内 Loc，后端随后拼的提示/错误也立刻用新语言。
        if (body["language"] is JsonValue lv && lv.TryGetValue<string>(out var rawLang))
        {
            var lang = Loc.NormalizeSetting(rawLang);
            Save(["ui", "language"], JsonValue.Create(lang));
            Loc.Configure(lang);
            // 硬件档案文案是采集时生成并缓存的：换语言后丢掉旧缓存，下一次读取按新语言重采
            lock (_hwLock) _hwProfile = null;
            outObj["language"] = lang;
        }

        // ---- 提示条归属（presets.ui.osd_mode；2026-12-12 起五选一）----
        // vendor           全交给原厂（我们一条都不画）
        // vendor_backlight 原厂为主，我们只补它没有的键盘背光（默认）
        // ours             全部我们画；原厂 OSD 服务会被停掉，否则两边都弹
        // both             两边都弹
        // off              谁都不画；原厂 OSD 服务也停掉
        if (body["osd_mode"] is JsonValue mv && mv.TryGetValue<string>(out var osdMode)
            && OsdWindow.ValidMode(osdMode))
        {
            Save(["ui", "osd_mode"], JsonValue.Create(osdMode));
            // 老字段同步一份：降级到旧版本时行为不至于突变
            Save(["ui", "osd"], JsonValue.Create(osdMode is not (OsdWindow.ModeVendor or OsdWindow.ModeOff)));
            ApplyOsdMode();
            outObj["osd_mode"] = osdMode;
            outObj["osd"] = osdMode is not (OsdWindow.ModeVendor or OsdWindow.ModeOff);
            if (_osdModeError is { Length: > 0 }) outObj["osd_mode_error"] = _osdModeError;
        }

        // 兼容老的布尔开关（`{"osd":false}`）：折算成两个模式，语义与以前一致。
        // ⚠️ 只有请求里**没有**显式 `osd_mode` 时才认老布尔（2026-12-12）：
        //    `AppSettings()` 会把 osd_mode 折算成 osd 回给界面，ours / both /
        //    vendor_backlight 在老布尔里全是 true —— 整包回传时照老布尔折算，
        //    就会把「只用我们」悄悄改回「原厂 + 补光」（用户实测到的自动切换）。
        if (body["osd_mode"] is null && body["osd"] is JsonValue ov && ov.TryGetValue<bool>(out var osdOn))
        {
            var folded = osdOn ? OsdWindow.ModeVendorBacklight : OsdWindow.ModeVendor;
            Save(["ui", "osd_mode"], JsonValue.Create(folded));
            Save(["ui", "osd"], JsonValue.Create(osdOn));
            ApplyOsdMode();
            outObj["osd"] = osdOn;
        }

        // ---- 独立灯珠（Logo / 尾灯）**没有设置项** ----
        // 2026-11-18 用户要求撤掉"自动 / 强制开 / 关"三态：有灯且识别到了就该生效，
        // 识别不到就不该出现，不该让用户来纠正软件的判断。判定只看 Device.ExtraLightsByProfile。
        // 旧 model.json 里残留的 `lights.extra` 已经没人读，留着也无害（不要在这里写迁移）。

        if (body["ec_enabled"] is JsonValue ev && ev.TryGetValue<bool>(out var ecOn))
        {
            var dev = Current;
            if (!dev.EcCapable)
            {
                outObj["ok"] = false;
                outObj["error"] = $"本机没有可用的 EC 命令表（识别为「{dev.Name}」），开关打开也写不出去";
            }
            else if (ecOn && !dev.MachineTrusted)
            {
                // 未适配机型：EC 一个字节都不发（读也不发），开开关没有任何意义。
                // 直接拒，并把唯一出路说清楚 —— 写个 true 却什么都不发生才是骗人。
                outObj["ok"] = false;
                outObj["error"] = $"此机型（{dev.Name}）尚未完成适配，EC 读写在采集完成前不可用。"
                                + "请在「关于 › 机型适配」中执行「一键采集」，完成后重启本程序。";
                outObj["ec_enabled"] = dev.WritesAllowed;
            }
            else
            {
                // 关总闸前先把曲线收掉：留它跑只会在下一轮 WriteDenied 自停，
                // 日志里一串"被拒绝"，用户还以为是故障。
                // release=False —— 此刻也写不进去了，保持当前转速最安全。
                if (!ecOn && Fan.Running) Fan.Stop(release: false);

                // 关总闸 = 用户收回写权限：卡死自救的"强制接管"也是写 UFA，一起收掉。
                // 它同样表现为 curve_enabled=false，自愈分不出来 —— 不清的话，
                // 重新打开总闸时这台风扇会被上一次接管的状态带着走。
                if (!ecOn) ClearGuardForced();

                // 和档案默认值一致时存回 **null**（= 跟随档案），不落一个"恰好等于默认"的
                // 明确选择：否则换到另一台机器上，这个值会盖掉那台机器该有的默认态。
                Save(["ec", "enabled"],
                    ecOn == dev.EcDefault ? null : JsonValue.Create(ecOn));

                // 回读**实际生效**的值（model.Set 之后 Current 会重新解析）
                var after = Current;
                outObj["ec_enabled"] = after.WritesAllowed;
                outObj["ec_default"] = after.EcDefault;

                // 关掉再打开总闸之后，把曲线接回来（2026-11-12 修）。
                // 关的时候上面那行 `Fan.Stop(release:false)` 会把 `LastError` 清成 null，
                // 而自愈 `HealFanCurve()` 只在 `LastError` 非 null 时重试 ⇒ 总闸重新打开后
                // 没有**任何**路径会把曲线接回来：散热页停在"启动中…"、风扇定在最后写入的转速，
                // 只能重启程序才恢复。用户刚明确把 EC 写权限打开，这里直接接管。
                // 只在 auto 模式下接 —— manual 是用户自己钉的转速，抢了就是"手动自己变回曲线"。
                // 曲线总开关关着时也不接：那是"默认交给固件"，接回来就成了关不掉的功能。
                // 原厂占用 EC 时**只记权限、不动手**：这一刻发什么都会被闸门挡回去，
                // 而 `Fan.Start()` 失败会把曲线引擎停在"启动中/失败"状态上。
                // 真正的接管等原厂退出（闸门抬起）时由 RefreshEcContention 补做。
                if (ecOn && _ecBlock is not null)
                {
                    outObj["note"] = "原厂控制中心正在运行：写入权限已打开，"
                                     + "风扇曲线与背光会在它退出后自动接管";
                }
                else if (ecOn && !Fan.Running && Fan.FanMode == "auto" && Fan.CurveEnabled)
                {
                    try
                    {
                        var resumed = Fan.Start();
                        if (resumed["ok"]?.GetValue<bool>() == true)
                            outObj["fan_resumed"] = true;
                        else
                            outObj["fan_resume_error"] = resumed["error"]?.GetValue<string>();
                    }
                    catch (Exception e)
                    {
                        outObj["fan_resume_error"] = e.Message;
                    }
                }

                // 灯效也要补一次：`custom_override` / 本档配色完全可能在"写不进去"时存下的
                // （那时保存成功、下发失败，见 SetBacklightCustomOverride 的 saved/applied）。
                // 以前只有风扇有"重开总闸就重接"这条路，灯没人管 ⇒ 键盘一直停在旧配色，
                // 直到下一次切档（2026-11-26 审查）。
                if (ecOn && _ecBlock is null &&
                    BacklightModes.ReplayKey(CurrentPerfKey(), BacklightCustomOverride) is { } liveKey)
                {
                    ScheduleBacklightApply(liveKey, "EC 已重新打开");
                }

                if (!ecOn)
                    outObj["note"] = "EC 写入已关闭：风扇会停在最后写入的转速上"
                                     + "（EC 不会自己接管），重启或睡眠唤醒才复位";
            }
        }

        // ---- 日志总开关（presets.log.enabled；2026-10-29 用户要求"关了就不记"）----
        // 与下面两个键一样：界面每次只发自己那一个，逐键处理、逐键回结果。
        // 关 = 立刻停写（句柄关掉、Console 还原），历史文件一个不删；
        // 开 = 立刻接着写，不用重启。**只有真开成了才落盘**，否则开关会与事实不符。
        if (body["log_enabled"] is JsonValue lev && lev.TryGetValue<bool>(out var logOn))
        {
            if (logOn && Logging.FileLog.Healthy)
            {
                outObj["log_enabled"] = true;      // 已经在写，什么都不用做
            }
            else if (!logOn && !Logging.FileLog.Enabled && !Logging.FileLog.Active)
            {
                outObj["log_enabled"] = false;     // 本来就是关的
            }
            else if (logOn)
            {
                if (Logging.FileLog.SetEnabled(true, out var why))
                {
                    Save(["log", "enabled"], JsonValue.Create(true));
                    outObj["log_enabled"] = true;
                    outObj["note"] = "已开始写日志：" + (Logging.FileLog.CurrentPath ?? "");
                }
                else
                {
                    outObj["ok"] = false;
                    outObj["error"] = "日志没能打开：" + why;
                    outObj["log_enabled"] = false;
                }
            }
            else
            {
                // 正在截区间：先把这一段收尾导出，再停写 —— 否则用户按了关，
                // 手头那段记录会一声不响地变成一份截不出来的半截。
                if (Logging.LogCapture.Active) Logging.LogCapture.Stop(out _, out _, out _);

                Logging.FileLog.SetEnabled(false, out _);
                Save(["log", "enabled"], JsonValue.Create(false));
                outObj["log_enabled"] = false;
                outObj["note"] = "已停止写日志（历史文件保留，随时可以再打开）";
            }
        }

        // ---- 日志：自动记录开关 + 触发温度（presets.log；真源在 Core 的默认配置里）----
        // ⚠️ 两个键都可以单独发（界面每次只发自己那一个），所以逐键处理、逐键回结果。
        if (body["log_auto"] is JsonValue lav && lav.TryGetValue<bool>(out var logAuto))
        {
            var temp = Logging.LogCapture.AutoTemp;
            Logging.LogCapture.SetAuto(logAuto, temp);
            Save(["log", "auto"], JsonValue.Create(logAuto));
            outObj["log_auto"] = logAuto;
            // "出现**新的**错误"是准话：同一条错误反复报（典型是 PawnIO 没装，重试一次报一次）
            // 只录第一段，60 分钟内不再重复开段 —— 见 LogCapture.ErrRepeatHold。
            outObj["note"] = logAuto
                ? $"已开启自动记录：CPU/GPU 达到 {temp}°C，或出现新的错误时自动开始，回落后自动导出"
                : "已关闭自动记录（手动「开始记录」照常可用）";

            // 「开了自动记录、但日志总开关是关的」＝ 到阈值什么都不会写。别让它悬着：
            // 两个开关在同一张卡上，用户很容易只开一个就以为完事了。
            if (logAuto && !Logging.FileLog.Healthy)
                outObj["note"] = outObj["note"]?.GetValue<string>()
                                 + "；注意：日志总开关现在是关的，到阈值也不会写盘";
        }

        if (body["log_auto_temp"] is JsonValue tv2 && Num(tv2) is { } rawTemp)
        {
            // 钳在 [60,110]：低于 60 会把日常负载全判成"过热"，高于 110 永远不触发
            var t = (int)Math.Clamp(Math.Round(rawTemp), 60, 110);
            Logging.LogCapture.SetAuto(Logging.LogCapture.AutoOn, t);
            Save(["log", "auto_temp"], JsonValue.Create(t));
            outObj["log_auto_temp"] = t;
        }

        if (body["vendor_kill_on_start"] is JsonValue kv && kv.TryGetValue<bool>(out var kill))
        {
            // 只写配置，**此刻不动任何进程** —— 开关名说的是"启动时"。
            // 当前这一刻要退请点卡片里的「立即退出」（一个控件只表达一件事）。
            Save(["vendor", "kill_on_start"], JsonValue.Create(kill));
            outObj["vendor_kill_on_start"] = kill;
        }

        if (body["vendor_block_autostart"] is JsonValue bv && bv.TryGetValue<bool>(out var block))
        {
            var r = SetVendorBlock(block);
            foreach (var (k, v) in r)
                outObj[k] = v?.DeepClone();

            if (r["ok"]?.GetValue<bool>() != true)
            {
                outObj["ok"] = false;
                outObj["error"] = string.Join("；", r["errors"] is JsonArray ee
                    ? ee.Select(e => e?.ToString() ?? "")
                    : ["抑制原厂自启失败"]);
            }
        }

        if (saveErrors.Count > 0)
        {
            var why = string.Join("；", saveErrors.Distinct());
            outObj["save_error"] = why;
            // 界面只看 `error`（见 UiActions.ActResult.Why），别让落盘失败被别的分支盖掉。
            outObj["error"] = outObj["error"] is JsonValue ev2 && ev2.TryGetValue<string>(out var existing)
                              && existing.Length > 0
                ? existing + "；" + why
                : why;
        }

        return outObj;
    }

    /// <summary>
    /// `GET /api/app/about`：「关于」页要的一次性信息 —— 版本 / 运行环境 / 机型 /
    /// 端口 / 启动时间 / 配置文件路径，外加**日志现状与最后 8 行**。
    ///
    /// 为什么全揉一个接口：这一页只在切过去时拉一次，拆成三个 GET 只是多三次
    /// 往返；而「日志尾巴」正好能让人当场看见"刚才那句写进去了没有"。
    /// ⚠️ 里面的 `model_path` / `log.dir` 是**本机绝对路径**，只给本机界面看。
    /// </summary>
    public JsonObject About()
    {
        var dev = Current;
        var ver = AppVersion;

        // 多给几行：尾巴框高度跟着窗口长（见 .log-tail 的 flex），
        // 大屏上能多看到 12 行左右，小窗口只露 6 行 —— 都由 CSS 决定，接口只管给够。
        var (tail, bytes) = Logging.FileLog.Tail(24);
        var crash = Logging.FileLog.CrashStats();

        return new JsonObject
        {
            ["ok"] = true,
            ["version"] = ver,
            ["runtime"] = $".NET {Environment.Version}",
            ["pid"] = Environment.ProcessId,
            ["port"] = Port,
            ["started"] = _startedAt.ToString("yyyy-MM-dd HH:mm:ss"),
            ["uptime_s"] = (int)Math.Max(0, (Environment.TickCount64 - _startedTick) / 1000),
            ["device"] = dev.Name,
            ["device_verified"] = dev.Verified,
            ["ec_writes"] = dev.WritesAllowed,
            ["model_path"] = _model.Path,
            ["log"] = new JsonObject
            {
                ["active"] = Logging.FileLog.Active,
                ["healthy"] = Logging.FileLog.Healthy,
                // 等跨进程写锁超时而没落盘的行数（累计）。Healthy 说的是"还写得进去"，
                // 两者不是一回事：写锁超时会丢行但不置 Dead，必须单列出来。
                ["dropped_lines"] = Logging.FileLog.DroppedLines,
                // 总开关（presets.log.enabled 的生效态）。`active` 说的是"句柄挂没挂上"，
                // `enabled` 说的是"用户要不要写" —— 界面上的开关读这个，别拿 active 猜。
                ["enabled"] = Logging.FileLog.Enabled,
                // 没在写的原因（在写时为 null）：总开关关着 / --no-log / 目录不可写
                ["off_reason"] = Logging.FileLog.OffReason,
                ["dir"] = Logging.FileLog.DirectoryPath,
                ["path"] = Logging.FileLog.CurrentPath,
                ["file"] = Logging.FileLog.CurrentPath is { } p ? Path.GetFileName(p) : null,
                ["bytes"] = bytes,
                ["crash_files"] = crash.Files,
                ["crash_bytes"] = crash.Bytes,
                ["crash_file"] = crash.Latest,
                ["tail"] = new JsonArray(tail.Select(l => (JsonNode?)JsonValue.Create(l)).ToArray()),
            },
            // 区间记录现状（记录中是后端状态，刷新/关页面都还在）
            ["capture"] = CaptureJson(Logging.LogCapture.Snapshot()),
        };
    }

    // ================================================================ 检查更新

    /// <summary>
    /// `GET /api/app/update`：检查更新的**内存状态**（当前版本 / 有没有新版 / 上次检查 / 失败原因）。
    ///
    /// ⚠️ 这里一次网络请求都不发：界面在检查期间会每 500 ms 拉一次，任何"顺手查一下"
    ///    都会变成对着更新源打连发。真正的查询在 <see cref="StartUpdateCheck"/> 起的后台任务里。
    /// </summary>
    public JsonObject UpdateState() => Updates.UpdateChecker.Instance.Snapshot(AppVersion);

    /// <summary>
    /// `POST /api/app/update/check`：起一次后台检查并**立刻返回**。
    ///
    /// 为什么不同步等结果：更新源不通时最长要等 8 秒超时 ×2 个源，让 HTTP 请求陪着等
    /// 会把界面卡成假死。客户端拿到 <c>state=checking</c> 后自己轮询
    /// <see cref="UpdateState"/>，出结果再渲染。
    /// </summary>
    public JsonObject StartUpdateCheck()
    {
        Updates.UpdateChecker.Instance.CheckInBackground();
        return new JsonObject { ["ok"] = true, ["state"] = "checking" };
    }

    /// <summary>
    /// `POST /api/app/update/download`：把最新发布的安装包**下到本机**（后台），立刻返回快照。
    ///
    /// 与检查一样不在 HTTP 里等：一个 2 MB 的包在慢网里也要几分钟，界面靠轮询
    /// <see cref="UpdateState"/> 里的 `download` 段画进度。真正干活的是 <see cref="Updates.UpdateDownload"/>。
    /// </summary>
    public JsonObject StartUpdateDownload()
        => Updates.UpdateDownload.Instance.Start(Updates.UpdateChecker.Instance.Latest);

    /// <summary>`POST /api/app/update/cancel`：停掉下载并删掉半截文件。</summary>
    public JsonObject CancelUpdateDownload() => Updates.UpdateDownload.Instance.Cancel();

    /// <summary>
    /// `POST /api/app/update/install`：把已校验的安装包交给安装器（提权 + 向导）。
    ///
    /// ⚠️ 不在这一层退出进程：安装器写文件前会先 POST /api/app/quit 请我们退，
    ///    用户若在向导里点取消，控制中心必须还活着。
    /// </summary>
    public JsonObject InstallUpdate() => Updates.UpdateDownload.Instance.Install();

    /// <summary>
    /// 开窗时调一次：距上次检查超过 24 小时才真去查（节流在 UpdateChecker 里）。
    ///
    /// ⚠️ 只在**人真的打开界面**时调用（见 UiHost.Run）。`--ui-shot` / 自检路径
    ///    直接 new MainWindow，不经过这里 —— 否则截图会因为网络抖动而变慢、
    ///    甚至截到"正在查询"那一态。
    /// </summary>
    public void MaybeCheckUpdate() => Updates.UpdateChecker.Instance.AutoCheck();

    /// <summary>
    /// `POST /api/app/log/capture/start`：开始一段**区间记录**。
    ///
    /// 全量日志照旧一直在写；这里只是在当天日志里打一个开始标记并记下字节偏移，
    /// 结束时把这段单独导出成 `logs/capture-*.log`。用户要看的是"出问题那几分钟"，
    /// 不是整天那份（单日可到 8 MB）。
    /// </summary>
    public JsonObject StartLogCapture()
    {
        var ok = Logging.LogCapture.Start(out var snap, out var error);
        var outObj = new JsonObject
        {
            ["ok"] = ok,
            ["capture"] = CaptureJson(snap),
        };
        if (!ok) outObj["error"] = error;
        return outObj;
    }

    /// <summary>
    /// `POST /api/app/log/capture/stop`：结束当前区间 → 导出成一个独立文件。
    ///
    /// 失败也要把 `capture` 带上（界面靠它回到"未在记录"），绝不把界面卡在"记录中"。
    /// </summary>
    public JsonObject StopLogCapture()
    {
        var ok = Logging.LogCapture.Stop(out var snap, out var error, out var export);

        var outObj = new JsonObject
        {
            ["ok"] = ok,
            ["capture"] = CaptureJson(snap),
        };
        if (!ok) outObj["error"] = error;
        if (export is { } e)
        {
            outObj["export"] = new JsonObject
            {
                ["file"] = e.File,
                ["path"] = e.Path,
                ["lines"] = e.Lines,
                ["bytes"] = e.Bytes,
                ["from"] = e.From.ToString("yyyy-MM-dd HH:mm:ss"),
                ["to"] = e.To.ToString("yyyy-MM-dd HH:mm:ss"),
                ["seconds"] = e.Seconds,
            };
        }
        return outObj;
    }

    /// <summary>
    /// 区间记录的现状 —— 关于页那两格（手动 / 自动）每 2 秒对齐一次用它。
    ///
    /// 形状与 `GET /api/app/about` 里那份**完全一样**（同一个 <see cref="CaptureJson"/>），
    /// 所以界面只需要一套渲染代码。**故意不开 HTTP 路由**：界面与后端同进程，
    /// 读一个锁内快照就够（见 <c>LocalApi.Capture</c>），为它加一条 GET 只是多一份契约要维护。
    /// </summary>
    public JsonObject CaptureState() => CaptureJson(Logging.LogCapture.Snapshot());

    /// <summary>区间记录的现状（GET /api/app/about 与两个 POST 共用一份形状）。</summary>
    private static JsonObject CaptureJson(Logging.CaptureSnapshot s)
    {
        var outObj = new JsonObject
        {
            ["active"] = s.Active,
            ["auto_running"] = s.AutoRunning,     // 这段是自动开的（界面标注"自动"）
            ["auto"] = s.Auto,                    // 自动记录开关本身（设置页那颗）
            ["auto_temp"] = s.AutoTemp,
            // 这一段是**为什么**自动开的（"CPU 92°C ≥ 90°C" / "出现错误"）。手动段恒 null。
            // 只写"温度≥90°C 或出现错误"那种含混说法，用户会以为阈值算错了（2026-11-08 报障）。
            ["auto_reason"] = s.AutoRunning ? s.Reason : null,
            ["seq"] = s.Seq,
            // 界面按 InvariantCulture 解析这个字段（AboutView 的计时起点）；
            // 用当前区域写、用固定区域读，在非公历区域（如 th-TH）会解析失败。
            ["since"] = s.Active ? s.Since.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : null,
            ["seconds"] = s.Active ? (int)Math.Max(0, (DateTime.Now - s.Since).TotalSeconds) : 0,
        };
        if (s.LastAt is { } at)
        {
            outObj["last"] = new JsonObject
            {
                ["file"] = s.LastFile,
                ["path"] = s.LastPath,
                ["lines"] = s.LastLines,
                ["bytes"] = s.LastBytes,
                ["at"] = at.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
            };
        }
        return outObj;
    }

    /// <summary>日志目录（「打开日志目录」用；文件还没建出来也给得出）。</summary>
    public string LogDirectory => Logging.FileLog.DirectoryPath;

    /// <summary>
    /// `GET /api/osd`：OSD / 热键监听的现状。
    ///
    /// `recent` 是最近几次 FN 事件的 EC 变化明细 —— 用户报"按了没反应"时，
    /// 这是唯一能对齐现场的证据（是没收到事件、还是收到了但差分没看出变化）。
    /// </summary>
    public JsonObject OsdState()
    {
        var vendor = _vendor ?? VendorRunning();
        return new JsonObject
        {
            ["ok"] = true,
            ["enabled"] = _osd.Enabled,
            ["mode"] = _osd.Mode,
            ["available"] = _osd.Available,
            ["error"] = _osd.LastError,
            ["mode_error"] = _osdModeError,
            ["media_keys"] = _mediaKeys.Installed,
            ["events"] = _hotkey.Events,
            ["hotkey"] = _hotkey.HotkeyState(),
            ["cbwmi"] = _hotkey.CbwmiState(),
            ["fan_hw_max"] = _hotkey.FanHwMax,
            ["vendor"] = vendor?.DeepClone(),
            ["recent"] = _hotkey.Recent(),
        };
    }

    // ---------------------------------------------------------------- 提示条归属模式

    private string? _osdModeError;

    /// <summary>
    /// 当前提示条归属（`presets.ui.osd_mode`）。
    /// 老配置里只有布尔 `ui.osd`：真 → 「原厂为主 + 我们补背光」，假 → 「全交给原厂」。
    /// </summary>
    internal string ReadOsdMode()
    {
        var mode = Str(_model.Get("ui", "osd_mode"));
        if (OsdWindow.ValidMode(mode)) return mode!;
        return Truthy(_model.Get(JsonValue.Create(true), "ui", "osd"))
            ? OsdWindow.ModeVendorBacklight
            : OsdWindow.ModeVendor;
    }

    /// <summary>
    /// 应用归属模式：定"谁弹" + 联动原厂 OSD 服务 + 媒体键钩子。
    ///
    /// ⚠️ 原厂那套是**单体进程**，按不了单个键，所以只能在这四个粒度上选：
    /// <list type="bullet">
    /// <item>`ours` / `off` 必须把 `hkosdservice` 停掉：前者避免同一个键两边都画，后者是谁都不弹；</item>
    /// <item>其余三种都要确保它在跑（`sc start` 对已运行返回 1056，算成功）；</item>
    /// <item>媒体键钩子只在「归我们」的模式（`ours` / `both`）装，别的时候不挂全局钩子。</item>
    /// </list>
    /// 失败不抛：把原因留在 <see cref="_osdModeError"/> 里，`/api/osd` 会如实带出去。
    /// </summary>
    internal void ApplyOsdMode()
    {
        var mode = ReadOsdMode();
        _osdModeError = null;

        // 原厂被卸载（或只剩残留入口）⇒ 它的 OSD 服务 `hkosdservice` 不存在、
        // `HkeyOSDSvis.exe` 也不在。`vendor` / `vendor_backlight` 的语义是"交给原厂画"，
        // 这时候等于把提示条关掉 —— 而默认模式恰好是 `vendor_backlight`，
        // 用户看到的就是"按 Fn 没反应"。落到 ours 并**写回配置**：
        // 原厂都没了，"交给原厂"这个选项本身已经没意义，留着只会每次开机再走一遍这个分支。
        var presence = VendorInstallState;
        if (OsdVendorFallback.ShouldFallback(mode, presence))
        {
            mode = OsdWindow.ModeOurs;
            _osdModeError = OsdVendorFallback.Note(presence);
            _model.Set(["ui", "osd_mode"], JsonValue.Create(mode));
        }

        _osd.Mode = mode;
        // 「全交给原厂」/「关闭」= 我们一条都不画
        // （前者连背光也没有 —— 原厂本来就没那张图，这是那个模式的代价）
        _osd.Enabled = mode is not (OsdWindow.ModeVendor or OsdWindow.ModeOff);

        // 服务不存在时**一条都不发**：以前照样去敲 `sc stop/start`，拿到 1060 / 1053 之后
        // 把"原厂服务不存在"记成一条错误，界面上挂一条黄条 —— 明明一切正常。
        // 这不是"服务起不来"，是"没有这个服务"。
        if (presence != VendorPresence.Installed)
        {
            try { _mediaKeys.Set(mode is OsdWindow.ModeOurs or OsdWindow.ModeBoth); }
            catch (Exception e) { AppendOsdError("媒体键钩子：" + e.Message); }
            return;
        }

        try
        {
            // 「关闭」和「只用我们」一样要把原厂 OSD 服务停掉：
            // 前者是谁都不弹，后者是只让我们弹 —— 留着原厂服务都会多弹一套。
            var r = mode is OsdWindow.ModeOurs or OsdWindow.ModeOff
                ? VendorStartup.StopService()
                : VendorStartup.StartService();

            // 老配置里"抑制自启"写的是 `Start=4（已禁用）`，那会连手动启动一起禁掉（sc 报 1058）。
            // 抑制的正确语义是"开机别自己回来"，手动仍该能起 —— 这里顺手把它改回 manual，
            // 否则用户开着抑制又选了"只用原厂"，提示条就永远亮不起来。
            if (!r.Ok && mode is not (OsdWindow.ModeOurs or OsdWindow.ModeOff)
                && r.Detail.Contains("1058", StringComparison.Ordinal))
            {
                var fix = VendorStartup.SetServiceStart("demand");
                if (fix.Ok)
                {
                    r = VendorStartup.StartService();
                    if (r.Ok) _osdModeError = "原厂 OSD 服务原本是「已禁用」，已改为「手动」并拉起";
                }
            }

            if (!r.Ok) AppendOsdError(r.Detail);
        }
        catch (Exception e)
        {
            AppendOsdError("原厂 OSD 服务操作失败：" + e.Message);
        }

        try { _mediaKeys.Set(mode is OsdWindow.ModeOurs or OsdWindow.ModeBoth); }
        catch (Exception e)
        {
            AppendOsdError("媒体键钩子：" + e.Message);
        }
    }

    /// <summary>
    /// 往 `mode_error` 上追加一句。降级说明（<see cref="OsdVendorFallback.Note"/>）与
    /// 服务操作失败可能同时发生，后者不能把前者覆盖掉 —— 否则用户只看得到"服务启动失败"，
    /// 不知道模式已经被改过。
    /// </summary>
    private void AppendOsdError(string why)
        => _osdModeError = _osdModeError is { Length: > 0 } prev ? prev + "；" + why : why;

    /// <summary>`POST /api/osd`：界面上操作背光/性能时也弹同一条提示（与 FN 路径一致）。</summary>
    public bool ShowOsd(string kind, string title, string subtitle,
                        string? tone = null, int? level = null, int? steps = null)
        => _hotkey.ShowOsd(kind, title, subtitle, tone, level, steps);

    /// <summary>
    /// 恢复出厂之后，把**进程里缓存着的开关**按新配置重新应用一遍（2026-11-26 审查）。
    ///
    /// <para>
    /// `ModelStore.Reset()` 只换配置树，不通知任何人。而下面这几个开关的运行时状态
    /// 都不是"每拍现读配置"的：`_osd.Mode`、`FileLog` 的句柄、`LogCapture._auto`、
    /// 自动熄灯的状态机 —— 它们各自只有一个写入口（设置页那颗开关）。
    /// 只落盘不重放 = 配置说一套、进程跑另一套，而且重启前用户没有任何入口能纠正
    /// （设置页显示的是配置值，会让他以为已经生效了）。
    /// </para>
    /// </summary>
    internal void ReapplyRuntimeSwitches()
    {
        // ① 提示条归属：`ours` ↔ `vendor_backlight` 之间会差一次服务的停/起。
        try { ApplyOsdMode(); }
        catch (Exception e) { Console.Error.WriteLine(Loc.T("[reset] 提示条归属重放失败：") + e.Message); }

        // ② 日志总开关：与设置页那条路径同一套语义（停之前先把区间记录收尾导出）。
        try
        {
            var wantLog = Truthy(_model.Get(JsonValue.Create(true), "log", "enabled"));
            if (wantLog != Logging.FileLog.Enabled)
            {
                if (!wantLog && Logging.LogCapture.Active)
                    Logging.LogCapture.Stop(out _, out _, out _);
                Logging.FileLog.SetEnabled(wantLog, out var why);
                if (!wantLog && why is { Length: > 0 })
                    Console.Error.WriteLine(Loc.T("[reset] 停日志失败：") + why);
            }
        }
        catch (Exception e) { Console.Error.WriteLine(Loc.T("[reset] 日志总开关重放失败：") + e.Message); }

        // ③ 自动记录（`log.auto` / `log.auto_temp`）：默认是**关**，恢复出厂很容易
        //    把一个用户特意打开的自动记录关掉 —— 只改配置的话它会一直录下去。
        try
        {
            var wantAuto = Truthy(_model.Get(JsonValue.Create(false), "log", "auto"));
            var rawTemp = Num(_model.Get(JsonValue.Create(90), "log", "auto_temp")) ?? 90;
            var wantTemp = (int)Math.Clamp(Math.Round(rawTemp), 60, 110);
            if (wantAuto != Logging.LogCapture.AutoOn || wantTemp != Logging.LogCapture.AutoTemp)
                Logging.LogCapture.SetAuto(wantAuto, wantTemp);
        }
        catch (Exception e) { Console.Error.WriteLine(Loc.T("[reset] 自动记录重放失败：") + e.Message); }

        // ④ 自动熄灯：策略可能从"会熄"变回"不熄"。状态机不重置的话，灯正黑着时
        //    没人会把它恢复（`_autoOffBy != 0` 但新策略说不熄 = 两条路都走不到）。
        try { ResetAutoOffState(); }
        catch (Exception e) { Console.Error.WriteLine(Loc.T("[reset] 自动熄灯状态重置失败：") + e.Message); }
    }

    // ================================================================ GPU 超频（NVML）

    /// <summary>
    /// `GET /api/gpu/oc`：能力（范围 + 当前偏移）、实时状态、边界表。
    ///
    /// `admin_hint` **只作提示、不用来拦写入** —— 本机实测 `IsUserAnAdmin` 会偶发假值
    /// （同一解释器两次调用结果不同）。真正的裁决交给 NVML 的返回码（4 = 没权限）。
    /// </summary>
    public JsonObject GpuOcState()
    {
        var limits = new JsonObject();
        foreach (var (key, lim) in Bounds.All)
        {
            if (!key.StartsWith("gpu_oc_", StringComparison.Ordinal)) continue;
            limits[key] = new JsonObject
            {
                ["min"] = lim.Lo,
                ["max"] = lim.Hi,
                ["desc"] = lim.Desc,
            };
        }

        var cap = Nvml.Capability();
        var available = cap["ok"] is JsonValue okv && okv.TryGetValue<bool>(out var ok) && ok;

        return new JsonObject
        {
            ["ok"] = true,
            ["available"] = available,
            ["admin_hint"] = _ec.IsAdmin(),
            ["cap"] = cap,
            ["conflict"] = GpuOcConflictName(),
            ["status"] = Nvml.Status(),
            ["limits"] = limits,
            // 「重启后自动应用」的现状（见 AppState.GpuOc.cs）：界面那颗开关只认这里
            ["auto"] = GpuOcAutoState(),
        };
    }

    /// <summary>
    /// `POST /api/gpu/oc`：`{core?: 有效MHz, mem?: 有效MHz}`。
    ///
    /// ⚠️ 入参是**有效 MHz**，先过安全边界（`gpu_oc_core` / `gpu_oc_mem`），
    ///    再换算成驱动原值（显存 ×2）。
    /// ⚠️ 驱动不保存 offset（重启即归零），所以"记住"必须显式开启：
    ///    只有 `presets.gpu_oc.enabled` 为 true 时，写成功后才把**回读的生效值**同步进
    ///    `presets.gpu_oc`（见 <see cref="SyncGpuOcAutoAfterApply"/>）；关着时一个字节都不落盘，
    ///    滑块只如实反映驱动里的当前值。
    /// </summary>
    public JsonObject ApplyGpuOc(JsonObject body)
    {
        // 包括 0/0 在内的任何写入都先查单主人：小飞机在跑时点「应用」/「复位」，
        // 不能再把 NVML 的时钟偏移写一遍（即便我们读不到它的曲线，写 0 也可能顶掉它）。
        var conflict = GpuOcConflictName();
        if (conflict is not null)
            return new JsonObject { ["ok"] = false, ["conflict"] = conflict, ["error"] = GpuOcConflict.Message(conflict) };

        var core = Num(body["core"]);
        var mem = Num(body["mem"]);
        if (core is null && mem is null)
            return new JsonObject { ["ok"] = false, ["error"] = "没有给出要写入的偏移值" };

        int? coreRaw = null, memRaw = null;
        try
        {
            if (core is not null)
                coreRaw = NvmlOc.EffToRaw("core", Bounds.Clamp("gpu_oc_core", core.Value));
            if (mem is not null)
                memRaw = NvmlOc.EffToRaw("mem", Bounds.Clamp("gpu_oc_mem", mem.Value));
        }
        catch (Exception e)
        {
            return new JsonObject { ["ok"] = false, ["error"] = "偏移值非法：" + e.Message };
        }

        var res = Nvml.Apply(coreRaw, memRaw);
        if (res["ok"] is JsonValue v && v.TryGetValue<bool>(out var ok) && ok)
        {
            try { SyncGpuOcAutoAfterApply(); }
            catch (Exception e) { Console.Error.WriteLine(Loc.T("[gpu-oc] 同步记忆值失败：") + e.Message); }
        }
        return res;
    }

    /// <summary>
    /// `POST /api/gpu/oc/reset`：两个时钟域归零 —— 恢复出厂频率。
    ///
    /// ⚠️ 「重启后自动应用」开着时，记忆值必须**一起清成 0 / 0**（开关本身不动）：
    ///    否则用户点了复位、开机又会被重放回原来的超频值 —— 复位等于没做。
    ///    清成 0/0 后 <see cref="QControl.Core.Display.GpuOcReplay"/> 会按 noop 跳过，
    ///    开关还亮着，用户下次把滑块拖到想要的值点应用就重新记住。
    /// </summary>
    public JsonObject ResetGpuOc()
    {
        var conflict = GpuOcConflictName();
        if (conflict is not null)
            return new JsonObject { ["ok"] = false, ["conflict"] = conflict, ["error"] = GpuOcConflict.Message(conflict) };

        var res = Nvml.Reset();
        if (res["ok"] is JsonValue v && v.TryGetValue<bool>(out var ok) && ok)
        {
            var cfg = GpuOcAutoPref;
            if (cfg.Enabled && !cfg.IsNoop)
            {
                try
                {
                    SaveGpuOcPreset(true, 0, 0, 0, 0);
                    Console.WriteLine(Loc.T("[gpu-oc] 已复位：记住的超频值同步清零（开关保持开启，开机不再写回旧值）"));
                }
                catch (Exception e) { Console.Error.WriteLine(Loc.T("[gpu-oc] 复位后清记忆失败：") + e.Message); }
            }
        }
        return res;
    }

    /// <summary>
    /// `GET /api/vendor/state`：原厂软件现状（进程 + 两个自启动入口 + 两个开关）。
    /// **只读** —— 只查进程/注册表/计划任务，不改任何东西。
    /// </summary>
    public JsonObject VendorState()
    {
        var procs = _vendor ??= VendorRunning();
        var task = VendorStartup.TaskState();
        // 服务的宿主进程就是 HkeyOSDSvis.exe（见 VendorProcs 的说明），
        // 直接看它在不在，比再起一次 `sc query` 便宜也更准。
        var svcRunning = procs.Any(p => p?.GetValue<string>() is { } s
                                        && s.Equals("HkeyOSDSvis.exe", StringComparison.OrdinalIgnoreCase));
        var svc = VendorStartup.ServiceState(svcRunning);

        // "已抑制" = 任入口处于"开机不会自己起来"的状态（任务禁用 / 服务手动或禁用）。
        // ⚠️ 判据走 VendorStartup.StartBlocked —— 抑制写的是 demand，不是 disabled，
        //    只认 disabled 会让这个字段在开关打开后恒为 false（2026-11-26 审查）。
        var blocked = VendorStartup.StartBlocked(task, svc);

        return new JsonObject
        {
            ["task"] = task,
            ["service"] = svc,
            ["blocked"] = blocked,
            // 恢复时会用到的原值（抑制时记下来的），让界面能写"会恢复成 auto"
            ["saved_service_start"] = Str(_model.Get("vendor", "service_start_type")) ?? "auto",
            ["ok"] = true,
            ["running"] = procs.DeepClone(),
            ["kill_on_start"] = Truthy(_model.Get(JsonValue.Create(false), "vendor", "kill_on_start")),
            ["block_autostart"] = Truthy(_model.Get(JsonValue.Create(false), "vendor", "block_autostart")),
        };
    }

    /// <summary>
    /// 抑制 / 恢复原厂的**开机自启**（`vendor_block_autostart` 这个键的唯一实现）。
    ///
    /// 与「退出原厂软件」的分工（一个控件只表达一件事）：
    ///   · **这个** = 改自启入口（任务 Enabled + 服务启动类型），**不动当前进程**；
    ///   · `POST /api/vendor/stop` = 现在就把进程收掉，**不动自启**。
    /// 所以抑制之后原厂可能还在跑 —— 那是预期，重点是"下次开机不回来"。
    ///
    /// 三个必须守住的点（全部来自早先实现 `vendor_block_autostart`，一条都不能省）：
    ///   ① 原值只在**这次真的从非禁用改成禁用**时记录 —— 否则第二次抑制会把 `disabled`
    ///      存成"原值"，恢复时就恢复不回去了；
    ///   ② 恢复时服务没在跑就顺手拉起来 —— 只改标志位的话用户得重启才看得见原厂回来；
    ///   ③ `block_autostart` 只在**整体成功**时落盘 —— 一处失败还写 True，下次启动就会
    ///      去"复核"一个根本没生效的状态，而且界面会一直显示"已抑制"。
    /// </summary>
    public JsonObject SetVendorBlock(bool on)
    {
        var log = new JsonArray();
        var errors = new JsonArray();
        // 落盘以"这次操作到底成没成"为准：失败时必须保持原来的意图（开/关），
        // 不能把"没恢复成"写成已恢复 —— 那会让设置页看起来开关已经关了、
        // 启动复核也不再管，系统里的原厂入口却还锁着（用户报障：恢复不回去）。
        var prevBlock = Truthy(_model.Get(JsonValue.Create(false), "vendor", "block_autostart"));

        // ---------------- ① 计划任务 `\ControlCenter\ControlCenter` ----------------
        var task = VendorStartup.TaskState();
        if (task["exists"]?.GetValue<bool>() == true)
        {
            var (ok, detail) = VendorStartup.SetTaskEnabled(!on);
            (ok ? log : errors).Add(JsonValue.Create(detail));
        }
        else
        {
            // 没装原厂（或用户自己删了任务）不是错误 —— 目标状态本来就成立
            log.Add(JsonValue.Create("没有原厂计划任务（没装 / 已被删除），跳过"));
        }

        // ---------------- ② 服务 hkosdservice ----------------
        var svc = VendorStartup.ServiceState(running: false);
        if (svc["exists"]?.GetValue<bool>() == true)
        {
            if (on)
            {
                // ⚠️ 只在"从非手动变手动"时记原值（见 ①）
                var label = Str(svc["start_label"]) ?? "";
                if (label.Length > 0 && label != "demand")
                    _model.Set(["vendor", "service_start_type"], JsonValue.Create(label));

                // ⚠️ 这里必须是 **demand（手动）**，不能是 disabled（已禁用）：
                //    disabled 会连"手动 sc start"一起禁掉 —— 用户一开抑制，
                //    依赖原厂画提示条的模式（只用原厂 / 原厂+背光）就再也拉不起 OSD 服务，
                //    报 1058。抑制要表达的只是"开机别自己回来"，不是"永远不许启动"。
                var (ok, detail) = VendorStartup.SetServiceStart("demand");
                (ok ? log : errors).Add(JsonValue.Create(detail));
            }
            else
            {
                var want = Str(_model.Get("vendor", "service_start_type")) ?? "auto";
                if (want is not ("auto" or "demand" or "system" or "boot" or "disabled")) want = "auto";

                var (ok, detail) = VendorStartup.SetServiceStart(want);
                (ok ? log : errors).Add(JsonValue.Create(detail));

                if (ok && want != "disabled")
                {
                    // 服务宿主就是 HkeyOSDSvis.exe（见 VendorControl 的进程清单），
                    // 看它在不在比再起一次 `sc query` 便宜也更准。
                    var svcRunning = VendorRunning().Any(p => string.Equals(
                        p?.GetValue<string>(), "HkeyOSDSvis.exe", StringComparison.OrdinalIgnoreCase));

                    if (!svcRunning)
                    {
                        var (sok, sdetail) = VendorStartup.StartService();
                        (sok ? log : errors).Add(JsonValue.Create(sdetail));
                    }
                }
            }
        }
        else
        {
            log.Add(JsonValue.Create("没有 Hotkey OSD 服务，跳过"));
        }

        // 恢复之后要把「提示条归谁」重新对齐（2026-11-26 审查）：
        // `osd_mode=ours` 时原厂 OSD 服务必须停留在停态，否则同一个键两边都画；
        // 原厂 daemon 还会每轮把 `0x0206` 刷成 1，和风扇接管抢控制权。
        // 这条以前只在 `POST /api/vendor/stop` 里做（见 StopVendorOnStart），恢复自启这条路
        // 只会 StartService —— 于是"关掉抑制"会把「只用我们」的 OSD 归属悄悄破坏掉。
        // 服务不存在时跳过：ApplyOsdMode 会去启动一个不存在的服务并报 1060。
        if (!on && svc["exists"]?.GetValue<bool>() == true)
        {
            ApplyOsdMode();
            if (_osdModeError is { Length: > 0 })
                errors.Add(JsonValue.Create("提示条归属没对齐：" + _osdModeError));
        }

        var okAll = errors.Count == 0;

        // 权限问题只在最后补一句人话：两处都失败时原始错误里各带一串异常号，读不懂
        if (!okAll)
        {
            var joined = string.Join(" ", errors.Select(e => e?.ToString() ?? ""));
            if (joined.Contains("拒绝", StringComparison.Ordinal)
                || joined.Contains("denied", StringComparison.OrdinalIgnoreCase)
                || joined.Contains("0x80070005", StringComparison.OrdinalIgnoreCase))
                errors.Add(JsonValue.Create("需要管理员权限：请用 run-as-admin.cmd 启动，"
                                            + "或点顶栏「⚠ 需管理员」徽章换代"));
        }

        // ⚠️ 落盘的开关状态以**实际结果**为准（见 ③）：成功才等于用户想要的值；
        //    失败时保留旧值（恢复失败就仍记着"抑制中"，下次启动/卸载还会继续恢复）。
        var nextBlock = okAll ? on : prevBlock;
        _model.Set(["vendor", "block_autostart"], JsonValue.Create(nextBlock));
        _vendor = null;      // 进程/服务现状可能变了：让下一拍重扫，别缓存 10 秒

        return new JsonObject
        {
            ["ok"] = okAll,
            ["block_autostart"] = nextBlock,
            ["saved_service_start"] = Str(_model.Get("vendor", "service_start_type")) ?? "auto",
            ["log"] = log,
            ["errors"] = errors,
        };
    }

    /// <summary>取字符串节点（不抛）。⚠️ TryGetValue&lt;string&gt; 只对字符串节点成立，正合适。</summary>
    private static string? Str(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // ================================================================ 进程类写操作
    //
    // 这一组都是「杀进程」—— 不可逆、只由用户动作触发。唯一的自动路径是
    // 「启动时自动退出原厂软件」那颗开关（<see cref="StopVendorOnStart"/>），
    // 那也是用户自己打开的。所以这里的入口只有 POST。

    /// <summary>
    /// `POST /api/vendor/stop`：先停服务再收进程（顺序见 <see cref="VendorControl"/>）。
    ///
    /// 成功后立刻让 `_vendor` 缓存失效：否则快照要等最多 10 轮（10 秒）才不再报
    /// "原厂还在跑"，界面刚隐藏的警告会被下一帧又顶回来。
    /// </summary>
    public JsonObject StopVendor()
    {
        var r = VendorControl.Stop();
        _vendor = null;

        // ⚠️ 退出原厂软件会把 `hkosdservice` 一起停掉（VendorServices 里就它一个），
        //    而提示条可能正指着原厂画（`只用原厂` / `原厂 + 补背光` / `两边都弹`）。
        //    不补这一步的话，用户点一下「退出原厂软件」，FN 提示条就跟着哑了 ——
        //    那既不是他要的（他要的是关掉那个抢 EC 的界面/守护），也不符合设置里的选择。
        //    ApplyOsdMode 会按模式决定：依赖原厂就 `sc start` 拉回来，
        //    `只用我们` / `关闭` 则保持停。
        var mode = ReadOsdMode();
        var needsVendor = mode is not (OsdWindow.ModeOurs or OsdWindow.ModeOff);
        ApplyOsdMode();
        r["osd_mode"] = mode;
        r["osd_service_kept"] = needsVendor && _osdModeError is null;
        if (_osdModeError is { Length: > 0 }) r["osd_mode_error"] = _osdModeError;

        // 原厂进程刚被收掉 ⇒ 立刻把闸门抬起来，别等采样循环那 5 秒。
        // 用户点了「退出原厂软件」却还要看几秒"EC 通信已暂停"，会以为没生效。
        RefreshEcContention();
        return r;
    }

    /// <summary>
    /// 重算「原厂占用 EC」这道闸门（见 <see cref="EcContention"/>）。
    ///
    /// <para>
    /// 三个调用点：构造（造 EcHal 之前）、采样循环每 10 拍（与 `_vendor` 同一次扫描）、
    /// 退出原厂软件之后（立刻抬起闸门）。**只在翻转时**打一行日志 —— 每 5 秒打一次
    /// 就是刷屏，而这行恰恰是用户报障时最需要的那条证据。
    /// </para>
    /// <para>
    /// ⚠️ 这里只改内存里的闸门，不碰硬件、不改配置：原厂退出后下一次 Exchange 自动照常发，
    ///    风扇曲线自愈窗口（30 秒）会把它重新拉起来，不需要用户动手。
    /// </para>
    /// </summary>
    /// <param name="running">已经在手上的原厂进程快照；null = 现扫一遍（要枚举进程，别在热路径调）。</param>
    private void RefreshEcContention(JsonArray? running = null)
    {
        var names = (running ?? VendorRunning())
            .Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null);
        var reason = EcContention.Reason(names);

        // 进程名单是主判据；FanControlStatus=1 是辅助证据：原厂进程名不在名单里、
        // 但运行中把标志置 1 ⇒ 同样暂停 EC 通信。
        var oemFanStatus = OemFanOwnershipRegistry.ReadStatus();
        if (_oemFanClaim.Observe(oemFanStatus, allowClaim: reason is null) && reason is null)
            reason = Loc.T("原厂控制中心已重新启用风扇控制（FanControlStatus=1）：暂停全部 EC 通信，待原厂关闭风扇控制后恢复。");

        if (string.Equals(reason, _ecBlock, StringComparison.Ordinal)) return;

        // 只在**原厂退出**（非 null → null）时补做被推迟的接管；
        // 启动时那次调用是 null → 非 null 或 null → null，不会走到这里。
        var lifted = _ecBlock is not null && reason is null;
        _ecBlock = reason;
        Console.WriteLine(reason is null
            ? Loc.T("[ec] 原厂软件已退出，EC 通信恢复")
            : "[ec] " + reason);

        if (!lifted) return;

        // ⚠️ 采集/观察进行中**不许自动接管曲线**（2026-12-06）：
        //    采集的前提是"我们不要自己在写"（见 MachineObserve 的说明），
        //    曲线一起，每拍一条 UFA 会把转速与温度全带偏；观察那一段更是要求一个字节都不写。
        //    原厂中途退出时这条闸门会抬起，别顺手把曲线接回来 —— 等采完由采集自己恢复。
        if (AdoptStep > 0 || Observing) return;

        // 用户在原厂占用期间打开过 EC 总闸（权限已记，但当时没敢动手）——
        // 这里补做，否则风扇曲线要等到重启才回来（`HealFanCurve` 只在 LastError 非 null 时重试，
        // 而"从来没启动过"的引擎 LastError 是 null）。
        try
        {
            if (Fan.CurveEnabled && Fan.FanMode == "auto" && !Fan.Running)
            {
                var resumed = Fan.Start();
                Console.WriteLine(resumed["ok"]?.GetValue<bool>() == true
                    ? Loc.T("[ec] 原厂已退出，自定义风扇曲线已接管")
                    : Loc.T("[ec] 原厂已退出，但曲线没接上：") + (resumed["error"]?.GetValue<string>() ?? Loc.T("未知原因")));
            }
        }
        catch (Exception e)
        {
            Console.WriteLine(Loc.T("[ec] 原厂已退出，恢复曲线失败：") + e.Message);
        }

        // 背光同理：占用期间切过的档只存了配置、没下发。
        try
        {
            if (BacklightModes.ReplayKey(CurrentPerfKey(), BacklightCustomOverride) is { } liveKey)
                ScheduleBacklightApply(liveKey, "原厂已退出，EC 通信恢复");
        }
        catch (Exception e)
        {
            Console.WriteLine(Loc.T("[ec] 原厂已退出，补发背光失败：") + e.Message);
        }
    }

    /// <summary>
    /// 「这台机器没验证过」的闸门理由（null = 放行）。见构造里 `io.Gate` 的那段说明。
    ///
    /// <para>
    /// 判据是 <see cref="Device.MachineTrusted"/>（档案 verified ∧ 型号名命中 `calibrated_for`）：
    /// **没验证过的机器，EC 一个字节都不发**（读也不发）。现场依据（2026-12-08）：隐星 G15
    /// 只把程序打开，几秒内 EC 就卡死，之后 ACPI EC 事务（含关机那条）全部等超时 ——
    /// 那台固件上的任何一条命令都是在赌，而读同样要"写 BufferBytes 再 Put"。
    /// </para>
    /// <para>
    /// 唯一放行的是用户主动发起的「一键采集 / 观察」（`AdoptStep &gt; 0 || Observing`）：
    /// 那两个流程本来就是"要碰这台陌生机器的 EC"，而且有分阶段、可取消、结束就收手。
    /// </para>
    /// </summary>
    private string? UntrustedEcNote()
    {
        var dev = Current;
        if (dev.MachineTrusted) return null;
        if (AdoptStep > 0 || Observing) return null;

        return $"此机型（{dev.Name}）尚未完成适配，EC 读写已停用。"
             + "请在「关于 › 机型适配」中执行「一键采集」，完成后重启本程序。";
    }
}
