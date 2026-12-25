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
        {
            if (on && st.IsAmdPlatform && !st.AmdPptSupported)
                return Forbidden("当前 AMD 机型尚未适配，CPU 配置暂不可启用：" + st.AmdPowerUnsupportedReason());
            return Ok(st.SetCpuConfigEnabled(on));
        }

        // ① 切一套
        if (Str(body["active"]) is { Length: > 0 } active)
            return Ok(st.SetActiveCpuConfig(active));

        // ② 存一套
        var key = Str(body["key"]);
        if (key is null) return BadRequest("需要 active（切套）或 key（存套）");
        if (!AppState.CpuConfigKeys.Contains(key))
            return BadRequest("不认识的配置键（c1 / c2 / c3）");

        // ②-A AMD 平台：同一套三配置规则（同一份 presets.cpu），字段换成 SPL / sPPT / fPPT。
        // `action:"reset"` = 释放 EC 覆盖、交回固件默认并清掉这一套的保存值。
        if (st.IsAmdPlatform)
        {
            if (!st.AmdPptSupported)
                return Forbidden("当前 AMD 机型尚未适配，CPU 配置暂不可写入：" + st.AmdPowerUnsupportedReason());
            if (Str(body["action"]) == "reset")
                return Ok(st.ResetAmdCpuConfig(key));
            if (OptRoundInt(body["spl_w"]) is not { } spl || OptRoundInt(body["sppt_w"]) is not { } sppt
                || OptRoundInt(body["fppt_w"]) is not { } fppt)
                return BadRequest("AMD 配置需要 spl_w、sppt_w、fppt_w 整数瓦数。");
            var ackOver = body["ack_over_108"] is JsonValue av && av.TryGetValue<bool>(out var ack) && ack;
            return Ok(st.SaveAndApplyAmdCpuConfig(key, spl, sppt, fppt, ackOver));
        }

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

        // `action:"reset"` 只由界面「复位」发：0 mV 在这里是"真的清成 0"，
        // 不是普通「应用」里的「不偏移」（后者一个字节都不发，否则会抹掉 BIOS / XTU 的设定）。
        var resetVoltages = Str(body["action"]) == "reset";
        var res = QControl.Hal.Sensors.PowerPlans.SetCpuLimit(
            pl1, pl2, coreMv, cacheMv, gtMv, gtUnsliceMv, saMv, eCacheMv,
            enableWalls: pl1 is not null || pl2 is not null ? true : null,
            clearVoltages: resetVoltages);

        // PL1 有两份：MSR 0x610 与 BIOS/DPTF 在 MCHBAR 0x59A0 维护的那份，CPU 取更严的一条。
        // MCHBAR 那份是只读的（PawnIO 模块没有写入口），所以设得比它高时 MSR 写着却不生效。
        // 不能让界面只说"已生效"——这是用户报「PL1 设了没用」的直接原因。
        // ⚠️ 只看生效的那一份：MCHBAR 的 PL1 使能位可能是 0（寄存器里留着上一次的瓦数），
        //    那种情况下 CPU 根本不按它限功率 —— 拿它当上限会报出一条假的「实际按 X W 跑」。
        //    与 CpuLimitState 的 dptf_pl1_w 用同一口径，别让回执和界面一个说有限制、一个说没有。
        var mmioCap = QControl.Core.Power.PkgPowerLimitBits.EffectivePl1Watts(
            QControl.Hal.Msr.MchBarPowerLimit.Read());
        if (pl1 is { } askedPl1 && mmioCap is { } cap && askedPl1 > cap)
            res["warning"] = $"MSR 已写入 {askedPl1} W，但固件（DPTF）按当前系统模式把 PL1 限制在 "
                             + $"{cap} W，CPU 实际按 {cap} W 跑。"
                             + "这一份固件墙本程序只能读、不能写；要放开请切到上限更高的系统模式或在原厂软件里调整。";

        // 复位是降风险动作（把偏移交回 0），不该在日志里留一个 60 秒"待确认"窗口：
        // 那窗口里进程重启会被判成崩溃回退，把刚清掉的旧偏移又写回去并关掉总开关。
        if (resetVoltages && res["ok"] is JsonValue rv0 && rv0.TryGetValue<bool>(out var rok) && rok)
            QControl.Hal.Msr.CpuPowerBoot.CommitNow("[cpu] 复位：提交电压清零与功耗墙");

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
        Console.WriteLine(Loc.T($"[fancurve] 自定义风扇 → {(on ? "开" : "关")}：{tail}"));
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
}
