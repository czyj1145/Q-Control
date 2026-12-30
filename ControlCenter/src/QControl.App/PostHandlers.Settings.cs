using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Core.FanCurve;
using QControl.Core.History;
using QControl.Core.Model;

namespace QControl.App;

internal static partial class PostHandlers
{
    /// <summary>`body: {autostart? start_mode? theme? osd? ec_enabled? vendor_*?}`（界面每次只发一个键）。</summary>
    private static ApiResponse SetAppSettings(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        return Ok(st.SetAppSettings(body));
    }

    // ================================================================ 配置读写

    /// <summary>
    /// `body: {"path": ["fan","min_duty"], "value": 35}`。
    ///
    /// `path` 只有一级时 = **按节合并**（`{"path":["light"],"value":{…}}` 一次写多个键，
    /// 背光自动熄灭那条就是这么用的），`value` 必须是对象。
    ///
    /// ⚠️ 参数必须逐条校验。旧实现只要求"path 非空"，于是
    /// `POST {"path":["fan"],"value":1}` 会把 presets.fan **整节换成标量** ⇒
    /// 曲线 cfg 变成 int，`cfg.get()` 抛异常 ⇒ 曲线连续异常自停、风扇停在最后一个值，
    /// 只能"恢复出厂"才救得回来。
    /// </summary>
    private static ApiResponse ModelPreset(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        if (body["path"] is not JsonArray pathArr || pathArr.Count == 0
            || pathArr.Any(x => Str(x) is not { Length: > 0 }))
            return BadRequest("path 必须是非空的字符串数组");

        if (!body.ContainsKey("value")) return BadRequest("缺少 value");

        var path = pathArr.Select(x => Str(x)!).ToList();
        if (!PresetDefaults.HasSection(path[0]))
            return BadRequest("path 第一级必须是已知配置节：" +
                              string.Join(", ", PresetDefaults.Sections.OrderBy(x => x, StringComparer.Ordinal)));

        if (path.Count == 1 && body["value"] is not JsonObject)
            return BadRequest("按节写时 value 必须是对象");

        // ⚠️ 这几个键不是纯数据，改一下就要有人收尾（起停曲线线程、停/接风扇、
        //    清"强制接管"态）。从这里直写能造出界面表达不出来、也没人负责收尾的组合：
        //    比如 `fan.mode=manual` 而曲线还在跑（手动面板可用但风扇仍按曲线走），
        //    或者 `curve_enabled=true` 而引擎没启动（界面显示已开启、风扇还在固件手里）。
        //    所以一律拒，指到各自的专用端点（2026-11-26 审查）。
        if (SwitchPathError(path, body["value"]) is { } switchErr)
            return BadRequest(switchErr);

        // 历史曲线时间窗是数值设置：按 HistoryWindow 归一到合法刻度再落盘（单键写与
        // ui 节合并两条路都要过），避免写成字符串 / 越界值后界面滑块与缓冲裁剪各算各的。
        var value = body["value"];
        if (path[0] == HistoryWindow.ConfigSection)
        {
            if (path.Count == 2 && path[1] == HistoryWindow.ConfigKey)
            {
                if (Num(value) is not { } raw)
                    return BadRequest("历史曲线时间必须是数字（秒）");
                value = JsonValue.Create(HistoryWindow.Normalize(raw));
            }
            else if (path.Count == 1 && value is JsonObject uiPatch
                     && uiPatch.ContainsKey(HistoryWindow.ConfigKey))
            {
                if (Num(uiPatch[HistoryWindow.ConfigKey]) is not { } rawMerge)
                    return BadRequest("历史曲线时间必须是数字（秒）");
                var normalized = (JsonObject)uiPatch.DeepClone();
                normalized[HistoryWindow.ConfigKey] = JsonValue.Create(HistoryWindow.Normalize(rawMerge));
                value = normalized;
            }
        }

        var r = path.Count == 2 && path[0] == "backlight" && (path[1] is "sync" or "sync_lights")
                && BoolOf(value) is { } linked
            ? st.Model.SetBacklightLink(path[1], linked)
            : st.Model.Set(path, value);

        // ⚠️ 改了 `light` 节（背光自动熄灭策略）⇒ 状态机里"熄灯前记下的档位"作废。
        //    不重置的话：灯正黑着时用户改了策略，下一拍看到的还是 0 档位 ——
        //    既不会恢复（没状态了）也不会再熄，键盘就一直黑着。
        if (r.Ok && path[0] == "light") st.ResetAutoOffState();

        return Ok(r.ToJson());
    }

    /// <summary>
    /// `model/preset` 里那些**只能走专用端点**的键。它们不是纯数据：改一下就要有人收尾
    /// （起停曲线线程、停/接风扇、清"强制接管"态）。返回 null = 可以直写。
    /// </summary>
    private static string? SwitchPathError(IReadOnlyList<string> path, JsonNode? value)
    {
        static string? EndpointOf(string section, string key) => (section, key) switch
        {
            ("fan", "mode") => "POST /api/fan/mode",
            ("fan", "curve_enabled") or ("fan", "enabled") => "POST /api/fancurve/enabled",
            ("ec", "enabled") => "POST /api/app/settings {\"ec_enabled\": true|false}",
            _ => null,
        };

        // `guard` 整节只能走专用端点：那边有白名单（写错键名不会被当成"配上了"），
        // 放开写入拦截还要管理员权限。从这里直写等于绕过这两道 —— 而本节每一个键
        // 在 `/api/guard/config` 里都有对应位置，堵掉这条不影响任何能力。
        if (path[0] == "guard")
            return "guard 整节不是纯数据：请用 POST /api/guard/config（那边有键白名单与权限校验）";

        if (path.Count == 2 && EndpointOf(path[0], path[1]) is { } ep)
            return $"{path[0]}.{path[1]} 不是纯数据：改它要起停风扇曲线 / 重接风扇，请用 {ep}";

        // 按节合并（`{"path":["fan"],"value":{…}}`）同样能夹带这些键
        if (path.Count == 1 && value is JsonObject patch)
        {
            foreach (var (key, _) in patch)
                if (EndpointOf(path[0], key) is { } ep2)
                    return $"{path[0]}.{key} 不是纯数据：改它要起停风扇曲线 / 重接风扇，请用 {ep2}";
        }
        return null;
    }

    /// <summary>恢复出厂（可按 section）。恢复后必须把曲线重新对齐当前系统模式。</summary>
    private static ApiResponse ModelReset(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        var section = Str(body["section"]);
        var resetsFan = string.IsNullOrEmpty(section)
                        || string.Equals(section, "fan", StringComparison.OrdinalIgnoreCase);

        var r = string.IsNullOrEmpty(section) ? st.Model.Reset() : st.Model.ResetSection(section);

        // ⚠️ 重置会把 presets.fan.curve 换成**全局默认曲线**，而绑定开着时
        //    全局 curve 本该等于「当前模式」那条 —— 不对齐的话用户看到的还是旧曲线，
        //    得再切一次模式才"恢复"。
        try { st.Fan.Realign(); } catch { /* 对齐失败不该让恢复出厂失败 */ }

        // ⚠️ 真正的"出厂"= 原厂 UserFan1/2/3 里的曲线（见 NL5 实证），不是 presets.default.json
        //    里写死的近似值。整棵 reset 或只重置 fan 节时，必须把原厂三档曲线读回来写进
        //    perf.modes 档案 —— 否则用户看到的"恢复出厂"还是那三条写死的形状，三档可能全一样。
        //    只读原厂注册表、不写、不让原厂接管；失败不阻断 reset（非 NL5 机型没有那棵键）。
        JsonObject? oemCurves = null;
        if (resetsFan)
        {
            try
            {
                oemCurves = FanCurveModePresets.ImportOem(st.Model, st.Fan);
                r["oem_curves"] = oemCurves.DeepClone();
            }
            catch (Exception e)
            {
                r["oem_curves"] = new JsonObject { ["ok"] = false, ["error"] = e.Message };
            }
        }

        // 出厂默认 = 软件曲线**关**（风扇听 EC 固件）。循环本身不复查这个键，
        // 所以不能只靠"下次启动被拦"：这里必须把正在跑的那一轮停掉，
        // 否则配置说关、风扇还在按曲线跑（界面显示「已关闭」而转速在变）。
        if (resetsFan && !st.Fan.CurveEnabled && st.Fan.Running)
        {
            try { st.Fan.Stop(release: true); } catch { /* 停不下来也不该让恢复出厂失败 */ }
        }

        // ⚠️ 恢复出厂也要把 **CPU 调校**交回去（2026-11-28 用户：点了恢复出厂，功耗墙与欠压
        //    还是我手调的值）。presets 重置只是把配置树清了 —— MSR 0x610 / 0x150 里那一套还在跑，
        //    而且 MSR 是易失的、没人会因为"配置回默认"去重写它。
        //    ⇒ 按当前档的原厂墙写回；六路传 0 且带 clearVoltages（显式恢复出厂 = 真的清成 0 mV，
        //    不是普通应用的「不偏移=不写」）。只做整棵 reset（只重置 fan 节不该碰 CPU）。
        if (string.IsNullOrEmpty(section))
        {
            // AMD 的 CPU 调校走 EC RAM（0x29/0x2A/0x2B），不是 MSR 0x610/0x150：
            // 不能套 Intel 的「写电压 0 + 固件墙」那套，那在 AMD 上只会报「MSR 通道不可用」，
            // 而 EC 里的覆盖还留着。这里按机型口径释放覆盖、交回固件默认。
            if (st.IsAmdPlatform)
            {
                var amdOk = st.TryReleaseAmdOverrides("恢复出厂");
                r["cpu_tuning"] = new JsonObject
                {
                    ["ok"] = amdOk,
                    ["amd"] = true,
                    ["wall_written"] = false,
                    ["error"] = amdOk ? null : "AMD EC 覆盖未能确认释放，详见 [cpu] 日志",
                };
            }
            else try
            {
                // 功耗墙只在**知道固件墙**时才写回（2026-11-29 定）：
                //   固件墙是机器级的一对值（档案 `power.firmware_pl` 或本机开机观测），
                //   不是"每档一对"。不知道就只交回电压（6 个 0 = 不写），并如实说明 ——
                //   猜一个数写进去比不复位更糟，而且用户看不出来。
                var fw = st.FirmwarePl();
                // 没有完整一对时至少交回固件侧 PL2（MCHBAR 固件副本），PL1 不猜。
                var pl2 = fw?.Pl2 ?? st.FirmwarePl2();
                // 恢复出厂是用户显式要回到默认：六路 0 mV 必须真的写进 MSR（clearVoltages），
                // 不能走普通应用的「0 = 不偏移 = 不写」——否则界面说已归零、寄存器里还是旧欠压。
                var cpu = QControl.Hal.Sensors.PowerPlans.SetCpuLimit(
                    fw?.Pl1, pl2, 0, 0, 0, 0, 0, 0, clearVoltages: true);
                var cpuOk = OkOf(cpu);
                cpu["wall_written"] = cpuOk && (fw is not null || pl2 is not null);
                cpu["wall_partial"] = cpuOk && fw is null && pl2 is not null;
                if (cpuOk)
                    QControl.Hal.Msr.CpuPowerBoot.CommitNow("[cpu] 恢复出厂：提交电压清零与固件墙");
                if (fw is null)
                    cpu["wall_reason"] = pl2 is not null
                        ? "本机还没有完整的固件功耗墙记录：只交回 MCHBAR 固件 PL2，PL1 维持当前值"
                        : "本机还没有固件墙的记录（档案没记、也没观测到）："
                          + "功耗墙保持当前值，重启一次会自动采集";
                r["cpu_tuning"] = cpu.DeepClone();
            }
            catch (Exception e)
            {
                // 失败不阻断整个恢复出厂（非管理员 / TS 在跑 / 没有 MSR 通道都会走到这里），
                // 但要如实回给界面，别让用户以为已经复位了。
                r["cpu_tuning"] = new JsonObject { ["ok"] = false, ["error"] = e.Message };
            }
        }

        // 配置树换了，但 OSD 归属 / 日志句柄 / 自动记录 / 自动熄灯状态机都不读配置树
        // （各自只有设置页那一个入口）⇒ 必须按新值重放一遍，否则"恢复了出厂"只是
        // 磁盘上恢复了，进程还按旧设置跑，直到重启（2026-11-26 审查）。
        st.ReapplyRuntimeSwitches();

        return Ok(r);
    }

    // ================================================================ OSD

    /// <summary>
    /// `body: {"kind": "backlight", "title": "键盘背光", "subtitle": "低亮"}`。
    ///
    /// 界面上点背光/性能时弹同一条提示，让"按 FN"和"点界面"的反馈一致
    /// （FN 那条路径由 WMI 监听线程自己触发，不经过这里）。
    ///
    /// `ok:false` 是**正常返回**：OSD 关着、窗口起不来、或者 1.5 秒内同内容
    /// 已经弹过（按一次 FN 会抛好几个事件，去重是必须的）。
    /// </summary>
    private static ApiResponse Osd(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        // 截断与早先实现一致：kind 16 / title 32 / subtitle 32 字符。
        // ⚠️ tone / level / steps 必须透传：OsdSpec 靠它们选状态色与性能档位图标
        //    （羽毛/手柄/闪电、办公青/游戏蓝/狂暴红）。以前这条 HTTP 口只收不传，
        //    界面点档位卡弹出来的仍是旧版蓝色闪电卡，与 FN 键路径不一致。
        //    steps 不再画方块条（2026-10-13 删过），只用来给 level 定量程。
        var kind = Cut(Str(body["kind"]), 16);
        var title = Cut(Str(body["title"]), 32);
        var subtitle = Cut(Str(body["subtitle"]), 32);
        var tone = Str(body["tone"]) is { } t && t is "ok" or "warn" or "off" ? t : null;
        var level = Num(body["level"]) is { } lv ? (int)Math.Round(lv) : (int?)null;
        var steps = Num(body["steps"]) is { } st2 ? (int)Math.Round(st2) : (int?)null;

        return Ok(new JsonObject { ["ok"] = st.ShowOsd(kind, title, subtitle, tone, level, steps) });
    }

    private static string Cut(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        // 按字符（不是字节）截，中文不会被切半
        return s.Length <= max ? s : s[..max];
    }

    // ================================================================ 硬件防护

    /// <summary>
    /// 改防护策略。**只写配置**（`presets.guard`），一个字节都不发给 EC。
    ///
    /// <para>
    /// 两类请求分开处理：
    /// <list type="bullet">
    /// <item><b>收紧</b>（调低阈值、开拦截、追加禁写项）—— 谁都允许，那是加保险；</item>
    /// <item><b>放开</b>（`write_enforce:false`）—— 需要管理员，返回 403。
    ///   总开关固定开启，`enabled` 传进来只会进 `ignored`，谁都关不掉。</item>
    /// </list>
    /// </para>
    /// <para>
    /// ⚠️ `ec_deny` 只能**追加**：内置的 0x0400 / 0x0204 删不掉（传空数组也不会放开它们）。
    /// </para>
    /// </summary>
    private static ApiResponse GuardConfig(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        var r = st.SetGuardConfig(body);
        if (r["ok"]?.GetValue<bool>() == true) return Ok(r);

        var error = r["error"]?.GetValue<string>() ?? "策略没有生效";
        // 权限类失败必须是 403：界面/脚本据此区分"参数错"与"你没被允许"
        return error.Contains("管理员", StringComparison.Ordinal) ? Forbidden(error) : BadRequest(error);
    }

    /// <summary>把告警标为已读。`body: {"code": "thermal_high"}`，缺省 = 全部。</summary>
    private static ApiResponse GuardAck(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        return Ok(st.AckGuardAlerts(Str(body["code"])));
    }
}
