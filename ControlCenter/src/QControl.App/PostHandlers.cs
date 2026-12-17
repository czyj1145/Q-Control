using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http;
using QControl.Core.Devices;
using QControl.Core.Ec;
using QControl.Core.FanCurve;
using QControl.Core.Model;
using AmdContext = QControl.Core.Power.DragonRangeEnvironment;

namespace QControl.App;

/// <summary>
/// 已实现的 `POST /api/*`。
///
/// 从 `Program` 里拆出来，因为写操作会越来越多，而 Program 只该负责"起服务、挂路由"。
/// `TryHandle` 返回 **null = 这条还没实现**，由 `Router` 落回 501 ——
/// 这样"哪些写操作已接真"在代码里是一张显式的表，漏写不会悄悄变成假成功。
///
/// 所有 body 解析都走 <see cref="TryBody"/>：坏 JSON 一律 400，
/// 绝不让"解析失败 = {}"变成按默认值执行硬件动作。
/// </summary>
internal static class PostHandlers
{
    public static ApiResponse? TryHandle(ApiRequest req, AppState st, Action requestQuit)
        => req.Path switch
        {
            // ---- 电源 / 风扇 / 显示 ----
            "/api/power/plan" => PowerPlan(req),
            // CPU 功耗调节（2026-11-26）：电源计划的 Turbo 开关 + 能效偏好，不是 MSR 的 PL1/PL2
            "/api/power/cpu-limit" => CpuTuningSet(req),
            // 三套 CPU 配置（2026-11-29）：切套（active）/ 存套（key + 墙与电压）
            "/api/power/cpu-config" => CpuConfigSet(req, st),
            "/api/power/amd-ppt" => AmdPptSet(req, st),
            "/api/power/amd-ppt/read" => AmdPptRead(st),
            "/api/power/amd-config" => AmdConfigSet(req, st),
            "/api/power/amd-enabled" => AmdEnabledSet(req, st),
            // 改配置名（只影响显示；/api/model/preset 的 path 白名单不含 cpu，所以走专用口）
            "/api/power/cpu-config/name" => CpuConfigNameSet(req, st),
            "/api/fan/mode" => FanMode(req, st),
            "/api/display/brightness" => DisplayBrightness(req),

            // ---- EC 直写（守卫都在 EcHal 里：总闸 / 阀门 / arm / 边界钳制）----
            "/api/ec/arm" => EcArm(req, st),
            "/api/ec/fan" => EcFan(req, st),
            // 「最大转速」：自定义风扇开着 → 手动满转；关着 → 临时接管满转 / 再点交回
            "/api/ec/fan-max" => EcFanMax(st),
            "/api/ec/backlight" => EcBacklight(req, st),
            // 第四套「自定义」的接管开关（原厂 CustomOverride）：开=始终用 custom，关=回到系统档
            "/api/backlight/custom-override" => BacklightCustomOverride(req, st),
            // 某一档的自动熄灭策略（跟着四套灯效档案走，不写 EC）
            "/api/backlight/auto-off" => BacklightAutoOff(req, st),
            "/api/ec/perf" => EcPerf(req, st),
            "/api/ec/gfx" => EcGfx(req, st),
            "/api/ec/raw" => EcRaw(req, st),

            // ---- 应用设置 ----
            "/api/app/settings" => SetAppSettings(req, st),
            // 键盘：锁定 Win 键（低级键盘钩子，进程内；控制中心一退出按键就恢复）
            "/api/keyboard/win-lock" => KeyboardWinLock(req, st),
            // 摄像头开关（禁用/启用设备）：与原厂 Fn 摄像头键同一套实现
            "/api/camera" => CameraSet(req),
            // 日志区间：开始 / 结束（结束时导出独立文件），状态在后端，刷新页面不丢
            "/api/app/log/capture/start" => Ok(st.StartLogCapture()),
            "/api/app/log/capture/stop" => Ok(st.StopLogCapture()),
            "/api/app/log/open" => AppLogOpen(st),
            "/api/app/log/clear" => LogClear(req, st),
            // 机型适配报告：只读采集，save 缺省 true（落盘）；save=false 只回全文给界面复制
            "/api/app/machine-report" => ExportMachineReport(req, st),
            // 历史采样：把 history\hist-*.csv 导出一份 CSV（只读采样文件 + 写一个文件）
            "/api/history/export" => HistoryExport(req),
            // 检查更新：只起后台任务，立刻返回 checking（界面轮询 GET /api/app/update）
            "/api/app/update/check" => Ok(st.StartUpdateCheck()),
            // 下载 / 取消 / 安装：同样只起任务或交出去，状态一律从 GET /api/app/update 的 download 段读
            "/api/app/update/download" => Ok(st.StartUpdateDownload()),
            "/api/app/update/cancel" => Ok(st.CancelUpdateDownload()),
            "/api/app/update/install" => Ok(st.InstallUpdate()),

            // ---- 硬件防护（2026-12-02）----
            // 只写 presets.guard：阈值 / 禁写名单追加项 / 写入护栏参数。
            // 不写 EC、不写 MSR；总开关常开不可改，放开写入拦截要管理员（见 AppState.SetGuardConfig）。
            "/api/guard/config" => GuardConfig(req, st),
            // 告警已读（只改内存标记，不删记录）
            "/api/guard/ack" => GuardAck(req, st),

            // ---- 配置读写 ----
            "/api/model/preset" => ModelPreset(req, st),
            "/api/model/reset" => ModelReset(req, st),

            // ---- 应用 / 曲线 ----
            "/api/fancurve/start" => Ok(st.Fan.Start()),
            // 软件曲线总开关（散热页那颗「软件曲线」）。false = 风扇交给 EC 固件调速
            "/api/fancurve/enabled" => FanEnabled(req, st),
            "/api/fancurve/config" => FanConfig(req, st),
            "/api/fancurve/mode-curve" => FanModeCurve(req, st),
            "/api/fancurve/ack-switch" => Ok(st.Fan.AckSwitch()),
            // 原厂三档曲线：只读预览 + 导入（不写注册表、不碰原厂 daemon）
            "/api/fancurve/oem-preview" => Ok(FanCurveModePresets.PreviewOem()),
            "/api/fancurve/import-oem" => Ok(FanCurveModePresets.ImportOem(st.Model, st.Fan)),
            // 把原厂三档曲线读回来（只读，不写注册表、不让原厂接管）
            "/api/hardware/refresh" => Ok(new JsonObject
            {
                ["ok"] = true,
                ["started"] = st.RefreshHardware(force: true),
            }),

            // ---- 进程类（都是"杀进程"，不可逆，只由用户点按钮触发）----
            "/api/vendor/stop" => Ok(st.StopVendor()),
            "/api/osd" => Osd(req, st),

            // ---- GPU 超频（NVML 时钟偏移；写需要管理员，没权限时如实报 4）----
            "/api/gpu/oc" => GpuOc(req, st),
            "/api/gpu/oc/reset" => Ok(st.ResetGpuOc()),
            // 「重启后自动应用」：只改记忆（presets.gpu_oc），一次硬件都不写
            "/api/gpu/oc/auto" => GpuOcAuto(req, st),
            // 诊断：当场 GC + 归还工作集（关窗 / 空闲会自动做，这条只用于实测与排障）
            "/api/debug/mem/trim" => Ok(st.TrimWorkingSetNow()),

            // ---- 重启计划（显卡模式写进 EC 后必须重启才生效）----
            "/api/system/reboot" => Reboot(req, st),
            "/api/system/reboot/cancel" => Ok(st.CancelReboot()),

            // ---- 退出 ----
            "/api/app/quit" => Quit(st, requestQuit),

            _ => null,
        };

    // ================================================================ 电源 / 风扇

    private static ApiResponse PowerPlan(ApiRequest req)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        var guid = Str(body["guid"]);
        return Ok(QControl.Hal.Sensors.PowerPlans.SetActive(guid));
    }

    /// <summary>
    /// CPU 功耗。`body` 里可以带任意组合：
    ///   · `pl1_w` / `pl2_w` → 真功耗墙（MSR 0x610，经 PawnIO 的 IntelMSR 模块写入）
    ///   · `core_mv` / `cache_mv` / `gt_mv` / `sa_mv` … → FIVR 六路电压偏移（MSR 0x150，同一台设备）
    ///
    /// ⚠️ **这些都不是我们自己造的 ring0 通道**：用户态没有任何合法办法直接写 MSR
    ///    （`NtSystemDebugControl` 恒返回 STATUS_DEBUGGER_INACTIVE，EC 里没有 PL 字段）。
    ///    唯一通道是 PawnIO 的 `IntelMSR` 模块；设备打不开就回
    ///    `pl_available:false` / `volt_available:false`，界面据此整块置灰。
    /// ⚠️ 2026-11-28 起**只有这一条通道**：Intel XTU 的桥接已删（双通道 == 双主人，
    ///    出现过"写 70/70、六秒后读回 80/80"）。代价是 MSR 易失，靠开机/唤醒重放。
    /// ⚠️ 2026-11-29 又删掉电源计划的 Turbo 开关与能效偏好（PERFBOOSTMODE / PERFEPP）：
    ///    那是没有 ring0 通道时的降级手段，现在有真通道，留着只是多一个旋钮。
    /// ⚠️ 也不再扫 ThrottleStop 进程去"谦让"：写完读回不一致时 `SetCpuLimit` 会照实报错，
    ///    不靠猜是谁改的。
    /// </summary>
    private static ApiResponse CpuTuningSet(ApiRequest req)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        int? pl1 = OptRoundInt(body["pl1_w"]);
        int? pl2 = OptRoundInt(body["pl2_w"]);
        // 六路电压偏移（mV，≤0）：core / cache / gt / gt_unslice / sa / e_cache。
        // 起点不假设 0，按读回来的值走。
        int? coreMv = OptRoundInt(body["core_mv"]);
        int? cacheMv = OptRoundInt(body["cache_mv"]);
        int? gtMv = OptRoundInt(body["gt_mv"]);
        int? gtUnsliceMv = OptRoundInt(body["gt_unslice_mv"]);
        int? saMv = OptRoundInt(body["sa_mv"]);
        int? eCacheMv = OptRoundInt(body["e_cache_mv"]);

        var anyVolt = coreMv is not null || cacheMv is not null || gtMv is not null
                      || gtUnsliceMv is not null || saMv is not null || eCacheMv is not null;

        if (pl1 is null && pl2 is null && !anyVolt)
            return BadRequest("需要 pl1_w / pl2_w / core_mv / cache_mv / gt_mv / gt_unslice_mv / sa_mv / e_cache_mv 之一");

        // `enableWalls: true` —— 这是**用户显式点「应用」/「恢复默认」**的那条路：
        // 他要的就是这两条墙生效。固件把使能位关着的时候（bit15/47=0），不置 1 就只是
        // 把数字写进寄存器、CPU 根本不按它限功率，界面却报"已应用"（2026-11-29）。
        // 自动重放（切档 / 恢复出厂）不走这里，那些动作保持固件的启用状态。
        var res = QControl.Hal.Sensors.PowerPlans.SetCpuLimit(
            pl1, pl2, coreMv, cacheMv, gtMv, gtUnsliceMv, saMv, eCacheMv,
            // ⚠️ 只改电压的请求（没有 pl1_w/pl2_w）必须传 **null**（不动使能位），
            //    传 false 会把两条墙一起关掉 —— 那是"调个欠压顺手把功耗墙废了"。
            enableWalls: pl1 is not null || pl2 is not null ? true : null);

        return Ok(res);
    }

    /// <summary>
    /// 三套 CPU 配置的切换与保存（2026-11-29：CPU 调校与系统模式脱钩）。
    ///
    /// `body` 两种形态：
    ///   · `{ "active": "c2" }` —— 切到那一套：写盘 + 立刻把它的墙/欠压写进 MSR，返回最新状态；
    ///   · `{ "key": "c2", "pl1_w": 60, "core_mv": -80, … }` —— 改这一套：
    ///     字段与 `/api/power/cpu-limit` 完全一致，**先写硬件、成功了才存**。
    ///
    /// ⚠️ 只动 MSR（功耗墙 0x610 / 欠压 0x150），不碰 EC、风扇、电源计划 —— 那些归系统模式。
    /// </summary>
    private static ApiResponse CpuConfigSet(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        // ⓪ 总开关：`{enabled:false}` 交回固件墙并停止重放，`true` 立刻套用当前那套
        if (body["enabled"] is JsonValue enb && enb.TryGetValue<bool>(out var on))
            return Ok(st.SetCpuConfigEnabled(on));

        // ① 切一套
        if (Str(body["active"]) is { Length: > 0 } active)
            return Ok(st.SetActiveCpuConfig(active));

        // ② 存一套
        var key = Str(body["key"]);
        if (key is null) return BadRequest("需要 active（切套）或 key（存套）");
        if (!AppState.CpuConfigKeys.Contains(key))
            return BadRequest("不认识的配置键（c1 / c2 / c3）");

        int? pl1 = OptRoundInt(body["pl1_w"]);
        int? pl2 = OptRoundInt(body["pl2_w"]);
        int? coreMv = OptRoundInt(body["core_mv"]);
        int? cacheMv = OptRoundInt(body["cache_mv"]);
        int? gtMv = OptRoundInt(body["gt_mv"]);
        int? gtUnsliceMv = OptRoundInt(body["gt_unslice_mv"]);
        int? saMv = OptRoundInt(body["sa_mv"]);
        int? eCacheMv = OptRoundInt(body["e_cache_mv"]);

        var anyVolt = coreMv is not null || cacheMv is not null || gtMv is not null
                      || gtUnsliceMv is not null || saMv is not null || eCacheMv is not null;
        if (pl1 is null && pl2 is null && !anyVolt)
            return BadRequest("需要 pl1_w / pl2_w 或任一路电压偏移");

        var res = QControl.Hal.Sensors.PowerPlans.SetCpuLimit(
            pl1, pl2, coreMv, cacheMv, gtMv, gtUnsliceMv, saMv, eCacheMv,
            enableWalls: pl1 is not null || pl2 is not null ? true : null);

        // 存的是**写完读回**的值（固件可能把墙改小、电压按芯片体质夹过）——
        // 存"我要的"而不存"真生效的"，下次切套就会照着一个没生效的值反复重写。
        int? I(string k) => res[k] is JsonValue v && v.TryGetValue<int>(out var x) ? x : null;
        var requested = new QControl.Core.Power.CpuProfile(
            pl1, pl2, coreMv, cacheMv, eCacheMv, gtMv, gtUnsliceMv, saMv);
        var readback = new QControl.Core.Power.CpuProfile(
            I("pl1_w"), I("pl2_w"),
            I("core_offset_mv"), I("cache_offset_mv"), I("e_cache_offset_mv"),
            I("gt_offset_mv"), I("gt_unslice_offset_mv"), I("sa_offset_mv"));
        // ⚠️ 只合并**这次显式提交的字段**（2026-11-29 用户报「TS 的配置怎么显示在我们的 CPU 配置里」）：
        //    `SetCpuLimit` 的回包带的是当前 MSR 全量值 —— 只改 PL1 时，那六路欠压往往是
        //    ThrottleStop 留下的，整份读回值存盘等于把它的设定抄进我们这套配置。
        //    没提交的字段沿用已存值（没存过就用本套初始值），不是读回值。
        var old = st.CpuConfigFor(key) ?? st.InitialCpuConfig(key);

        if (!OkOf(res))
        {
            // 墙被锁 / 写失败，但 SetCpuLimit 是**先写电压后写墙** —— 六路欠压可能已经生效。
            // 这时只保存电压部分（墙字段沿用旧值），否则下次重放会按旧配置把刚写的电压冲掉。
            if (res["volt_written"] is JsonValue vw && vw.TryGetValue<bool>(out var wrote) && wrote)
            {
                var voltOnly = new QControl.Core.Power.CpuProfile(
                    null, null, coreMv, cacheMv, eCacheMv, gtMv, gtUnsliceMv, saMv);
                var savedProfile = QControl.Core.Power.CpuProfile.MergeSaved(old, readback, voltOnly);
                res["saved"] = !savedProfile.IsEmpty && st.SaveCpuConfig(key, savedProfile);
            }
            return Ok(res);
        }

        var profile = QControl.Core.Power.CpuProfile.MergeSaved(old, readback, requested);

        // 一个真值都没读到 ⇒ 别拿空对象覆盖已有配置（那等于把这一套抹掉）。
        res["saved"] = !profile.IsEmpty && st.SaveCpuConfig(key, profile);
        res["key"] = key;
        return Ok(res);
    }

    // Use the last sensor frame. Extra EC requests would compete with the normal polling loop.
    private static AmdContext AmdSnapshot(AppState st)
    {
        var perf = st.CachedFrame is { Failed: false, AgeMs: >= 0 and <= 2500 } frame
                   && Flag(frame.Node, "ec_available") && frame.Node["ec"] is JsonObject ec
                   && Str(ec["link_state"]) == "ok" && !Flag(ec, "contended")
            ? frame.Node["perf"] as JsonObject : null;
        var fan = st.FanGuardState();
        return new(Str(perf?["mode"]), Num(perf?["apmd"]),
                   QControl.Hal.Sensors.PowerPlans.ActiveScheme(), QControl.Hal.Sensors.SystemSensors.AcPlugged(),
                   Flag(fan, "stuck"), Num(fan["last_rescue_at"]), st.Ec.LastPerfApmd?.At);
    }

    private static JsonObject EncodeContext(AmdContext c) => new()
    {
        ["mode"] = c.Mode, ["apmd"] = c.Apmd, ["scheme_guid"] = c.Plan?.ToString(), ["plugged"] = c.Ac,
        ["fan_alert"] = c.FanAlert, ["last_fan_rescue_at"] = c.RescueTime,
        ["last_local_mode_write_at"] = c.ModeWriteTime
    };

    /// <summary>DP118 三档 EC 配置：显式应用到当前档并保存，或恢复本档固件默认。</summary>
    private static ApiResponse AmdConfigSet(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        var mode = Str(body["mode"]);
        if (mode is null || !AppState.AmdModeKeys.Contains(mode)) return BadRequest("mode 必须是 beast / game / office。");
        if (Str(body["action"]) == "reset") return Ok(st.ResetAmdProfile(mode));
        if (OptRoundInt(body["spl_w"]) is not { } spl || OptRoundInt(body["sppt_w"]) is not { } sppt
            || OptRoundInt(body["fppt_w"]) is not { } fppt)
            return BadRequest("需要 spl_w、sppt_w、fppt_w 整数瓦数。");
        bool ackOver = body["ack_over_108"] is JsonValue av && av.TryGetValue<bool>(out var a) && a;
        return Ok(st.SaveAndApplyAmdProfile(mode, spl, sppt, fppt, ackOver));
    }

    private static ApiResponse AmdEnabledSet(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (body["enabled"] is not JsonValue value || !value.TryGetValue<bool>(out var enabled))
            return BadRequest("需要 enabled 布尔值。");
        var result = st.SetAmdProfileEnabled(enabled);
        return result["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var yes) && yes
            ? Ok(result) : Forbidden(result["error"]?.GetValue<string>() ?? "AMD 设置未保存。");
    }

    // A PM table refresh uses an SMU mailbox transaction, so it must be explicitly requested.
    private static ApiResponse AmdPptRead(AppState st)
    {
        if (!st.AmdPptSupported) return Forbidden("未识别到已标定的 R16 Pro DP118 与 8745HX。");
        var read = QControl.Hal.PawnIo.AmdDragonRangePower.ReadLimits();
        if (read.Limits is not { } values)
            return Ok(new JsonObject { ["ok"] = false, ["error"] = read.Message });
        var context = AmdSnapshot(st);
        return Ok(new JsonObject
        {
            ["ok"] = true, ["message"] = $"{context.Describe()}。{read.Message}", ["context"] = EncodeContext(context),
            ["slow_w"] = values.Slow, ["fast_w"] = values.Fast, ["stapm_w"] = values.Stapm,
        });
    }

    /// <summary>Explicit user action for the supported Dragon Range device. This endpoint is never used for startup replay.</summary>
    private static ApiResponse AmdPptSet(ApiRequest req, AppState st)
    {
        if (!st.AmdPptSupported) return Forbidden("仅适用于已标定的广达版 R16 Pro DP118 与 8745HX。");
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (body["fast_w"] is not JsonValue f || !f.TryGetValue<int>(out var fast)
            || body["slow_w"] is not JsonValue s || !s.TryGetValue<int>(out var slow))
            return BadRequest("需要 fast_w 和 slow_w 整数瓦数。");

        var start = AmdSnapshot(st);
        if (start.FanAlert) return Forbidden("当前有风扇响应告警，已暂停 AMD 功耗设置。请先检查散热状态。");
        // Retain references only. Never issue sensor queries or format JSON while sampling.
        var frames = new Dictionary<int, (JsonObject Node, long AgeMs)>();
        var result = QControl.Hal.PawnIo.AmdDragonRangePower.SetLimits(fast, slow, observe: sample =>
        {
            if (st.CachedFrame is { Failed: false, AgeMs: >= 0 and <= 2500 } frame)
                frames[sample.DueMs] = (frame.Node, frame.AgeMs);
        });
        var end = AmdSnapshot(st);
        var same = start.SameAs(end);
        var contextText = same switch
        {
            true => $"首尾均为 {start.Describe()}。",
            false => $"首尾环境发生变化，不能确认同档效果。{start.Describe()} → {end.Describe()}。",
            null => $"首尾信息不全，无法核实环境。{start.Describe()} → {end.Describe()}。"
        };
        var message = result.Message + " " + contextText
            + (start.RescueTime != end.RescueTime ? " 期间检测到风扇保护动作。" : "")
            + (start.ModeWriteTime != end.ModeWriteTime ? " 期间 Q-Control 下发过性能档位，同档重设也会通知平台。" : "");
        JsonObject? Encode(QControl.Core.Power.DragonRangePpt? limits)
            => limits is { } x ? new JsonObject { ["stapm_w"] = x.Stapm, ["slow_w"] = x.Slow, ["fast_w"] = x.Fast } : null;
        var readback = new JsonArray();
        foreach (var sample in result.Samples)
        {
            JsonObject? sensors = null;
            if (frames.TryGetValue(sample.DueMs, out var frame))
            {
                var gpu = frame.Node["gpu"] as JsonObject;
                var cpu = frame.Node["cpu"] as JsonObject;
                var perf = frame.Node["perf"] as JsonObject;
                sensors = new JsonObject
                {
                    ["frame_ts"] = Num(frame.Node["ts"]), ["frame_age_ms"] = frame.AgeMs,
                    ["mode"] = Str(perf?["mode"]), ["apmd"] = Num(perf?["apmd"]),
                    ["cpu_package_w"] = Num(cpu?["power"]),
                    ["gpu_w"] = gpu != null && Flag(gpu, "available") ? Num(gpu["power"]) : null,
                };
            }
            readback.Add(new JsonObject
            {
                ["cached_sensors"] = sensors,
                ["due_ms"] = sample.DueMs,
                ["elapsed_ms"] = sample.ElapsedMs,
                ["utc_ms"] = sample.UnixMs,
                ["stapm_w"] = sample.Limits.Stapm,
                ["slow_w"] = sample.Limits.Slow,
                ["fast_w"] = sample.Limits.Fast,
                ["measured_stapm_w"] = sample.Measured.Stapm,
                ["measured_slow_w"] = sample.Measured.Slow,
                ["measured_fast_w"] = sample.Measured.Fast,
            });
        }
        var accepted = new JsonArray(result.Accepted.Select(x => JsonValue.Create(x.Window.ToString())).ToArray());
        var verified = result.Ok && same == true;
        var response = new JsonObject
        {
            ["ok"] = verified, ["smu_readback_ok"] = result.Ok, ["fast_w"] = fast, ["slow_w"] = slow,
            ["message"] = message, ["before"] = Encode(result.Before),
            ["context_start"] = EncodeContext(start), ["context_end"] = EncodeContext(end), ["same_context"] = same,
            ["accepted"] = accepted, ["readback"] = readback,
        };
        if (!verified) response["error"] = message;
        // Write after the final sample so log I/O cannot shift a measurement deadline.
        if (result.Samples.Count > 0) Console.WriteLine($"[amd-ppt] {response.ToJsonString()}");
        return Ok(response);
    }

    /// <summary>
    /// 改 CPU 配置的名字（`{key, name}`，只影响显示）。
    /// ⚠️ 不走 `/api/model/preset`：那条 path 有节白名单（不含 `cpu`）。
    /// </summary>
    private static ApiResponse CpuConfigNameSet(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        var key = Str(body["key"]);
        var name = Str(body["name"]);
        if (key is null || name is null) return BadRequest("需要 key 与 name");
        if (!st.SetCpuConfigName(key, name))
            return BadRequest("配置键不对，或名字要 1~16 个字");
        // ⚠️ `ok` 必须带上（2026-11-29 用户报「改名成功也显示失败」）：界面那条窄写接口
        //    （UiActions.Post）是按回包里的 `ok` 判成败的，写成 `{key, name}` 就等于
        //    "名字存进去了、界面报失败" —— 而且外面那三行也不会当场刷新。
        return Ok(new JsonObject { ["ok"] = true, ["key"] = key, ["name"] = name.Trim() });
    }

    /// <summary>
    /// 内建屏亮度（0~100）。走 WMI，**不走 EC、不需要管理员**（Windows 设置里的亮度滑块同一条路）。
    ///
    /// 为什么要这个口（2026-11-05）：切性能模式会切电源计划，而每条计划各自存着
    /// 「显示器亮度」索引（本机 平衡 75 / 办公 55 / 游戏 50 / 高性能 40）⇒ 一切档屏幕就跳。
    /// 这里的语义是「每档各自记住」：写亮度会同时更新**当前**那条计划的索引，
    /// 所以在这个档调到多少、切走再切回来还是多少。
    /// ⚠️ 回包里的 `level` 是**回读到的真实值**（驱动可能量化到最近档位），界面拿它渲染。
    /// </summary>
    private static ApiResponse DisplayBrightness(ApiRequest req)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (OptRoundInt(body["level"]) is not { } level)
            return BadRequest("缺少或非法 level（0~100 的整数）");

        return Ok(QControl.Hal.Sys.ScreenBrightness.Set(level));
    }

    /// <summary>
    /// 锁定 Win 键。`body: {locked: true|false}`。
    ///
    /// 拦的是左右 Win 键的按下与抬起（低级键盘钩子，见 <see cref="Input.WinKeyLock"/>）：
    /// 按下被吃掉，Win+D / Win+E / Win+Tab 这些组合自然全都不会触发。
    /// 安全桌面（Ctrl+Alt+Del）拦不住 —— 那也不该拦。
    ///
    /// ⚠️ 这是**进程内**的功能：控制中心退出（含崩溃）后 Windows 立刻恢复原样 ——
    ///    正因为如此才不写注册表 Scancode Map，也就没有"卸了程序 Win 键还是坏的"这种坑。
    /// </summary>
    private static ApiResponse KeyboardWinLock(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (body["locked"] is not JsonValue lv || !lv.TryGetValue<bool>(out var locked))
            return BadRequest("缺少 locked（true / false）");

        return Ok(st.SetWinKeyLock(locked));
    }

    /// <summary>
    /// 摄像头开关：`body: {on: true|false}` —— 直接禁用/启用摄像头设备
    /// （与原厂 `Fn + 摄像头` 走同一套 SetupAPI，见 `QControl.Hal.Sys.CameraSwitch`）。
    ///
    /// ⚠️ 需要管理员；禁用后设备从系统里消失，只有再启用（这个接口 / 设备管理器）才能恢复。
    /// </summary>
    private static ApiResponse CameraSet(ApiRequest req)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (body["on"] is not JsonValue v || !v.TryGetValue<bool>(out var on))
            return BadRequest("缺少 on（true / false）");
        return Ok(QControl.Hal.Sys.CameraSwitch.Set(on));
    }

    /// <summary>
    /// 软件曲线总开关。`body: {enabled: true|false}`。
    ///
    /// 这是"风扇由谁调"的唯一开关（2026-11-18 用户定）：
    ///   · false（出厂默认）= 风扇听 EC 固件，本程序**一个字节都不写** UFA；
    ///   · true = 软件曲线接管，按 CPU/GPU 曲线写转速，手动风扇控制也才可用。
    /// 语义与副作用（关掉会发交回命令：`0x0206=0` + 三路 UFA=`0xFF`，几秒内回到固件曲线；
    /// 交回失败时才停在原值）全在
    /// <see cref="QControl.Core.FanCurve.FanCurveEngine.SetEnabled"/> 里，这里只转参数。
    /// </summary>
    private static ApiResponse FanEnabled(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (body["enabled"] is not JsonValue ev || !ev.TryGetValue<bool>(out var on))
            return BadRequest("缺少 enabled（true / false）");

        var r = st.Fan.SetEnabled(on);
        // 「自定义风扇」关掉 = 用户明确把风扇交回固件：卡死自救那条"强制接管"
        // 也必须跟着收（它同样表现为 curve_enabled=false，只能靠这个标记区分，
        // 否则自愈会在 30 秒后把用户刚关掉的曲线又接回来）。
        if (on == false && r["ok"]?.GetValue<bool>() == true) st.ClearGuardForced();
        // 这颗开关是"谁在控风扇"的切换，必须留痕：日志里要能对上"几点几分交回/接管"，
        // 否则现场只剩一句"风扇自己变了"（用户排障就是拿时间戳对日志）。
        var ok = r["ok"]?.GetValue<bool>() == true;
        var tail = ok
            ? r["note"]?.GetValue<string>() ?? ""
            : "失败：" + (r["error"]?.GetValue<string>() ?? r.ToJsonString());
        Console.WriteLine($"[fancurve] 自定义风扇 → {(on ? "开" : "关")}：{tail}");
        return Ok(r);
    }

    /// <summary>
    /// manual ↔ auto。
    /// ⚠️ `auto` 不等于"交回 EC 自动"：EC 拿到非零 UFA 后不会接管，
    /// 所以"自动"永远由软件曲线顶上（见 FanCurveEngine.SetMode 的注释）。
    /// </summary>
    private static ApiResponse FanMode(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        var mode = Str(body["mode"]);
        if (mode is null) return BadRequest("缺少 mode（auto / manual）");
        return Ok(st.Fan.SetMode(mode));
    }

    // ================================================================ EC 直写

    /// <summary>高危命令的二次确认授权。`cmd` 接受 768 / "768" / "0x0300"。</summary>
    private static ApiResponse EcArm(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        // 小数一律拒绝：arm 一条命令却授权另一条，比直接报错难查得多。
        if (!JsonNumbers.TryUInt16(body["cmd"], out var cmd))
            return BadRequest("非法 cmd（0~65535 的整数）");
        return Ok(st.Ec.Arm(cmd));
    }

    private static ApiResponse EcFan(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        // 手动风扇控制**必须先开软件曲线**（2026-11-18 用户定的规则）。
        // 曲线关着的时候 EC 里一个字节都没写过、固件正按自己的曲线调速，
        // 这里写一脚就是"偷偷接管"：转速被钉死在滑块值上，而且关掉程序也回不去。
        if (!st.Fan.CurveEnabled)
            return Ok(FailObj("手动风扇控制需要先开启「自定义风扇」（散热页卡头那颗开关）"));

        // 三个槽都可以单独给；缺省 = **只有我们记得上一笔写过它时**才沿用上一笔的值。
        // ⚠️ 一个都不给必须直接拒：`SetFans(null,null,null)` 会走 EcHal.Pick 的兜底
        //    （lo = 30%）⇒ 一个空 body 的请求就把控制权从固件抢走、还顺手把没点名的
        //    风扇钉到 30%。EC 拿到非零 UFA 就不再接管，这类"看起来成功"的写入最难排查。
        // ⚠️ 只给一路同理（2026-11-26 审查）：CPU / GPU 两路如果**从没写过**，
        //    `Pick` 同样给 min_duty —— "缺省不动那个槽"是错的，缺省是"钉住它"。
        //    所以这两路必须要么给出值、要么我们确实记着上一次的值，否则 400。
        var cpuDuty = OptInt(body["cpu"]);
        var gpuDuty = OptInt(body["gpu"]);
        var sysDuty = OptInt(body["sys"]);
        if (cpuDuty is null && gpuDuty is null && sysDuty is null)
            return BadRequest("至少要给一路占空比（cpu / gpu / sys）");

        if (cpuDuty is null && st.Ec.AppliedDutyAt(0) is null)
            return BadRequest("缺 cpu：这一路没有记录过目标值，写下去会把它钉在最低转速；"
                              + "请把 cpu / gpu 一起给（sys 可以单独给）");
        if (gpuDuty is null && st.Ec.AppliedDutyAt(1) is null)
            return BadRequest("缺 gpu：这一路没有记录过目标值，写下去会把它钉在最低转速；"
                              + "请把 cpu / gpu 一起给（sys 可以单独给）");

        return Guarded(() => st.Ec.SetFans(cpuDuty, gpuDuty, sysDuty), out _);
    }

    /// <summary>
    /// 「最大转速」——**一颗按钮，两种语义**（2026-11-25 用户定）：
    ///
    /// <list type="bullet">
    /// <item><b>自定义风扇开着</b>：跟她原来一样，切手动模式 + UFA=100。
    /// 之后由手动/曲线保持，界面滑块跳 100。</item>
    /// <item><b>自定义风扇关着</b>（风扇在固件手里）：临时接管拉满，**不改曲线开关、
    /// 不改 `presets.fan.mode`、不动滑块**；再点一次走 `ReleaseToEc`
    /// （`0x0206=0` + UFA=`0xFF`）交回固件。</item>
    /// </list>
    ///
    /// <para>
    /// 为什么"关着"这一半也非得接管：2026-11-25 本机实测，固件模式下
    /// 只写 `0x0205=0xFF` 转速完全不动、只写 `0x0205=100` 冲 8 秒就回落，
    /// 只有 `0x0206=1` + UFA 才持久满转（详见 <c>EcHal.SetOemFanMax</c> 的实测表）。
    /// 也就是说"不接管就拉不到满转"是个硬件事实，不是实现偷懒。
    /// </para>
    ///
    /// <para>
    /// ⚠️ 曲线开着时这里**不再接受 body**（不需要 cpu/gpu 参数）：满转没有第二种取值，
    /// 收一个 80 反而会让人以为"最大转速可以调"。
    /// </para>
    /// </summary>
    private static ApiResponse EcFanMax(AppState st)
    {
        // **先认状态**：临时满转还在 ⇒ 这一下就是「恢复自动」，不管曲线开关后来变成了什么。
        // 为什么要排在曲线开关前面（2026-11-25 审查）：曲线"开着但没接上"（非管理员 / 写入被拒 /
        // 刚开启还没写第一笔）时，EC 里仍是这一半钉的 100，若先按曲线分支走，用户点
        // 「恢复自动」会被当成"手动满转"再写一次 100 —— 越点越满，永远回不去。
        if (st.Ec.OemFanMax)
        {
            return Guarded(() =>
            {
                var r = st.Ec.ReleaseToEc();
                r["mode"] = "oem-released";
                return r;
            }, out _);
        }

        if (st.Fan.CurveEnabled)
        {
            // 手动模式下写入，不会被曲线几秒内盖回去（与界面原来的 EnsureManualAsync 同序）
            if (st.Fan.FanMode != "manual")
            {
                var m = st.Fan.SetMode("manual");
                if (m["ok"]?.GetValue<bool>() != true) return Ok(m);
            }
            return Guarded(() =>
            {
                var r = st.Ec.SetFans(100, 100);
                r["mode"] = "manual-max";
                return r;
            }, out _);
        }

        return Guarded(() => st.Ec.SetOemFanMax(), out _);
    }

    /// <summary>
    /// 背光。两套形态：
    ///   · `zones: [{addr, rgb:[r,g,b]}]` —— 三分区染色（优先）
    ///   · `level` + `r/g/b` + 可选 `addr` / `effect` —— 整条灯带
    /// 写成功后把用户选的颜色/地址/灯效记进 `presets.backlight`，重启后仍生效。
    /// </summary>
    private static ApiResponse EcBacklight(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        // 档案声明"这台机器的键盘背光不接管"（`ec.backlight_mode: none`，现场机型：隐星 G15）
        // ⇒ 一句说清、一个字节都不发。下发口（EcHal.SetBacklight）也会挡，但那已经是在
        // 一次可能致命的写之前 —— 这里挡得早，界面/脚本能直接拿到原因。
        if (!st.Current.BacklightWritable)
            return BadRequest("这台机器的键盘背光不接管（0x0100 会让它的 EC 卡住），"
                              + "控制中心不写背光；键盘亮度请用 Fn 键或原厂控制中心调");

        // ⚠️ 缺 `level` **绝不能当成 0**：0 = 关灯，而且紧接着的 MirrorBacklightProfile
        //    会把这个 0 永久写进该档档案 ⇒ 以后每次切到这档都是黑的（只能手动再拖亮度）。
        //    文档里 `zones` 形态本来就不要求 level，脚本按文档发一次就踩。
        //    没给 ⇒ 沿用 EC 当前亮度；但当前是 0（灯正关着，可能只是自动熄灯）也不算，
        //    退到 2（高亮）—— 否则"改个颜色"会把关灯状态一起固化进档案。
        var level = OptRoundInt(body["level"])
                    ?? (st.EcBacklightLevelNow() is { } now and > 0 ? now : 2);
        var effect = OptInt(body["effect"]);

        // ⚠️ 编辑的不是「键盘上现在这一档」⇒ **只记档案，EC 一个字节都不写**。
        //    2026-11-19 用户报的就是这个：在背光页选「游戏」chip 调色、系统还在「办公」，
        //    键盘当场变色了。切到那一档时由按模式重放负责下发（AppState.BacklightFollow）。
        if (BacklightModes.Key(Str(body["mode"])) is { } editMode && !st.IsLiveBacklightMode(editMode))
            return Ok(StoreBacklightForModeOnly(st, body, editMode, effect));

        // 键盘没有分区、只有独立灯珠的机型（`ec.backlight_mode: brightness`，例：ZERO NLZE 退路）：
        // 请求里不会带 `zones`（界面没有分区可发），能写的只有 logo / 尾灯两路。
        // 亮度 / 灯效随这两条写下去（0x0100 的 level 与 effect 是 LED 引擎的全局参数）。
        // ⚠️ 必须排在老形态之前：老形态要求 body 里带 addr/r/g/b，界面根本不会给。
        // 三区机型在背光页点了 LOGO / 尾灯那颗 tab 调色也一样走这里：只写点名的那一颗，
        // 键盘三区与另一颗灯一个字节都不碰（改 Logo 不该带跑尾灯，2026-12-04）。
        if (body["zones"] is not JsonArray givenZones || givenZones.Count == 0)
        {
            if (st.Current.ExtraLightAddrs.Count > 0
                && (st.Current.BacklightBrightnessOnly || NamesExtraLight(body)))
                return EcBacklightLightsOnly(st, body, level, effect);

            // 点名了灯珠但这台机器没声明（别的机型的脚本 / 手搓请求）⇒ 明说一句。
            // ⚠️ 不许掉进下面那条"整条灯带"老路径：那会拿 addr 6 去写，改的是键盘。
            if (NamesExtraLight(body))
                return BadRequest("这台机器没有声明 Logo / 尾灯（ec.kb_extra_lights）");
        }

        if (body["zones"] is JsonArray zarr && zarr.Count > 0)
        {
            var zones = new List<(int Addr, int[] Rgb)>();
            foreach (var z in zarr)
            {
                if (z is not JsonObject zo) continue;
                if (Num(zo["addr"]) is not { } addr) continue;
                var rgb = (zo["rgb"] as JsonArray)?.Select(x => (int)(Num(x) ?? 0)).ToArray()
                          ?? [255, 255, 255];
                zones.Add(((int)addr, rgb));
            }
            if (zones.Count == 0) return BadRequest("zones 里没有合法的 {addr, rgb}");

            // 界面日常调色：**只写颜色真的变了的区**（一次单区调色 = 1 条命令 ≈ 46ms，
            // 直接变；写三条会让 EC 重刷三次 LED 引擎，肉眼看到"闪几下"）。
            // `force: true` = 全写：恢复默认 / 全部同色 / 采集探针这类"要绝对对齐"的动作，
            // 以及在别的进程动过灯之后手动刷一遍。
            var force = body["force"] is JsonValue fv && fv.TryGetValue<bool>(out var fb) && fb;

            // 独立灯珠（Logo / 尾灯）：只有机型档案声明了才存在。显式带了颜色就写；
            // force（灯效/亮度变化、恢复默认）则用已存的颜色一起重写，
            // 否则改了 effect/level 后只有键盘变、独立灯珠还停在旧灯效上。
            // ⚠️ 每一路都带上**它自己的**灯效（`logo_effect` / `tail_effect`），
            //    别拿键盘那一档的顶上去 —— 那正是"改 Logo 带动尾灯"的来源。
            var extraBody = new JsonObject();
            var zonesOnly = body["zones_only"] is JsonValue zv && zv.TryGetValue<bool>(out var only) && only;
            foreach (var name in zonesOnly ? Enumerable.Empty<string>() : st.Current.ExtraLightAddrs.Keys)
            {
                if (body[name] is JsonArray given) extraBody[name] = given.DeepClone();
                else if (force && st.Model.Get("backlight", name) is JsonArray saved)
                    extraBody[name] = saved.DeepClone();
                if (extraBody[name] is null) continue;

                if (body[name + "_effect"] is JsonNode reqEff) extraBody[name + "_effect"] = reqEff.DeepClone();
                else if (st.Model.Get("backlight", name + "_effect") is JsonNode savedEff)
                    extraBody[name + "_effect"] = savedEff.DeepClone();
            }

            var res2 = Guarded(() =>
            {
                var z = st.Ec.SetBacklightZones(
                    level, zones, effect, skipUnchanged: !force);
                // 独立灯珠同一条规矩：颜色/档位/灯效没变的**一条都不发**
                //（一次键盘调色原本要连发三条 0x0100，多出来的两条只是在挤 EC 的 LED 握手）。
                st.ApplyExtraLights(extraBody, level, effect, force);
                // 我们自己写了 EC ⇒ 接下来一两拍的亮度变化不认成 FN 键（见 BacklightLevelWatch）
                st.MarkBacklightEcWrite();
                return z;
            }, out var zout);
            if (OkOf(zout))
            {
                // ⚠️ 重建 zones 的规矩（两个坑都踩过）：
                //   ① **保留 name**（A/B/C）—— 旧实现每下发一次颜色就丢掉 name；
                //   ② **以旧表打底**，只改请求里点名的地址。以前是"拿请求的 zones 整表重建"，
                //      于是只发一个地址就把三区配置砍成一区 —— 2026-11-14 采集事故是这个症状，
                //      2026-11-15 我自己用探针发单区请求又踩了一次。
                //   合并规则在 BacklightZones.Apply（纯函数，有单测）。
                //   ③ **追加受机型声明的分区数约束**：表已经装满（`caps.kb_zones`）时，
                //      请求里没见过的地址一律忽略 —— 否则一次探针试色就能把三区表撑成五区。
                var old = st.Model.Get("backlight", "zones") as JsonArray;
                st.Model.Set(["backlight", "zones"],
                    BacklightZones.Apply(old, zones, BacklightZones.Sanitize(st.Current.KbZones)));
                if (effect is not null) st.Model.Set(["backlight", "effect"], JsonValue.Create(effect.Value));
                // 独立灯珠的颜色也落盘，才不会被分区表裁剪逻辑当成脏数据清掉
                foreach (var (name, node) in extraBody)
                    st.Model.Set(["backlight", name], node?.DeepClone());
                st.Model.Save();
                // 用户亲自写了一次背光 ⇒ 作废"自动熄灯"的状态与在飞的熄灯/恢复写入
                // （否则下一次有输入时会把用户刚点亮的灯按旧档位再写一遍）
                st.NotifyBacklightUserWrite();
                // 把「用户关灯」标记与跨进程「上次亮度」同步成这次明确选择
                // （自己的写进静默期，采样拍不会替它补记；缺了这笔试就停在旧值）
                st.NoteBacklightUserLevel(level);
                MirrorBacklightProfile(st, body, level);
                // 同一套颜色同步进原厂 LED 注册表：原厂 daemon 开机按那边的值重放灯效，
                // 不镜像的话下一次它启动就把刚调的颜色盖回注册表里的旧色（本机是纯红）。
                st.MirrorOemLedAll(st.LiveBacklightKey());
            }
            return res2;
        }

        var res = Guarded(() =>
        {
            var r = st.Ec.SetBacklight(
                level,
                (int)(Num(body["r"]) ?? 255),
                (int)(Num(body["g"]) ?? 255),
                (int)(Num(body["b"]) ?? 255),
                OptInt(body["addr"]) ?? OptInt(body["brightness"]),
                effect);
            st.MarkBacklightEcWrite();
            return r;
        }, out var bout);

        if (OkOf(bout))
        {
            // 用**返回**里的 rgb：那是钳制后的值，直接存配置才不会把越界值写进去
            if (bout!["rgb"] is JsonArray rgb && rgb.Count == 3)
                st.Model.Set(["backlight", "rgb"], rgb.DeepClone());
            if (effect is not null) st.Model.Set(["backlight", "effect"], JsonValue.Create(effect.Value));
            if (OptInt(body["addr"]) is { } addr) st.Model.Set(["backlight", "addr"], JsonValue.Create(addr));
            st.Model.Save();
            st.NotifyBacklightUserWrite();
            st.NoteBacklightUserLevel(level);
            MirrorBacklightProfile(st, body, level);
            st.MirrorOemLedAll(st.LiveBacklightKey());
        }
        return res;
    }

    /// <summary>
    /// 只写独立灯珠（Logo / 尾灯）的背光下发。
    ///
    /// 两种场景共用：
    ///   · 键盘没有分区、只有灯珠的机型（`caps.kb_zones = 0` + `ec.backlight_mode = brightness`）——
    ///     界面不发 `zones`，亮度只能跟着这两条命令带下去（EC 的 level 是 LED 引擎的全局档位，
    ///     采集实证：写 addr 5 的 0→2 档、`status@20` 跟着变）；
    ///   · 三区机型在背光页点了 LOGO / 尾灯 tab 调色 —— 只动点名的那一颗。
    ///
    /// ⚠️ **点哪一颗只写哪一颗**：灯效是每条 `0x0100` 命令自带的（`dt3d`），以前共用键盘那一份，
    ///    于是"改 Logo 的灯效，尾灯跟着一起变"（2026-12-04 报的 bug）。没点名 = 亮度 / 灯效这类
    ///    全局动作，两颗都按各自的颜色与灯效重发一遍。
    /// ⚠️ 不要退化成"发一条默认地址的整条写"：`addr 6` 只在 NL5 上标定过是整条，
    ///    在别的板子上写它等于赌固件怎么解释。
    /// </summary>
    private static ApiResponse EcBacklightLightsOnly(AppState st, JsonObject body, int level, int? effect)
    {
        var addrs = st.Current.ExtraLightAddrs;

        // 这台机器没有的灯效不要发：界面上不会摆，脚本可能硬塞，
        // 发下去就是"点了没反应"（例如本机没有流光溢彩 7）。
        if (effect is { } wantEff && !st.Current.KbEffects.Contains(wantEff))
            return Ok(new JsonObject
            {
                ["ok"] = false,
                ["error"] = $"本机没有灯效 {wantEff}（支持：{string.Join(" / ", st.Current.KbEffects)}）",
            });
        if (EffectOfLight(body, "logo") is { } le && !st.Current.KbEffects.Contains(le))
            return Ok(new JsonObject { ["ok"] = false, ["error"] = $"Logo 灯没有灯效 {le}" });
        if (EffectOfLight(body, "tail") is { } te && !st.Current.KbEffects.Contains(te))
            return Ok(new JsonObject { ["ok"] = false, ["error"] = $"尾灯没有灯效 {te}" });

        // 点名了哪一颗就只写哪一颗；一颗都没点名（亮度 / 灯效）才两颗都发
        var named = addrs.Keys.Where(n => body[n] is JsonArray).ToList();
        var targets = named.Count > 0 ? named : addrs.Keys.ToList();
        var lightForce = body["force"] is JsonValue lfv && lfv.TryGetValue<bool>(out var lfb) && lfb;

        var extras = new JsonObject();
        foreach (var name in targets)
        {
            if (body[name] is JsonArray given) extras[name] = given.DeepClone();
            else if (st.Model.Get("backlight", name) is JsonArray saved) extras[name] = saved.DeepClone();
            else continue;

            // 这一路自己的灯效：请求给了就用请求的，否则沿用配置里记着的
            // （两处都没有 ⇒ 键不出现，`ApplyExtraLights` 退回键盘那一档，老配置行为不变）
            if (body[name + "_effect"] is JsonNode reqEff) extras[name + "_effect"] = reqEff.DeepClone();
            else if (st.Model.Get("backlight", name + "_effect") is JsonNode savedEff) extras[name + "_effect"] = savedEff.DeepClone();
        }
        if (extras.Count == 0)
            return Ok(new JsonObject
            {
                ["ok"] = false,
                // 不是"配置坏了"，而是 EC 读不回灯的颜色：这一笔要是硬发，
                // 就会拿界面上的预览色（白）改掉用户那颗灯现在的颜色。
                ["error"] = "软件还不知道 Logo / 尾灯现在的颜色（EC 读不回来）："
                            + "先在色盘上给它们各选一次颜色，之后亮度与灯效就能直接下发",
            });

        var res = Guarded(() =>
        {
            st.ApplyExtraLights(extras, level, effect, lightForce);
            st.MarkBacklightEcWrite();
            return new JsonObject
            {
                ["ok"] = true,
                ["level"] = level,
                ["effect"] = effect,
                ["lights"] = new JsonArray(extras
                    .Where(kv => !kv.Key.EndsWith("_effect", StringComparison.Ordinal))
                    .Select(kv => (JsonNode?)JsonValue.Create(kv.Key)).ToArray()),
            };
        }, out var lout);

        if (OkOf(lout))
        {
            // 与分区路径同一套落盘口径：颜色写进 `presets.backlight`，灯效也记上，
            // 否则下次进背光页显示的是旧色 / 旧灯效（EC 读不回颜色）。
            // `logo_effect` / `tail_effect` 也走这里（键名带后缀），只动被点名的那些。
            foreach (var (name, node) in extras)
                st.Model.Set(["backlight", name], node?.DeepClone());
            if (effect is not null) st.Model.Set(["backlight", "effect"], JsonValue.Create(effect.Value));
            st.Model.Save();
            st.NotifyBacklightUserWrite();
            st.NoteBacklightUserLevel(level);
            MirrorBacklightProfile(st, body, level);
            // ⚠️ 无分区机型内部会直接返回（见 AppState.BacklightFollow.MirrorOemLedAll）：
            //    那套注册表键是 NL5 那代原厂程序的存档格式，不替别的板子猜。
            st.MirrorOemLedAll(st.LiveBacklightKey());
        }
        return res;
    }

    /// <summary>请求里点名了哪颗独立灯珠（`logo` / `tail` 数组，或它们的灯效键）。</summary>
    private static bool NamesExtraLight(JsonObject body)
        => body["logo"] is JsonArray || body["tail"] is JsonArray
           || body["logo_effect"] is not null || body["tail_effect"] is not null;

    /// <summary>请求里某颗灯的灯效码（没有 / 不是数字 ⇒ null）。</summary>
    private static int? EffectOfLight(JsonObject body, string name)
        => Num(body[name + "_effect"]) is { } v ? (int)Math.Clamp(Math.Round(v), 0, 15) : null;

    /// <summary>
    /// 只把这一笔改动记进「某一档」的档案 —— **不写 EC、不碰 `presets.backlight`**。
    ///
    /// 键盘上现在是别的档，当场下发就是"改了 A 档却动了当前这盏灯"；这一步只落盘，
    /// 等用户真的切到那一档，按模式重放会把这份档案写到 EC（见 `AppState.ScheduleBacklightApply`）。
    /// 以该档**原有档案打底**，只覆盖请求里点名的项：分区 / 灯效 / 亮度 / 独立灯珠 ——
    /// 否则"只改了个 Logo 颜色"会把这一档的键盘配色抹掉。
    /// </summary>
    private static JsonObject StoreBacklightForModeOnly(AppState st, JsonObject body, string mode,
                                                        int? effect)
    {
        var maxZones = BacklightZones.Sanitize(st.Current.KbZones);
        var existing = BacklightModes.ForMode(st.Model.Presets, mode, maxZones);

        var draft = existing is null ? new JsonObject() : BacklightModes.ToJson(existing);

        // ⚠️ **默认不吃请求里的 level**（2026-11-19）：界面亮度滑块的值来自 EC，也就是
        //    "键盘上现在这一档有多亮"，跟被编辑的那一档无关。以前照抄进来，在「办公」tab 上
        //    只调了个颜色就把办公档的亮度记忆改成了当前这档的亮度 —— 切回办公时亮度就"自己变"。
        //    那一档还没档案时，用它出生时的键盘亮度做初值（读不到就 100%）。
        //
        //    例外：界面在**非当前档**的 tab 上把滑块显示成"这一档档案里记的亮度"，用户拖它
        //    就是对这一档的明确设定 ⇒ 请求带 `level_explicit: true` 时才采信 body.level
        //    （不带的话仍是上面那条防串档规则）。
        var explicitLevel = body["level_explicit"] is JsonValue lev
                            && lev.TryGetValue<bool>(out var levb) && levb;
        if (BacklightModes.DraftLevel(
                explicitLevel,
                OptRoundInt(body["level"]),
                existing is not null,
                st.EcBacklightLevelNow()) is { } draftLevel)
            draft["level"] = draftLevel;
        if (effect is { } eff) draft["effect"] = Math.Clamp(eff, 0, 15);

        if (body["zones"] is JsonArray zarr && zarr.Count > 0)
        {
            // ⚠️ 与 live 路径同一套规则：**以该档原有分区表打底，只覆盖请求点名的地址**。
            //    旧写法 `draft["zones"] = zarr.DeepClone()` 会整表替换 —— 在别的档只改一个区，
            //    这一档的三区就被砍成一区；切过去时其余区还留着上一档颜色（混色），
            //    而且以后每次切到这档都这样。
            var incoming = new List<(int Addr, int[] Rgb)>();
            foreach (var z in zarr)
            {
                if (z is not JsonObject zo || Num(zo["addr"]) is not { } za) continue;
                var rgb = (zo["rgb"] as JsonArray)?.Select(x => (int)(Num(x) ?? 255)).ToArray()
                          ?? [255, 255, 255];
                incoming.Add(((int)za, rgb));
            }
            if (incoming.Count > 0)
                draft["zones"] = BacklightZones.Apply(draft["zones"] as JsonArray, incoming, maxZones);
        }
        else if (Num(body["addr"]) is { } addr && Num(body["r"]) is { } r
                 && Num(body["g"]) is { } g && Num(body["b"]) is { } b)
            // 老形态（整条灯带单色）：一条分区也算档案
            draft["zones"] = new JsonArray(new JsonObject
            {
                ["addr"] = (int)addr,
                ["rgb"] = new JsonArray((int)r, (int)g, (int)b),
            });

        // 独立灯珠：带了就换，没带就保留这一档原来的（解析会沿用 draft 里的旧值）
        // 灯效同理，`logo_effect` / `tail_effect` 各自独立
        foreach (var name in st.Current.ExtraLightAddrs.Keys)
        {
            if (body[name] is JsonArray given) draft[name] = given.DeepClone();
            if (body[name + "_effect"] is JsonNode givenEff) draft[name + "_effect"] = givenEff.DeepClone();
        }

        var profile = BacklightModes.Parse(draft, maxZones);
        if (profile is null)
            return new JsonObject
            {
                ["ok"] = false,
                ["mode"] = mode,
                // 三区机型是"还没有分区地址"，无分区机型是"还没有灯的颜色" —— 一句话覆盖两种
                ["error"] = "这一档还没有配色信息，先在色盘上给它选一次颜色再存",
            };

        st.WriteProfileForMode(mode, profile);
        // 只记档案也要同步原厂那一档的键：否则 daemon 用旧值重放这一档时，
        // 用户在这个 tab 里设的颜色从来没出现在键盘上过。LEDModule 不动（现在显示的不是它）。
        st.MirrorOemLed(mode, setModule: false);

        Console.WriteLine($"[light] 背光页在「{BacklightModes.Label(mode)}」档调色（系统现在不在这一档）："
                          + "只记进这一档的档案，不下发键盘");

        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = mode,
            ["stored"] = mode,
            ["deferred"] = true,
            ["level"] = profile.Level,
            ["effect"] = profile.Effect,
        };
    }

    /// <summary>
    /// 把这次下发的背光**记进「某一档」的档案**（`presets.perf.modes[档].light`）。
    ///
    /// 按模式是常驻行为，每次有效下发都要记。目标档位的判定：
    ///   · 请求里带 `mode`（背光页切到某个档的 tab 在调色）⇒ 就记那一档；
    ///   · 没带（FN 热键 / 托盘 / 老接口）⇒ 记当前系统模式那一档（= 键盘上正在显示的这套）。
    ///
    /// 这样用户在「办公」档的页面里调色、而系统正在跑游戏档时，改的是**办公档的记忆**，
    /// 不会被下一次切档覆盖掉。读取用的是刚写进 `presets.backlight` 的整张分区表
    /// （不是请求里那几个地址）—— EC 里三个区现在就是这个样子。
    /// </summary>
    private static void MirrorBacklightProfile(AppState st, JsonObject body, int level)
    {
        // ⚠️ 没带 `mode` 时记的是**键盘上正在显示的那一套**（`LiveBacklightKey` = 过 ReplayKey），
        //    不是系统档：接管开着时系统档是 game、键盘上显示的是 custom，记进 game 会让
        //    "刚调的颜色"落进一个没在用的档案，而紧接着的 `MirrorOemLedAll` 又把 LEDModule
        //    指到 custom ⇒ daemon 下次重放的是 custom 的旧色，用户刚调的颜色白调。
        var mode = BacklightModes.Key(Str(body["mode"])) ?? st.LiveBacklightKey() ?? st.CurrentPerfKey();
        st.StoreProfileForMode(mode, level);
    }

    /// <summary>「自定义接管」开关（`body: {"on": true}`）。语义见 AppState.SetBacklightCustomOverride。</summary>
    private static ApiResponse BacklightCustomOverride(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (body["on"] is not JsonValue v || !v.TryGetValue<bool>(out var on))
            return BadRequest("缺少 on（true / false）");

        return Ok(st.SetBacklightCustomOverride(on));
    }

    /// <summary>
    /// 某一档的**自动熄灭策略**（`body: {"mode":"office","minutes":5,"on_lock":false}`）。
    ///
    /// 跟着四套灯效档案走：写进 `perf.modes[档].light` 的 `auto_off_min` / `auto_off_on_lock`，
    /// **不写 EC**（它只是策略，真正的熄灯由采样拍里的状态机做）。`mode` 缺省 = 当前这一档。
    /// 写别的档不影响现在的行为；写当前这一档才会立刻按新策略走（灯正黑着而改成"不熄"时当场恢复）。
    /// </summary>
    private static ApiResponse BacklightAutoOff(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (OptRoundInt(body["minutes"]) is not { } minutes)
            return BadRequest("缺少或非法 minutes（0 = 不自动熄灭）");

        var onLock = body["on_lock"] is JsonNode n && Device.Truthy(n);
        return Ok(st.SetAutoOffForMode(Str(body["mode"]), minutes, onLock));
    }

    /// <summary>性能模式（高危，需先 arm；写成功记 `presets.perf.last_mode`）。</summary>
    private static ApiResponse EcPerf(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        // ⚠️ 缺 mode 曾经被当成 0，再由边界表夹到 1（办公）—— 一个畸形请求就真的切了档，
        //    还把 `last_mode` 记成"用户选了办公"。缺参数必须当场拒。
        if (OptRoundInt(body["mode"]) is not { } mode)
            return BadRequest("缺少或非法 mode（1=办公 / 2=游戏 / 3=狂暴）");

        var r = Guarded(() => st.Ec.SetPerfMode(mode), out var pout);

        // ⚠️ 落 `last_mode` 要用**返回里的 apmd**，不能拿 `mode` 去翻档位键：
        //    `mode` 是界面索引（1/2/3），而 APMD 的三档值是 0/1/2 —— 混用会整体错位一档
        //    （切「游戏」记成 office，切「狂暴」记成 game）。2026-10-31 实测抓到。
        // ⚠️ 取值走 Num()（按 JSON 数字解析），别用 `TryGetValue<uint>`：EcHal 塞进去的是
        //    **int**，JsonValue 的强类型读取不做有符号→无符号转换，会静默 false（同一天踩过）。
        if (OkOf(pout) && Num(pout?["apmd"]) is { } apmd
            && st.Ec.PerfModeKey((uint)apmd).Key is { } key)
        {
            // APMD 不跨重启保持 ⇒ last_mode 只由**用户动作**更新（这里就是）。
            // ⚠️ 开机固定按它重放一次 APMD（见 AppState.PowerMode.RestoreLastModeOnBoot）。
            //    所以自动切档一律不许写它 —— 否则下次开机恢复的是自动切过去的档，
            //    不是用户自己选的那一档。
            st.Model.Set(["perf", "last_mode"], JsonValue.Create(key));
            st.Model.Save();
        }
        return r;
    }

    /// <summary>显卡模式（高危，需先 arm；写组 0xFB00，**重启后生效**）。</summary>
    private static ApiResponse EcGfx(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        // 同上：缺 mode 会被夹成 1（混合输出）并写进 EC —— 而那要重启才生效，
        // 用户只会觉得"我就发了个空请求，重启后显卡模式变了"。
        if (Num(body["mode"]) is not { } gfx) return BadRequest("缺少 mode（1=混合 / 2=独显直连 / 3=集显）");
        // 越界/小数同样拒绝：以前交给 Bounds.Clamp，0/9 会被改成 1/3 真写进 EC（重启后生效）。
        if (gfx != Math.Round(gfx) || gfx is < 1 or > 3)
            return BadRequest("mode 只接受整数 1（混合）/ 2（独显直连）/ 3（集显）");

        // ⚠️ 放行规则见 `GfxModePolicy.Writable`：已验证机型只认档案声明的档位；
        //    未适配机型三档全放（风险门是界面上的勾选确认）。
        //    ⚠️ 不能拿 0x0203 的写后回读当"固件认不认"的证据：那条命令读的是 SAPD
        //    （上次开机生效的模式），GFXT 写入要重启才由固件应用 —— 写完立刻读回，
        //    读到的必然是旧档位，会把刚写入的档误判成 rejected（见 EcHal.ReadGfxProbe）。
        var allowed = AllowedGfxModes(st);
        if (!allowed.Contains((int)gfx))
            return BadRequest(!Device.Truthy(st.Current.Caps()["gfx_switch"])
                ? "本机型档案没有声明 0x0203 显卡模式命令，已拒绝写入"
                : allowed.Count == 0
                    ? "本机型档案没有声明任何显卡模式，已拒绝写入（写错档位可能导致黑屏、需刷 BIOS）"
                    : $"本机型只支持显卡模式 {string.Join("/", allowed)}，已拒绝写入 {(int)gfx}");

        // 写前的提示（外接屏 / GPU 占用 / 电池）：**只提示不拦截** —— 多屏用户切模式是
        // 正常需求，硬拦会把一个正常功能变成"没人能用"。随响应带回，界面写在确认弹窗里。
        var warnings = st.GfxPreflightWarnings((int)gfx);

        var resp = Guarded(() => st.Ec.SetGfxMode((int)gfx), out var result);
        if (resp.Status != 200) return resp;                       // 403：闸没开 / 没授权
        if (result is null) return resp;

        // 写成功即结束：GFXT 的值要重启才生效，此刻没有任何运行时证据能证明
        // "固件接受/不接受这一档"，所以不记账 accepted/rejected（见上方 0x0203 说明）。
        // 未适配机型的勾选门按**机器**记：用户勾过、这次也真的写进去了 ⇒ 以后这台不再问。
        // ⚠️ 只有写成功才记，取消 / 失败都不记 —— 勾选框是"承认风险"，不是"点过就算"。
        var didWrite = result["ok"] is JsonValue ok && ok.TryGetValue<bool>(out var wrote) && wrote;

        if (didWrite && !st.Current.Verified)
        {
            try { st.GfxMemo?.Acknowledge(st.MachineKey); }
            catch { /* 备忘坏了不影响本次写入结论 */ }
        }

        // 写成功才记账：下次开机读 SAPD 验证这一档到底有没有生效（失败还记账会误报）。
        if (didWrite) st.RecordGfxSwitch((int)gfx);

        if (warnings.Count == 0) return resp;

        // 把提示并进回包（界面弹窗要用）。重新序列化一次是值得的：这些是"用户此刻看不见、
        // 但重启后会发生"的事，只写进日志等于没说。
        result["warnings"] = new JsonArray(warnings.Select(w => (JsonNode?)w).ToArray());
        return Ok(result);
    }

    /// <summary>
    /// 本机放行的显卡模式：档案声明的 ∪ （未适配机型的三档），再摘掉备忘里标成 rejected 的档。
    /// ⚠️ 备忘里的 accepted/rejected 目前没有运行时写入方：0x0203 读的是上次开机的 SAPD，
    ///    写完 GFXT 立刻回读只会读到旧值，不能拿来记账（见 EcHal.ReadGfxProbe）。
    ///    判定本身见 <see cref="GfxModePolicy"/>，备忘结构见 <see cref="GfxModeMemo"/>。
    /// </summary>
    private static List<int> AllowedGfxModes(AppState st)
    {
        var caps = st.Current.Caps();
        var declared = caps["gfx_modes"] is JsonArray arr
            ? arr.Select(x => x is JsonValue v && v.TryGetValue<int>(out var m) ? m : 0)
                 .Where(m => m is >= 1 and <= 3).Distinct().ToList()
            : [];

        return GfxModePolicy.Writable(
            declared,
            st.Current.Verified,
            st.GfxMemo?.Accepted(st.MachineKey),
            st.GfxMemo?.Rejected(st.MachineKey),
            hasCommand: Device.Truthy(caps["gfx_switch"]));
    }

    /// <summary>逆向调试：下发任意参数命令，看 EC 真实回包。</summary>
    private static ApiResponse EcRaw(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        // ⚠️ 必须卡范围与整数性：`(ushort)66053` 会静默回绕成 0x0205（风扇写），
        //    `768.9` 会静默截断成 768 —— arm / 下发的都不是请求里那条命令。
        if (!JsonNumbers.TryUInt16(body["sub"], out var sub))
            return BadRequest("非法 sub（0~65535 的整数）");

        var args = new uint[8];
        if (body["args"] is JsonArray arr)
            for (var i = 0; i < 8 && i < arr.Count; i++)
            {
                // ⚠️ 不校验范围就 `(uint)` 强转：-1 会静默变成 0xFFFFFFFF，2^32+5 变回 5 ——
                //    下达的就不是请求里那个数（2026-12-06 审查 B10）。
                if (Num(arr[i]) is not { } v)
                    return BadRequest($"args[{i}] 不是数字");
                if (v != Math.Floor(v) || v is < 0 or > uint.MaxValue)
                    return BadRequest($"args[{i}] 必须是 0~{uint.MaxValue} 的整数，收到 {arr[i]?.ToJsonString()}");
                args[i] = (uint)v;
            }

        ushort? overrideGroup = null;
        if (body["group"] is not null)
        {
            if (!JsonNumbers.TryUInt16(body["group"], out var groupCode))
                return BadRequest("非法 group（0~65535 的整数）");
            overrideGroup = groupCode;
        }
        var gap = Num(body["gap"]);
        // gap 最终会变成 GmWmi.Throttle 里的 Thread.Sleep 秒数，而 HTTP handler 是同步执行的
        // （没有超时）：不设上界时，一个带令牌的请求就能把工作线程挂住任意时长，
        // 连优雅退出都要等它醒来。采集探针实测最大只用 50 ms，这里给 5 秒上限留足余量。
        if (gap is { } gapValue) gap = Math.Clamp(gapValue, 0, 5);

        // 方向：**显式 `read: true|false` 优先**（2026-11-22 加），否则按组号 / 档案只读表推。
        //
        // 为什么必须有这个开关：`0x0100`（键盘背光）**不在**档案 `read_only` 里 —— 它本来就是
        // 可写命令。于是 `{"sub":256}` 会被当成**写**，参数全 0 = 地址 0 / 全黑 / 亮度 0，
        // 一发就把键盘灯关掉（我 2026-11-22 就这么把自己的灯灭了，还以为是"读回全 0"）。
        // 光看回包看不出区别，因为写命令的回包本来就是"数据区不变"。
        var explicitRead = body["read"] is JsonValue rv && rv.TryGetValue<bool>(out var rb) ? rb : (bool?)null;
        var readGroup = st.Ec.Spec.ReadGroup;

        // ⚠️ `read:true` + 非读组 = "标着读、实际发写帧"：方向标记会骗过守卫，
        //    组号却决定 EC 真干什么（2026-12-06 审查 S1）。这种自相矛盾的组合一律拒绝，
        //    不要指望下游去猜调用方到底想读还是想写。
        if (explicitRead == true && overrideGroup is { } og && og != readGroup)
            return BadRequest(
                $"read:true 与 group=0x{og:X4} 矛盾：读命令只能用读组 0x{readGroup:X4}。"
                + "要发写帧请去掉 read:true（守卫会按写操作校验）。");

        var isRead = explicitRead
                     ?? (overrideGroup is { } g
                         ? g == readGroup
                         : st.Ec.Spec.ReadOnly.Contains(sub));

        // ⚠️ 读方向必须过 `EcReadGuard`（2026-12-10 审查）。这个调试口能指定**任意** sub，
        //    而 `0x0400` 是"连读都不读"的 EC RAM 测试区、`0x0207` 在没被证明三风扇的机器上
        //    不是回空帧而是让整条 ACPI EC 事务链一起等超时（现场：采集一开始就读不到，
        //    之后关机要长按电源键、拔电 30 秒）。采集 / 报告 / 采样那几条路都过了这道门，
        //    调试口不能是唯一的例外 —— 它对 127.0.0.1 上所有拿到令牌的进程都开着。
        if (isRead && !EcReadGuard.Allowed(sub, st.Current.SysChannelAllowed))
            return BadRequest(
                sub == EcReadGuard.Forbidden
                    ? $"0x{sub:X4} 是 EC RAM 测试区：连读都不读，调试口也不例外。"
                    : $"0x{sub:X4}（SYS 第三路）只发给验证过有三风扇的机器；"
                      + "这台机器的档案没有证明这一点。");

        // 背光命令的"空参数写"一律拒绝：那是关灯，不是查询。
        if (!isRead && sub == 0x0100 && args.All(x => x == 0))
            return BadRequest(
                "0x0100 参数全 0 = 写入地址 0 / 全黑 / 亮度 0（= 直接关灯），拒绝下发。"
                + "调色用 /api/ec/backlight；真想读这一条请显式带 read:true（该命令读组行为未验证）。");

        // 槽位按名字填，字节槽越界会抛（旧实现是静默截断成 (byte)v）
        EcArgs parsed;
        try
        {
            parsed = EcArgs.FromSequence(args);
        }
        catch (ArgumentException e)
        {
            return BadRequest(e.Message);
        }

        // 0x0205 的每个 UFA 槽是**百分比**（1~100），255 = 忽略该路。
        // 越界值必须挡在调试口：2026-12-03 真机实测写 200/200 时，EC 把第二路
        // 截断成 0，那一路风扇直接停转（另一路仍满转），而回包 DAT3 只是安静地
        // 变成 0，看不出「这是被截断的」。业务口（SetFans）本来就有 100 钳制，
        // 这条闸只补调试口。
        // 另外强制三槽都写全：省略的槽等于 0，也就是停转，不该被当成「不动它」。
        if (!isRead && sub == 0x0205)
        {
            foreach (var slot in st.Ec.Spec.FanSlots.Take(3))
            {
                var v = parsed.Get(slot);
                if (v != 0xFF && (v == 0 || v > 100))
                    return BadRequest(
                        $"0x0205 的 {slot} 槽是百分比：只接受 1~100，或 255 = 忽略该路，收到 {v}。"
                        + "越界值会被 EC 截断成 0（实测 200 会让那一路风扇停转），"
                        + "省略的槽同样是 0；要改一路就把其余几路显式写 255。");
            }
        }

        var command = new EcCommand(
            sub,
            isRead ? EcDirection.Read : EcDirection.Write,
            parsed,
            overrideGroup);

        return Guarded(() => st.Ec.Raw(command, gap), out _);
    }

    // ================================================================ 风扇曲线配置

    /// <summary>
    /// `body: {source, curve, bind_mode, temp_wall, mode_curves, mode, fixed_mode}`。
    ///
    /// ⚠️ 校验失败一律回 **200 + ok:false**（与早先实现一致），不是 400 ——
    ///    这是"业务拒绝"（曲线格式不对），不是"请求形状不对"。
    ///    界面据此弹"保存失败 + 原因"。
    /// </summary>
    private static ApiResponse FanConfig(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        if (!TryCurve(body["curve"], out var curve, out var cerr))
            return Ok(FailObj("曲线格式错误：" + cerr));

        // 2026-10-23 起按原厂拆成 CPU / GPU 两条曲线（见 FanCurveEngine 顶部注释）
        if (!TryCurve(body["curve_cpu"], out var curveCpu, out var cerrCpu))
            return Ok(FailObj("CPU 曲线格式错误：" + cerrCpu));
        if (!TryCurve(body["curve_gpu"], out var curveGpu, out var cerrGpu))
            return Ok(FailObj("GPU 曲线格式错误：" + cerrGpu));

        // 第三路（SYS）：空数组是**有语义**的 —— "这一路交回 EcHal 的兜底"，
        // 引擎据此删掉 curve_sys。所以必须分清「没带这个键」和「显式给了 []」：
        // TryCurve 对两者都返回空列表，直接传进去会让每次保存 CPU 曲线都顺手删掉 SYS 曲线。
        List<CurvePoint>? curveSys = null;
        if (body["curve_sys"] is not null)
        {
            if (!TryCurve(body["curve_sys"], out var parsedSys, out var cerrSys))
                return Ok(FailObj("SYS 曲线格式错误：" + cerrSys));
            curveSys = parsedSys;
        }

        Dictionary<string, IReadOnlyList<CurvePoint>>? mcs = null;
        if (body["mode_curves"] is { } mcn)
        {
            if (mcn is not JsonObject mo) return Ok(FailObj("mode_curves 必须是对象"));
            mcs = new Dictionary<string, IReadOnlyList<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in mo)
            {
                if (!TryCurve(v, out var cp, out var e2))
                    return Ok(FailObj($"{k} 曲线格式错误：{e2}"));
                mcs[k] = cp;
            }
        }

        Dictionary<string, IReadOnlyList<CurvePoint>>? mcsCpu = null;
        if (body["mode_curves_cpu"] is { } mcnCpu)
        {
            if (mcnCpu is not JsonObject moCpu) return Ok(FailObj("mode_curves_cpu 必须是对象"));
            mcsCpu = new Dictionary<string, IReadOnlyList<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in moCpu)
            {
                if (!TryCurve(v, out var cp, out var e2))
                    return Ok(FailObj($"{k} CPU 曲线格式错误：" + e2));
                mcsCpu[k] = cp;
            }
        }

        Dictionary<string, IReadOnlyList<CurvePoint>>? mcsGpu = null;
        if (body["mode_curves_gpu"] is { } mcnGpu)
        {
            if (mcnGpu is not JsonObject moGpu) return Ok(FailObj("mode_curves_gpu 必须是对象"));
            mcsGpu = new Dictionary<string, IReadOnlyList<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in moGpu)
            {
                if (!TryCurve(v, out var cp, out var e2))
                    return Ok(FailObj($"{k} GPU 曲线格式错误：" + e2));
                mcsGpu[k] = cp;
            }
        }

        Dictionary<string, IReadOnlyList<CurvePoint>>? mcsSys = null;
        if (body["mode_curves_sys"] is { } mcnSys)
        {
            if (mcnSys is not JsonObject moSys) return Ok(FailObj("mode_curves_sys 必须是对象"));
            mcsSys = new Dictionary<string, IReadOnlyList<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in moSys)
            {
                if (!TryCurve(v, out var cp, out var e2))
                    return Ok(FailObj($"{k} SYS 曲线格式错误：" + e2));
                mcsSys[k] = cp;
            }
        }

        var result = st.Fan.Update(
            source: Str(body["source"]),
            curve: curve,
            curveCpu: curveCpu,
            curveGpu: curveGpu,
            curveSys: curveSys,
            bindMode: body["bind_mode"] is JsonValue bv && bv.TryGetValue<bool>(out var bb) ? bb : null,
            tempWall: Num(body["temp_wall"]),
            modeCurves: mcs,
            modeCurvesCpu: mcsCpu,
            modeCurvesGpu: mcsGpu,
            modeCurvesSys: mcsSys,
            mode: Str(body["mode"]),
            fixedMode: Str(body["fixed_mode"]),
            // 界面松手那次保存带 true：曲线立刻生效，不等 6 秒节流（拖动途中不带）
            applyNow: body["apply_now"] is JsonValue av && av.TryGetValue<bool>(out var an) && an);

        return Ok(result);
    }

    /// <summary>取某档位曲线给界面编辑（只读：不碰全局 curve、不写 EC）。</summary>
    private static ApiResponse FanModeCurve(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        return Ok(st.Fan.EditCurve(Str(body["mode"])));
    }

    /// <summary>
    /// 解析 `[{t, d}, …]`。**严格**：任一点不是 {t,d} 数字就整体拒绝 ——
    /// 曲线形状错一个点，插值就会在那一档跳到错误的转速。
    /// </summary>
    private static bool TryCurve(JsonNode? n, out List<CurvePoint> pts, out string? error)
    {
        pts = [];
        error = null;
        if (n is null) return true;                 // 没给 = 不改这一项

        if (n is not JsonArray arr)
        {
            error = "曲线必须是 {t, d} 对象数组";
            return false;
        }

        foreach (var it in arr)
        {
            if (it is not JsonObject o || Num(o["t"]) is not { } t || Num(o["d"]) is not { } d)
            {
                error = "曲线点必须是 {t, d} 对象";
                return false;
            }
            pts.Add(new CurvePoint(t, (int)Math.Round(d, MidpointRounding.ToEven)));
        }
        return true;
    }

    private static JsonObject FailObj(string error) => new() { ["ok"] = false, ["error"] = error };

    /// <summary>`body: {autostart? start_mode? theme? osd? ec_enabled? vendor_*?}`（界面每次只发一个键）。</summary>
    private static ApiResponse SetAppSettings(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        return Ok(st.SetAppSettings(body));
    }

    /// <summary>在资源管理器里打开日志目录（报障时把文件拖出来发人）。只开目录，不删不改。</summary>
    private static ApiResponse AppLogOpen(AppState st)
    {
        try
        {
            var dir = st.LogDirectory;
            Directory.CreateDirectory(dir);
            // UseShellExecute：交给外壳按"目录"处理，别自己拼 explorer.exe 参数
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dir)
            {
                UseShellExecute = true,
            });
            return Ok(new JsonObject { ["ok"] = true, ["dir"] = dir });
        }
        catch (Exception e)
        {
            return Ok(new JsonObject { ["ok"] = false, ["error"] = "打开日志目录失败：" + e.Message });
        }
    }

    /// <summary>
    /// `POST /api/app/log/clear`：清日志，**可选**顺带清采集包 / 机型档案。
    ///
    /// `body: {"packs": false, "profiles": false}` —— 缺省 / 非 true 都只清日志
    /// （默认绝不能动采集包与档案）。
    /// 两者都比日志"重"：采集包是要发给作者的交付物，档案删掉就没有本机采出来的
    /// 温度/转速偏移了（要重启才回落内置档案）。
    /// </summary>
    private static ApiResponse LogClear(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        var profiles = Flag(body, "profiles");
        var packs = Flag(body, "packs");
        return Ok(st.ClearLogs(profiles, packs));
    }

    /// <summary>body 里某个键是不是**明确的 true**（缺省 / 别的类型一律当 false）。</summary>
    private static bool Flag(JsonObject body, string key)
        => body[key] is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>
    /// `POST /api/app/machine-report`：导出「机型适配报告」，或（`adopt:true`）做一次
    /// 「一键机型档案采集」—— 采一段时间的 EC 帧、自动标定偏移、**验证性能档/背光的写入**、
    /// 把档案写进本机用户档案目录。
    ///
    /// `body: {"save": true, "adopt": false, "probe": false, "seconds": 20, "observe": 0}`
    ///   · save=false   只把全文放进响应（界面复制到剪贴板用）；
    ///   · adopt=true   额外采样并把 `devices/&lt;id&gt;.json` 落到用户档案目录（默认 20 秒）；
    ///   · probe=true   额外做**写入验证**（性能档 APMD 与键盘背光，写后读回、写完恢复），
    ///                  默认 **false** —— 缺省值绝不能是"会往 EC 写"的那个（见下）；
    ///   · observe      观察原厂写命令的窗口（秒，0 = 不观察）：写验证之后暂停风扇曲线、
    ///                  高频只读抓原厂控制中心真实下发的 0xFB00 写命令。期间界面按"引导步骤"
    ///                  让用户在原厂里操作、每步点一次，程序按标记切窗把语义绑上并补 caps
    ///                  （见 `AdoptGuide`）；标记与逐段结论都会写进采集包的 observation 段；
    ///   · seconds      采样窗口（6~30 秒），只在 adopt 时有效。
    ///
    /// ⚠️ 2026-11-22 起**没有 `gfx` 字段了**：显卡模式程序验不了（切换要重启），原来靠
    ///    用户回答"原厂里有没有"来开 `caps.gfx_switch`，等于拿回答当证据 —— 现在按默认
    ///    能切处理（读数仍进包的 `gfx_probe` 段当佐证）。旧脚本多传一个 `gfx` 会被忽略。
    ///
    /// ⚠️ `probe` 缺省为 false 是刻意的：这条接口自称"只读采集"很久了，外部脚本/旧界面
    ///    都在用它。默认改成写会变成"我没点过任何东西，它自己动了硬件"。界面上的完整采集
    ///    会显式传 true（并且先弹一次确认）。
    /// ⚠️ 这是**慢**请求（报告 1~2 s + 采样 20 s + 写验证约 5 s），调用方必须放后台线程。
    ///    采到一半失败一律回 `ok:true` + 文本里的「采集说明」，让人仍然能提交拿到的那部分。
    /// </summary>
    private static ApiResponse ExportMachineReport(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        // 只有明确写 false 才不落盘：坏 JSON / 缺字段都按"要存文件"处理（用户点的是导出）
        var save = !(body["save"] is JsonValue sv
                     && sv.TryGetValue<bool>(out var b) && !b);

        var adopt = body["adopt"] is JsonValue av && av.TryGetValue<bool>(out var ab) && ab;
        if (!adopt)
        {
            // ⚠️ 纯报告也要躲开采集窗口（2026-12-10 审查）：它同样按档案通读一遍 EC 读命令。
            //    采集的前提是"这段时间只有我们在动 EC"——一份并发的报告既会把外部读插进
            //    观察窗（原厂写命令的抓包因此对不上号），也会把 `0x0207` 发到未验证的机器上。
            //    这里不占 `_adoptBusy`（报告本身不改档案状态），只挡不抢。
            if (st.Adopting || st.Observing)
                return Conflict("采集/观察正在进行：这一轮结束前不出报告（约 40 秒；带引导时更久）");
            return Report(() => st.ExportMachineReport(save), save);
        }

        var probe = body["probe"] is JsonValue pv && pv.TryGetValue<bool>(out var pb) && pb;
        var seconds = (int)Math.Round(Num(body["seconds"]) ?? MachineAdopt.DefaultSeconds);
        var observe = (int)Math.Round(Num(body["observe"]) ?? 0);

        // 同一时刻只允许一轮采集：整条链的状态（引导会话、写窗口、风扇曲线、负载线程）
        // 都是进程级单例，重叠会互相踩 —— 详见 AppState.Adopting 的注释。
        // 界面那层也有一个 busy 标志，但那只挡界面自己；脚本并发打进来要靠这里。
        if (!st.BeginAdopt())
            return Conflict("已经在采集了：等这一轮跑完（约 40 秒；带引导时更久）再来");
        try
        {
            return Report(() => st.ExportMachineProfile(seconds, probe, observe), save);
        }
        finally
        {
            st.EndAdopt();
        }
    }

    /// <summary>
    /// 采集/报告失败必须**变成一条能读的答复**，不能把连接裸关掉。
    ///
    /// 2026-11-08 真机踩到：某个异常在这里被 `MiniHttpServer` 的 `catch (IOException)`
    /// 当成"客户端断线"吞掉 ⇒ 外面看到的只是 `curl: (52) Empty reply from server`，
    /// 日志里一个字都没有，只能靠猜。报告是用户报障时唯一能寄出来的东西，
    /// 它失败的时刻恰恰是最需要看到原因的时刻。
    /// </summary>
    private static ApiResponse Report(Func<JsonObject> run, bool save)
    {
        try
        {
            return Ok(run());
        }
        catch (Exception e)
        {
            return ApiResponse.Json(
                new JsonObject
                {
                    ["ok"] = false,
                    ["save"] = save,
                    ["error"] = "采集失败：" + e.GetType().Name + "：" + e.Message,
                    // 栈只给最后三帧：够定位，又不至于把 500 响应当日志用
                    ["where"] = string.Join(" ← ", (e.StackTrace ?? "")
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                        .Select(x => x.Trim()).Take(3)),
                }, 500);
        }
    }

    /// <summary>
    /// `POST /api/history/export`：把落盘的历史采样导出成 CSV。
    ///
    /// `body: {"path"?: "...", "from"?: &lt;unix 秒&gt;, "to"?: &lt;unix 秒&gt;}`，整包可空。
    /// 不带 path ⇒ 落在历史目录下 `qcontrol-history-yyyyMMdd-HHmmss.csv`（脚本 / 命令行用）。
    /// 导出的是**文件**而不是响应体：保留期最长 7 天、十几万行，塞进 JSON 谁都不好处理。
    ///
    /// ⚠️ 一行都没有时回 `ok:false` 而不是"成功导出 0 行"：后者会在用户的文档目录里
    ///    留下一个只有表头的文件，第二天他会以为数据丢了。
    /// </summary>
    private static ApiResponse HistoryExport(ApiRequest req)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        var from = Num(body["from"]);
        var to = Num(body["to"]);
        if (from is { } lo && to is { } hi && lo > hi) return BadRequest("from 必须早于 to");

        var path = Str(body["path"]);

        // ⚠️ 「自由选路径」只在**界面进程内**放行（另存为对话框由用户自己点、他自己担责）。
        //    HTTP 口本机任何进程都能打，而本进程是管理员 —— 拿它写任意路径等于
        //    把"以管理员身份覆写任意文件"直接敞开（2026-12-06 审查 S3）。
        //    命令行调用仍然可以导出，只是落点被限制在历史目录内。
        if (path is { Length: > 0 } && !req.InProcess && !WithinHistoryDir(path, out var why))
            return BadRequest(why);

        var r = HistoryStore.Export(path, from, to);

        return Ok(new JsonObject
        {
            ["ok"] = r.Ok,
            ["error"] = r.Ok ? null : r.Error,
            ["file"] = r.File,
            ["rows"] = r.Rows,
            ["bytes"] = r.Bytes,
            // from/to 只在有数据时才有意义；保留三位小数与 t 列同精度
            ["from"] = r.Ok ? Math.Round(r.From, 3) : null,
            ["to"] = r.Ok ? Math.Round(r.To, 3) : null,
        });
    }

    /// <summary>
    /// HTTP 调用的导出落点白名单：历史目录内 + `.csv`。只服务于 <see cref="HistoryExport"/> 的
    /// 非进程内分支 —— 界面的「另存为」走同一方法但带 <c>InProcess</c>，不受这条限制。
    /// </summary>
    private static bool WithinHistoryDir(string path, out string why)
    {
        why = "";
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e)
        {
            why = "导出路径不合法：" + e.Message;
            return false;
        }

        if (!full.EndsWith(".csv", StringComparison.OrdinalIgnoreCase))
        {
            why = "HTTP 导出只接受 .csv 文件（界面「导出」可在保存对话框里选任意位置）";
            return false;
        }

        string root;
        try
        {
            root = Path.GetFullPath(HistoryStore.Dir).TrimEnd(Path.DirectorySeparatorChar)
                   + Path.DirectorySeparatorChar;
        }
        catch (Exception e)
        {
            why = "历史目录解析失败：" + e.Message;
            return false;
        }

        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
        {
            why = $"HTTP 导出只能写到历史目录内（{HistoryStore.Dir}）。"
                  + "要选别的落点请用界面上的「导出 CSV」；命令行可省略 path 用默认文件名。";
            return false;
        }

        // 目录被换成 junction / 符号链接时，规范化后的路径仍"看起来在目录内"，
        // 实际写入会被重定向到别处 —— 这类重定向点一律拒绝。
        // ⚠️ 必须**逐级**查到目标本身（2026-12-07 审查 #4）：只查直接父目录会漏掉
        //   ① 目标文件已存在且本身是指向别处的链接；
        //   ② HistoryStore.Dir 与父目录之间还夹着子目录，其中某一级是联接点/符号链接。
        try
        {
            var rootNode = root.TrimEnd(Path.DirectorySeparatorChar);
            for (var node = full; node is { Length: > 0 }; node = Path.GetDirectoryName(node))
            {
                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(node);
                }
                catch (FileNotFoundException) { /* 还不存在（链上未创建的一级），继续往上 */ continue; }
                catch (DirectoryNotFoundException) { continue; }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    why = "历史目录内出现链接 / 联接点，拒绝按它导出（" + node + "）";
                    return false;
                }

                if (string.Equals(node.TrimEnd(Path.DirectorySeparatorChar), rootNode,
                                  StringComparison.OrdinalIgnoreCase))
                    break;                       // 已经查到历史目录本身，到此为止
            }
        }
        catch (Exception e)
        {
            why = "检查导出目录失败：" + e.Message;
            return false;
        }

        return true;
    }

    // ================================================================ 配置读写    /// <summary>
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

        var r = path.Count == 2 && path[0] == "backlight" && (path[1] is "sync" or "sync_lights")
                && body["value"] is JsonValue link && link.TryGetValue<bool>(out var linked)
            ? st.Model.SetBacklightLink(path[1], linked)
            : st.Model.Set(path, body["value"]);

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
        //    ⇒ 按当前档的原厂墙写回；六路传 0 = 「不偏移」= 不写电压（BIOS 里的偏移原样留着，
        //    不清零也不回写 —— 见 CpuVoltageLimit.ResolveWrite）。只做整棵 reset（只重置 fan 节不该碰 CPU）。
        if (string.IsNullOrEmpty(section))
        {
            try
            {
                // 功耗墙只在**知道固件墙**时才写回（2026-11-29 定）：
                //   固件墙是机器级的一对值（档案 `power.firmware_pl` 或本机开机观测），
                //   不是"每档一对"。不知道就只交回电压（6 个 0 = 不写），并如实说明 ——
                //   猜一个数写进去比不复位更糟，而且用户看不出来。
                var fw = st.FirmwarePl();
                var cpu = QControl.Hal.Sensors.PowerPlans.SetCpuLimit(
                    fw?.Pl1, fw?.Pl2, 0, 0, 0, 0, 0, 0);
                if (fw is null)
                    cpu["wall_reason"] = "本机还没有固件墙的记录（档案没记、也没观测到）："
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

    // ================================================================ GPU 超频

    /// <summary>
    /// `body: {"core": 有效MHz, "mem": 有效MHz}`（两个都可省，省了就不动那一项）。
    ///
    /// 结果里每项分开报 `requested / raw / applied / error` —— 核心成功、显存失败时
    /// `ok:false` 但明细都在，绝不"发了一半还报成功"。写入后一律读回校验，
    /// 读回不一致会明确写"驱动接受但未生效"（被功耗/温度策略钳制时就是这样）。
    /// </summary>
    private static ApiResponse GpuOc(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        return Ok(st.ApplyGpuOc(body));
    }

    /// <summary>
    /// `body: {"enabled": true|false}` —— 「重启后自动应用」开关。
    ///
    /// 只写 `presets.gpu_oc`，**不碰硬件**：打开时记下的是驱动里此刻生效的值，
    /// 真正的写入发生在下次开机 / 唤醒（`AppState.GpuOc.cs` 的 `ReplayGpuOc`）。
    /// 读不到显卡时开不起来（没有值可记）—— 回 `ok:false` + 原因，界面把开关拨回去。
    /// </summary>
    private static ApiResponse GpuOcAuto(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;
        if (body["enabled"] is not JsonValue v || !v.TryGetValue<bool>(out var on))
            return ApiResponse.Json(
                """{"ok":false,"error":"缺少 enabled（true / false）"}""", 400);
        return Ok(st.SetGpuOcAuto(on));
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

    // ================================================================ 重启计划

    /// <summary>
    /// `body: {"seconds": 60, "reason": "切换显卡模式", "mode": 2}`。
    /// `seconds = 0` 表示立刻（系统给的最短倒计时），上限 24 小时。
    ///
    /// 返回的是**计划后**的状态（`planned:true` + `remain`），界面拿它直接画倒计时条。
    /// `shutdown` 非 0 一律如实失败 —— 特别是"权限不足"和"已有其它关机进程"，
    /// 报成功会变成"界面说到点了会重启、机器其实不动"。
    /// </summary>
    private static ApiResponse Reboot(ApiRequest req, AppState st)
    {
        if (!TryBody(req, out var body, out var bad)) return bad!;

        // 缺 seconds 时给 60 秒：和界面默认一致，且留出"看到弹窗还能取消"的余量。
        // ⚠️ 必须**先按 double 判范围、再转 int**（2026-11-23 审查发现）：
        //    `(int)1e10` 在 x64 上溢出成 int.MinValue，再被 Clamp(0, 86400) 变成 0
        //    ⇒ `shutdown /r /t 0` 当场重启。把毫秒/时间戳当秒传是最常见的错法。
        var raw = Num(body["seconds"]) ?? 60;
        if (double.IsNaN(raw) || raw < 0 || raw > 86400)
            return BadRequest("seconds 必须是 0~86400 的秒数（0 = 立刻重启；不要传毫秒或时间戳）");
        var seconds = (int)Math.Round(raw);
        var reason = Str(body["reason"]) ?? "";
        var mode = Str(body["mode"]) ?? (Num(body["mode"]) is { } m ? m.ToString(CultureInfo.InvariantCulture) : null);

        return Ok(st.PlanReboot(seconds, reason, mode));
    }

    // ================================================================ 退出

    /// <summary>
    /// 先把风扇交回 EC 固件再退（`Stop(release:true)` → `EcHal.ReleaseToEc`：
    /// `0x0206=0` 清接管标志 + 三路 UFA=`0xFF`）。直接杀进程会让 EC 一直按最后的 UFA 转。
    ///
    /// ⚠️ 交回失败时**不许照样退**（2026-12-09）：进程一没，EC 就一直按最后一次 UFA 转，
    /// 没有任何东西能再把它救回来 —— 正是"强杀跳过 on_quit"那一类事故。先重试三轮
    /// （原厂刚退出、通道抖一下都能救回来）；仍然失败就**留下来**并把曲线重新接上，
    /// 让风扇至少继续跟着温度走，同时说清原因让调用方决定是再试还是强行退。
    /// </summary>
    private static ApiResponse Quit(AppState st, Action requestQuit)
    {
        var released = st.Fan.Stop(release: true);
        for (var attempt = 0; attempt < 3 && ReleaseFailed(released); attempt++)
        {
            Thread.Sleep(400);
            released = st.Fan.Stop(release: true);
        }

        if (ReleaseFailed(released))
        {
            var why = released["last_error"]?.GetValue<string>() ?? "写入被拒";
            // 曲线接回来：钉在最后一次 UFA 上比"跟着温度走"危险得多。
            try { st.Fan.Start(); } catch { /* 接不回来就只能维持现状，照实报错 */ }

            Console.Error.WriteLine("[fan] 退出被拦下：风扇交回固件失败（" + why + "），进程继续运行。");
            return Ok(new JsonObject
            {
                ["ok"] = false,
                ["error"] = "风扇没能交回固件（" + why + "）：现在退出，风扇会一直停在最后一次写入的转速上。"
                            + "程序已继续运行并重新接管风扇曲线；请稍后在托盘图标上再退出一次，"
                            + "若原厂控制中心正在运行请先让它退出。",
                ["released"] = released["released"]?.DeepClone(),
                ["stuck"] = true,
            });
        }

        requestQuit();
        return Ok(new JsonObject
        {
            ["ok"] = true,
            ["released"] = released["released"]?.DeepClone(),
            ["stuck"] = released["stuck"]?.DeepClone(),
        });
    }

    /// <summary>`released == false` = 交回这一笔真的发了但被拒（null = 本来就不用交回）。</summary>
    private static bool ReleaseFailed(JsonObject r)
        => r["released"] is JsonValue v && v.TryGetValue<bool>(out var failed) && !failed;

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

    // ================================================================ 工具

    private static ApiResponse Ok(JsonNode node) => new(200, ApiResponse.JsonContentType,
        Encoding.UTF8.GetBytes(JsonSerializer.Serialize(node, ApiResponse.JsonOptions)));

    /// <summary>
    /// 跑一次 EC 写操作。守卫失败时 EcHal **抛异常**（WriteDenied），HTTP 层要转成 JSON：
    /// 权限/开关类 → 403（不是"参数错"，是"你没被允许"），其余 → 200 + ok:false（带原因）。
    /// `result` 把原始响应带出来，调用方要拿返回里的 rgb / zones 落配置。
    /// </summary>
    private static ApiResponse Guarded(Func<JsonObject> action, out JsonObject? result)
    {
        result = null;
        try
        {
            result = action();
            return Ok(result);
        }
        catch (QControl.Hal.Ec.WriteDeniedException e)
        {
            return Forbidden(e.Message);
        }
        catch (Exception e)
        {
            return Ok(new JsonObject { ["ok"] = false, ["error"] = e.Message });
        }
    }

    private static ApiResponse Forbidden(string error)
        => new(403, ApiResponse.JsonContentType,
               Encoding.UTF8.GetBytes(
                   JsonSerializer.Serialize(new { ok = false, error }, ApiResponse.JsonOptions)));

    private static bool OkOf(JsonObject? o) => o?["ok"]?.GetValue<bool>() == true;

    private static ApiResponse BadRequest(string error)
        => new(400, ApiResponse.JsonContentType,
               Encoding.UTF8.GetBytes(
                   JsonSerializer.Serialize(new { ok = false, error }, ApiResponse.JsonOptions)));

    /// <summary>资源正忙（同一时刻只允许一个的动作）。</summary>
    private static ApiResponse Conflict(string error)
        => new(409, ApiResponse.JsonContentType,
               Encoding.UTF8.GetBytes(
                   JsonSerializer.Serialize(new { ok = false, error }, ApiResponse.JsonOptions)));

    /// <summary>解析请求体。空体 = 空对象；坏 JSON = 400（绝不按默认值执行动作）。</summary>
    private static bool TryBody(ApiRequest req, out JsonObject body, out ApiResponse? error)
    {
        body = new JsonObject();
        error = null;
        if (string.IsNullOrWhiteSpace(req.Body)) return true;
        try
        {
            if (JsonNode.Parse(req.Body) is JsonObject o)
            {
                body = o;
                return true;
            }
            error = BadRequest("请求体不是 JSON 对象");
            return false;
        }
        catch (Exception e)
        {
            error = BadRequest($"请求体不是合法 JSON：{e.Message}");
            return false;
        }
    }

    /// <summary>
    /// 数值节点：数字或字符串（含 "0x0300"）。取不到给 null。
    ///
    /// ⚠️ **非有限数一律当取不到**：`NumberStyles.Float` 认 `NaN` / `Infinity` /
    ///    `-Infinity`，而调用方普遍是 `(int)Math.Round(x)` —— 那两个值转 int 会静默
    ///    溢出成 `int.MinValue`，等于把一个荒谬的数字当成"用户要的值"（2026-12-06 审查 B10）。
    /// </summary>
    private static double? Num(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        var kind = v.GetValueKind();
        if (kind == JsonValueKind.Number)
        {
            if (!double.TryParse(v.ToJsonString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var d)) return null;
            return double.IsFinite(d) ? d : null;
        }
        if (kind != JsonValueKind.String) return null;

        var s = v.GetValue<string>().Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return int.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var h)
                ? h : null;
        return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var dd)
               && double.IsFinite(dd)
            ? dd : null;
    }

    /// <summary>
    /// 整数节点：超出 int 范围当取不到（`(int)double` 越界是静默回绕，不是饱和）。
    /// 调用方本来都要再钳一次，这里只保证"荒谬的数值不会被当成一个正常的小数字"。
    /// </summary>
    private static int? OptInt(JsonNode? n)
        => Num(n) is { } v && v is >= int.MinValue and <= int.MaxValue ? (int)v : null;

    /// <summary>
    /// 四舍五入成 int；**先算后判范围**，超界当取不到。
    ///
    /// ⚠️ 调用方普遍写 `(int)Math.Round(Num(x))`：1e308 是有限数、能过 `Num` 的有限性检查，
    ///    但转 int 会静默变成 int.MinValue，随后被业务的 Clamp 变成"合法"的极小值
    ///    （CPU 墙 15 W / 亮度 0 / 档位 1），接口还回 ok:true。这里统一收口，
    ///    对正常范围内的输入与原来的 Math.Round 逐位一致（2026-12-08 审查）。
    /// </summary>
    private static int? OptRoundInt(JsonNode? n)
    {
        if (Num(n) is not { } v) return null;
        var rounded = Math.Round(v);
        return rounded is >= int.MinValue and <= int.MaxValue ? (int)rounded : null;
    }

    private static string? Str(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
