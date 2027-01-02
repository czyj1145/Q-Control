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
internal static partial class PostHandlers
{
    public static ApiResponse? TryHandle(ApiRequest req, AppState st, Action requestQuit)
        => req.Path switch
        {
            // ---- 电源 / 风扇 / 显示 ----
            "/api/power/plan" => PowerPlan(req, st),
            // CPU 功耗调节（2026-11-26）：电源计划的 Turbo 开关 + 能效偏好，不是 MSR 的 PL1/PL2
            "/api/power/cpu-limit" => CpuTuningSet(req, st),
            // 三套 CPU 配置（2026-11-29）：切套（active）/ 存套（key + 墙与电压）
            "/api/power/cpu-config" => CpuConfigSet(req, st),
            // 改配置名（只影响显示；/api/model/preset 的 path 白名单不含 cpu，所以走专用口）
            "/api/power/cpu-config/name" => CpuConfigNameSet(req, st),
            "/api/fan/mode" => FanMode(req, st),
            "/api/display/brightness" => DisplayBrightness(req),

            // ---- EC 直写（守卫都在 EcHal 里：总闸 / 阀门 / arm / 边界钳制）----
            "/api/ec/arm" => EcArm(req, st),
            "/api/ec/fan" => EcFan(req, st),
            // 「最大转速」：自定义风扇开着 → 手动满转；关着 → 临时接管满转 / 再点交回
            "/api/ec/fan-max" => EcFanMax(st),
            "/api/ec/fan-release" => Ok(st.RetryFanRelease()),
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
            "/api/app/log/open" => AppLogOpen(st, req),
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

            // ---- 自定义自动化 ----
            "/api/automation" => AutomationSet(req, st),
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
            "/api/fancurve/oem-preview" => Ok(FanCurveModePresets.PreviewOem(st.Current)),
            "/api/fancurve/import-oem" => Ok(FanCurveModePresets.ImportOem(st.Model, st.Fan, st.Current)),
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

    private static JsonObject FailObj(string error) => new() { ["ok"] = false, ["error"] = error };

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
        // 交回重试有总时限（2027-01）：Fan.Stop 自身已对锁带超时，但 WMI 卡住等极端情况
        // 仍可能让一笔调用很久不返回；退出请求不能挂死，到点如实回 ok:false + 原因，
        // 让安装器（/api/app/quit 调用方）知道是被拦下而不是端口不通。
        const int budgetMs = 10_000;
        var started = Environment.TickCount64;
        JsonObject? released = null;
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0) Thread.Sleep(400);
            var remaining = budgetMs - (int)(Environment.TickCount64 - started);
            if (remaining <= 0) break;

            try
            {
                var call = Task.Run(() => st.Fan.Stop(release: true));
                if (!call.Wait(remaining))
                {
                    Console.Error.WriteLine(Loc.T("[fan] 退出被拦下：交回风扇超过时限仍未返回（") + budgetMs + " ms）");
                    TryStartFanInBackground(st);
                    return Ok(new JsonObject
                    {
                        ["ok"] = false,
                        ["error"] = "风扇没能及时交回固件（超过 " + budgetMs / 1000 + " 秒）：现在退出，风扇可能停在最后一次写入的转速上。"
                                    + "程序继续运行；请稍后再试一次，若仍不行请重启电脑。",
                        ["released"] = false,
                        ["stuck"] = true,
                        ["timeout"] = true,
                    });
                }
                released = call.Result;
            }
            catch (Exception e)
            {
                Console.Error.WriteLine(Loc.T("[fan] 退出交回异常：") + e.Message);
                released = new JsonObject { ["ok"] = false, ["released"] = false, ["last_error"] = e.Message };
            }

            if (!ReleaseFailed(released)) break;
            if (attempt < 3 && budgetMs - (int)(Environment.TickCount64 - started) > 0)
                continue;
            break;
        }

        if (released is null || ReleaseFailed(released))
        {
            var why = released?["last_error"]?.GetValue<string>() ?? "写入被拒";
            // 曲线接回来：钉在最后一次 UFA 上比"跟着温度走"危险得多。
            TryStartFanInBackground(st);

            Console.Error.WriteLine(Loc.T("[fan] 退出被拦下：风扇交回固件失败（") + why + Loc.T("），进程继续运行。"));
            return Ok(new JsonObject
            {
                ["ok"] = false,
                ["error"] = "风扇没能交回固件（" + why + "）：现在退出，风扇会一直停在最后一次写入的转速上。"
                            + "程序已继续运行并重新接管风扇曲线；请稍后在托盘图标上再退出一次，"
                            + "若原厂控制中心正在运行请先让它退出。",
                ["released"] = released?["released"]?.DeepClone() ?? false,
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

    /// <summary>
    /// 拒绝退出后把风扇重新接管回来。不能同步阻塞在 Start 上：如果上一次 Stop 卡在锁里没返回，
    /// 这里再同步等会把这个 HTTP 线程也挂住 —— 放后台，锁放开后会自动接上。
    /// </summary>
    private static void TryStartFanInBackground(AppState st)
    {
        try
        {
            var t = Task.Run(() => st.Fan.Start());
            if (!t.Wait(2000))
                Console.Error.WriteLine(Loc.T("[fan] 重新接管风扇仍在等待（已转后台）"));
        }
        catch (Exception e)
        {
            Console.Error.WriteLine(Loc.T("[fan] 重新接管风扇失败：") + e.Message);
        }
    }

    /// <summary>`released == false` = 交回这一笔真的发了但被拒（null = 本来就不用交回）。</summary>
    private static bool ReleaseFailed(JsonObject r)
        => BoolOf(r["released"]) is false;

    // ================================================================ 工具

    private static ApiResponse Ok(JsonNode node) => ApiResponse.Json(node);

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

    private static ApiResponse Forbidden(string error) => ApiResponse.Forbidden(error);

    private static bool OkOf(JsonObject? o) => o?["ok"]?.GetValue<bool>() == true;

    private static ApiResponse BadRequest(string error) => ApiResponse.BadRequest(error);

    /// <summary>资源正忙（同一时刻只允许一个的动作）。</summary>
    private static ApiResponse Conflict(string error) => ApiResponse.Conflict(error);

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
        if (kind == JsonValueKind.Number) return JsonNumbers.Of(n);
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

    /// <summary>取可选布尔：键缺失或值不是 true/false ⇒ null。</summary>
    private static bool? BoolOf(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    /// <summary>body 里某个键是否**明确为 true**（缺省 / 别的类型一律当 false）。</summary>
    private static bool Flag(JsonObject body, string key) => BoolOf(body[key]) is true;

    /// <summary>取必填布尔：缺失或不是布尔返回 false（调用方据此回 400）。</summary>
    private static bool TryBool(JsonObject body, string key, out bool value)
    {
        var b = BoolOf(body[key]);
        value = b ?? false;
        return b is not null;
    }
}
