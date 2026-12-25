using System.Text.Json.Nodes;
using QControl.Core.Model;
using QControl.Core.Localization;

namespace QControl.Core.FanCurve;

public sealed partial class FanCurveEngine
{
    // ================================================================ 改配置

    /// <summary>
    /// `POST /api/fancurve/config` —— 曲线 / 温度墙 / 绑定开关的唯一写入口。
    ///
    /// **先校验全部入参，任何一项不合法都整体拒绝**（不能写一半就落盘）。
    ///
    /// 三处顺序要求（照搬早先实现，都是踩过的）：
    ///   ① `bind_mode` 必须**先于** curve 处理 —— 开绑定时会用"当前全局曲线"补齐缺失档位，
    ///      顺序反了的话同一次请求里刚传上来的 curve 会被当成兜底抄进所有档位；
    ///   ② `fixed_mode` 必须**先于** curve —— 下面"全局 curve 要不要跟着写"依赖
    ///      `ActiveMode`，而它正是读 fixed_mode 的，顺序反了会拿旧档判断；
    ///   ③ 只切固定档、不带曲线时（界面点「用这条」），要把那一档的曲线抄进全局
    ///      并**清掉写入节流**，让风扇下一轮就用上。
    ///
    /// `apply_now`（2026-10-29 新增，界面「松手那次保存」专用）：带了曲线正文时
    ///   一并清掉写入节流 ⇒ 下一轮（≤1 秒）就用上新曲线，不必等满 `min_interval`（默认 6 秒）。
    ///   **拖动过程中的每 500 ms 自动保存不许带它** —— 那会让风扇跟着手指逐帧跳转速，
    ///   还跟采样抢 EC 队列；界面只在 `!Editor.IsDragging` 时带（见 CoolView.FlushAsync）。
    ///
    /// ⚠️ 2026-10-23 双曲线：`curve_cpu`/`curve_gpu` 分别写两路；旧字段 `curve`
    ///    （旧配置 / 旧脚本还在发）**同时写两路** —— 保持"一条曲线管两个风扇"的旧语义，
    ///    不让升级悄悄改变行为。`source` 收下但**不再落盘、不再参与控制**
    ///    （原厂没有"只听一边"这个概念，留着只会误导）。
    /// </summary>
    public JsonObject Update(
        string? source = null,
        IReadOnlyList<CurvePoint>? curve = null,
        IReadOnlyList<CurvePoint>? curveCpu = null,
        IReadOnlyList<CurvePoint>? curveGpu = null,
        IReadOnlyList<CurvePoint>? curveSys = null,
        bool? bindMode = null,
        double? tempWall = null,
        IReadOnlyDictionary<string, IReadOnlyList<CurvePoint>>? modeCurves = null,
        IReadOnlyDictionary<string, IReadOnlyList<CurvePoint>>? modeCurvesCpu = null,
        IReadOnlyDictionary<string, IReadOnlyList<CurvePoint>>? modeCurvesGpu = null,
        IReadOnlyDictionary<string, IReadOnlyList<CurvePoint>>? modeCurvesSys = null,
        string? mode = null,
        string? fixedMode = null,
        bool applyNow = false)
    {
        // ---------------- 先校验，任何一项不合法都整体拒绝 ----------------
        List<CurvePoint>? pts = null;
        if (curve is { Count: > 0 })
        {
            try { pts = CurveInterpolator.Normalize(curve); }
            catch (ArgumentException e) { return Fail("曲线格式错误：" + e.Message); }
        }

        List<CurvePoint>? ptsCpu = null;
        if (curveCpu is { Count: > 0 })
        {
            try { ptsCpu = CurveInterpolator.Normalize(curveCpu); }
            catch (ArgumentException e) { return Fail("CPU 曲线格式错误：" + e.Message); }
        }

        List<CurvePoint>? ptsGpu = null;
        if (curveGpu is { Count: > 0 })
        {
            try { ptsGpu = CurveInterpolator.Normalize(curveGpu); }
            catch (ArgumentException e) { return Fail("GPU 曲线格式错误：" + e.Message); }
        }

        // 第三路（SYS）：空数组是**有语义**的 —— 「这一路交给 EcHal 的兜底规则」，
        // 也就是删掉 curve_sys（三风扇改跟 max(cpu,gpu)、两风扇写 255）。
        List<CurvePoint>? ptsSys = null;
        var clearSys = curveSys is { Count: 0 };
        if (curveSys is { Count: > 0 })
        {
            try { ptsSys = CurveInterpolator.Normalize(curveSys); }
            catch (ArgumentException e) { return Fail("SYS 曲线格式错误：" + e.Message); }
        }

        if (fixedMode is not null && !ModeKeys.Contains(fixedMode))
            return Fail("未知模式：" + fixedMode);

        int? wall = null;
        if (tempWall is not null)
        {
            if (double.IsNaN(tempWall.Value) || double.IsInfinity(tempWall.Value))
                return Fail("温度保护墙数值非法");
            wall = Bounds.Clamp("temp_wall", tempWall.Value);
        }

        Dictionary<string, List<CurvePoint>>? mcs = null;
        if (modeCurves is not null)
        {
            mcs = new Dictionary<string, List<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in modeCurves)
            {
                if (!ModeKeys.Contains(k)) continue;         // 未知档位直接忽略（早先实现同语义）
                try { mcs[k] = CurveInterpolator.Normalize(v); }
                catch (ArgumentException e) { return Fail($"{k} 曲线格式错误：{e.Message}"); }
            }
        }

        Dictionary<string, List<CurvePoint>>? mcsCpu = null;
        if (modeCurvesCpu is not null)
        {
            mcsCpu = new Dictionary<string, List<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in modeCurvesCpu)
            {
                if (!ModeKeys.Contains(k)) continue;
                try { mcsCpu[k] = CurveInterpolator.Normalize(v); }
                catch (ArgumentException e) { return Fail($"{k} CPU 曲线格式错误：" + e.Message); }
            }
        }

        Dictionary<string, List<CurvePoint>>? mcsGpu = null;
        if (modeCurvesGpu is not null)
        {
            mcsGpu = new Dictionary<string, List<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in modeCurvesGpu)
            {
                if (!ModeKeys.Contains(k)) continue;
                try { mcsGpu[k] = CurveInterpolator.Normalize(v); }
                catch (ArgumentException e) { return Fail($"{k} GPU 曲线格式错误：" + e.Message); }
            }
        }

        Dictionary<string, List<CurvePoint>>? mcsSys = null;
        if (modeCurvesSys is not null)
        {
            mcsSys = new Dictionary<string, List<CurvePoint>>(StringComparer.Ordinal);
            foreach (var (k, v) in modeCurvesSys)
            {
                if (!ModeKeys.Contains(k)) continue;
                try { mcsSys[k] = CurveInterpolator.Normalize(v); }
                catch (ArgumentException e) { return Fail($"{k} SYS 曲线格式错误：" + e.Message); }
            }
        }

        // ---------------- 校验通过，统一落盘 ----------------
        lock (_model.SyncRoot)
        {
            if (_model.Presets["fan"] is not JsonObject fan)
                _model.Presets["fan"] = fan = new JsonObject();

            // `enabled` 只是 `curve_enabled` 的兼容镜像（见 CurveEnabled 的注释）：
            // 老配置里残留的 True 曾经被当成"曲线在跑"，现在只有 curve_enabled 说了算。
            fan["enabled"] = CurveEnabled;

            // ① 绑定开关先于曲线
            if (bindMode is { } bm)
            {
                var r = SetBind(bm);
                if (r["ok"]?.GetValue<bool>() != true) return r;
            }

            // ② 固定档先于曲线
            if (fixedMode is not null) fan["fixed_mode"] = fixedMode;

            var active = ActiveMode;

            // ---- 曲线正文：优先新双路字段，退回旧单字段（旧字段同时写两路）----
            var curveTouched = ptsCpu is not null || ptsGpu is not null || pts is not null
                               || ptsSys is not null || clearSys;
            if (ptsCpu is not null || ptsGpu is not null)
            {
                if (mode is not null && ModeKeys.Contains(mode))
                {
                    if (ptsCpu is not null) ModeBundle.SetFanCurve(_model.Presets, mode, ModeBundle.FanCpu, CurveToJson(ptsCpu));
                    if (ptsGpu is not null) ModeBundle.SetFanCurve(_model.Presets, mode, ModeBundle.FanGpu, CurveToJson(ptsGpu));
                    // 只发了一路时，**只在这一档确实缺那一路**时才用全局值补，避免留下"半个档位"。
                    // ⚠️ 不能无条件补（2026-12-10 修）：档位里本来就有另一条曲线时，这一补等于
                    //    拿**全局**那条把它顶掉 —— `CurveGpu` / `CurveCpu` 读的是全局生效曲线，
                    //    不是这一档存档。表现是"界面里只改了游戏档的 CPU 曲线，这一档的 GPU
                    //    曲线却悄悄变成了当前生效的那条"（下一次切到这档才发现，还复现不出来）。
                    if (ptsCpu is not null && ptsGpu is null
                        && ModeBundle.FanCurve(_model.Presets, mode, ModeBundle.FanGpu) is not JsonArray { Count: > 0 })
                        ModeBundle.SetFanCurve(_model.Presets, mode, ModeBundle.FanGpu, CurveToJson(CurveGpu));
                    if (ptsGpu is not null && ptsCpu is null
                        && ModeBundle.FanCurve(_model.Presets, mode, ModeBundle.FanCpu) is not JsonArray { Count: > 0 })
                        ModeBundle.SetFanCurve(_model.Presets, mode, ModeBundle.FanCpu, CurveToJson(CurveCpu));
                    // 全局 curve 只在"编辑的就是当前生效那一档"时跟着写，
                    // 否则会静默改掉正在跑的那条（编辑一档、改掉另一档）。
                    if (mode == active)
                    {
                        if (ptsCpu is not null) fan["curve_cpu"] = CurveToJson(ptsCpu);
                        if (ptsGpu is not null) fan["curve_gpu"] = CurveToJson(ptsGpu);
                        MirrorLegacy(fan);
                    }
                }
                else
                {
                    // 没指认档位 = 直接改全局（恢复出厂后的手工编辑）
                    if (ptsCpu is not null) fan["curve_cpu"] = CurveToJson(ptsCpu);
                    if (ptsGpu is not null) fan["curve_gpu"] = CurveToJson(ptsGpu);
                    MirrorLegacy(fan);
                }
            }
            else if (pts is not null)
            {
                // 旧字段：一条曲线同时管两个风扇（升级前后行为一致）
                if (mode is not null && ModeKeys.Contains(mode))
                {
                    ModeBundle.SetFanCurve(_model.Presets, mode, ModeBundle.FanCpu, CurveToJson(pts));
                    ModeBundle.SetFanCurve(_model.Presets, mode, ModeBundle.FanGpu, CurveToJson(pts));
                    if (mode == active)
                    {
                        fan["curve_cpu"] = CurveToJson(pts);
                        fan["curve_gpu"] = CurveToJson(pts);
                        MirrorLegacy(fan);
                    }
                }
                else
                {
                    fan["curve_cpu"] = CurveToJson(pts);
                    fan["curve_gpu"] = CurveToJson(pts);
                    MirrorLegacy(fan);
                }
            }
            else if (fixedMode is not null && !Truthy(fan["bind_mode"]))
            {
                // ③ 只切了固定目标、没带曲线 → 立刻把全局 curve 换成那一档的
                var cCpu = ModeBundle.FanCurve(_model.Presets, fixedMode, ModeBundle.FanCpu) as JsonArray;
                var cGpu = ModeBundle.FanCurve(_model.Presets, fixedMode, ModeBundle.FanGpu) as JsonArray;
                var tCpu = cCpu is null ? [] : ParseCurve(cCpu);
                var tGpu = cGpu is null ? [] : ParseCurve(cGpu);
                if (tCpu.Count > 0 || tGpu.Count > 0)
                {
                    if (tCpu.Count > 0) fan["curve_cpu"] = CurveToJson(CurveInterpolator.Normalize(tCpu));
                    if (tGpu.Count > 0) fan["curve_gpu"] = CurveToJson(CurveInterpolator.Normalize(tGpu));
                    MirrorLegacy(fan);
                    _lastWrite = 0.0;      // 解除节流：下一轮（≤1 秒）就用上
                }

                // 第三路跟着档位走：这一档有 SYS 曲线就换上，没有就**回到不控制**
                // （不能留着上一档的 SYS 曲线继续跑 —— 那等于切了模式却没换曲线）。
                var cSys = ModeBundle.FanCurve(_model.Presets, fixedMode, ModeBundle.FanSys) as JsonArray;
                var tSys = cSys is null ? [] : ParseCurve(cSys);
                if (tSys.Count > 0) fan["curve_sys"] = CurveToJson(CurveInterpolator.Normalize(tSys));
                else fan.Remove("curve_sys");
            }

            // ---- 第三路（SYS）：**独立处理**，不参与上面"只发一路就抄另一路"的互补逻辑 ----
            // 因为它默认是"不存在"的：没配 = 交给 EcHal 的兜底（跟最热 / 255）。
            // 空数组有语义 = 删掉这一路（见 Update 参数注释）。
            if (ptsSys is not null || clearSys)
            {
                var json = ptsSys is null ? null : CurveToJson(ptsSys);
                if (mode is not null && ModeKeys.Contains(mode))
                {
                    ModeBundle.SetFanCurve(_model.Presets, mode, ModeBundle.FanSys, json);
                    if (mode == active)
                    {
                        if (json is null) fan.Remove("curve_sys");
                        else fan["curve_sys"] = json.DeepClone();
                    }
                }
                else
                {
                    if (json is null) fan.Remove("curve_sys");
                    else fan["curve_sys"] = json.DeepClone();
                }
            }

            // ④ 松手那次保存（apply_now）：曲线刚落地就打断写入节流，下一轮（≤1 秒）就用上。
            //    只认"真写了曲线正文"的情形 —— 单纯改温度墙 / 绑定模式不该顺带提前写一次 EC。
            if (applyNow && curveTouched) _lastWrite = 0.0;

            if (mcs is not null || mcsCpu is not null || mcsGpu is not null || mcsSys is not null)
            {
                // 旧字段 `mode_curves` 一条管两路（升级前后行为一致）——**不管 SYS**：
                // 那个语义是"两个风扇同一条"，第三路不在其中。
                foreach (var (k, v) in mcs ?? new Dictionary<string, List<CurvePoint>>())
                {
                    ModeBundle.SetFanCurve(_model.Presets, k, ModeBundle.FanCpu, CurveToJson(v));
                    ModeBundle.SetFanCurve(_model.Presets, k, ModeBundle.FanGpu, CurveToJson(v));
                }
                foreach (var (k, v) in mcsCpu ?? new Dictionary<string, List<CurvePoint>>())
                    ModeBundle.SetFanCurve(_model.Presets, k, ModeBundle.FanCpu, CurveToJson(v));
                foreach (var (k, v) in mcsGpu ?? new Dictionary<string, List<CurvePoint>>())
                    ModeBundle.SetFanCurve(_model.Presets, k, ModeBundle.FanGpu, CurveToJson(v));
                foreach (var (k, v) in mcsSys ?? new Dictionary<string, List<CurvePoint>>())
                    ModeBundle.SetFanCurve(_model.Presets, k, ModeBundle.FanSys, CurveToJson(v));
                MirrorLegacy(fan);
            }

            if (wall is not null) fan["temp_wall"] = wall.Value;

            _model.Save();
        }

        return new JsonObject { ["ok"] = true, ["cfg"] = State() };
    }

    /// <summary>把拆分后的 CPU 曲线镜像回旧字段 `curve`（旧配置文件 / 旧测试仍读它）。</summary>
    private static void MirrorLegacy(JsonObject fan)
    {
        if (fan["curve_cpu"] is not null) fan["curve"] = fan["curve_cpu"]!.DeepClone();
    }

    /// <summary>
    /// 开/关「曲线绑定系统模式」。
    ///
    /// 开启时用当前全局曲线给缺失档位兜底 —— 绑定后每个模式都有得可换，
    /// 不会出现"切到某个模式却没曲线"的真空。
    ///
    /// ⚠️ 2026-10-13 修：**开绑定的瞬间就要把当前模式对应的档位曲线换上**。
    ///    旧实现只补齐缺失档位就返回，用户拨开开关后界面纹丝不动、转速也不变，
    ///    必须再手动切一次模式才"看见"绑定生效 —— 于是被当成开关坏了。
    /// </summary>
    public JsonObject SetBind(bool on)
    {
        lock (_model.SyncRoot)     // RLock 语义：Update 持锁调用本方法不会自锁
        {
            if (_model.Presets["fan"] is not JsonObject fan)
                _model.Presets["fan"] = fan = new JsonObject();

            if (on)
            {
                List<CurvePoint> curCpu;
                List<CurvePoint> curGpu;
                try { curCpu = CurveInterpolator.Normalize(CurveCpu); }
                catch (ArgumentException) { curCpu = []; }
                try { curGpu = CurveInterpolator.Normalize(CurveGpu); }
                catch (ArgumentException) { curGpu = []; }

                // 用当前全局曲线给**缺失**的档位兜底（已有的档位曲线一个字都不动）
                foreach (var k in ModeKeys)
                {
                    if (ModeBundle.FanCurve(_model.Presets, k, ModeBundle.FanCpu) is not JsonArray { Count: > 0 }
                        && curCpu.Count > 0)
                        ModeBundle.SetFanCurve(_model.Presets, k, ModeBundle.FanCpu, CurveToJson(curCpu));
                    if (ModeBundle.FanCurve(_model.Presets, k, ModeBundle.FanGpu) is not JsonArray { Count: > 0 }
                        && curGpu.Count > 0)
                        ModeBundle.SetFanCurve(_model.Presets, k, ModeBundle.FanGpu, CurveToJson(curGpu));
                }

                // 立刻对齐当前模式（_perfKey 未知时无从选，保留现有曲线等第一次 observe）
                var key = _perfKey;
                if (key is not null && ModeKeys.Contains(key))
                {
                    var tCpu = ParseCurve(ModeBundle.FanCurve(_model.Presets, key, ModeBundle.FanCpu));
                    var tGpu = ParseCurve(ModeBundle.FanCurve(_model.Presets, key, ModeBundle.FanGpu));
                    if (tCpu.Count > 0) fan["curve_cpu"] = CurveToJson(CurveInterpolator.Normalize(tCpu));
                    if (tGpu.Count > 0) fan["curve_gpu"] = CurveToJson(CurveInterpolator.Normalize(tGpu));
                    // ⚠️ 第三路（SYS）也得跟着换（2026-12-10 修）：`curve_sys` 是**全局**字段，
                    //    档位切换时不会自己变。以前这里只对齐 CPU/GPU ⇒ 从「固定曲线」切回
                    //    「跟随模式」（或从别处开绑定）时，SYS 仍挂着上一档那条曲线继续跑；
                    //    这一档没配 SYS 的场合更糟 —— 它应该回到"不控制"，却还留着旧曲线。
                    //    与 `ApplyModeCurve` 同一条规则：有就换、没有就删掉。
                    var tSys = ParseCurve(ModeBundle.FanCurve(_model.Presets, key, ModeBundle.FanSys));
                    if (tSys.Count > 0) fan["curve_sys"] = CurveToJson(CurveInterpolator.Normalize(tSys));
                    else fan.Remove("curve_sys");
                    MirrorLegacy(fan);
                }
            }
            else
            {
                // 打开「固定曲线」→ 把固定档锁在**当前正在生效的那一档**。
                // ⚠️ 取值顺序有讲究：ActiveMode 在跟随模式下就是 _perfKey；但配置
                //    本来就是 bind_mode=False（老配置/测试夹具）时它返回 fixed_mode，
                //    所以再退一步用 _perfKey，最后才用旧的 fixed_mode。
                var cur = ActiveMode;
                if (cur is null || !ModeKeys.Contains(cur))
                    cur = _perfKey is not null && ModeKeys.Contains(_perfKey)
                        ? _perfKey
                        : Str(fan, "fixed_mode");

                if (cur is not null && ModeKeys.Contains(cur))
                    fan["fixed_mode"] = cur;
            }

            fan["bind_mode"] = on;
            _model.Save();

            return new JsonObject
            {
                ["ok"] = true,
                ["bind_mode"] = on,
                ["fixed_mode"] = Str(fan, "fixed_mode"),
            };
        }
    }

    /// <summary>
    /// 取某档位的**一对**曲线给界面编辑（三档列表点「编辑」）。
    /// **只读**：不碰全局 curve、不写 EC。
    /// </summary>
    public JsonObject EditCurve(string? mode)
    {
        if (mode is null || !ModeKeys.Contains(mode))
            return Fail("未知模式：" + mode);

        var cpu = ModeCurvesCpu();
        var gpu = ModeCurvesGpu();
        var sys = ModeCurvesSys();
        if (!cpu.TryGetValue(mode, out var cCpu) || cCpu.Count == 0)
            return Fail($"「{mode}」档还没有 CPU 曲线");

        return new JsonObject
        {
            ["ok"] = true,
            ["mode"] = mode,
            ["curve"] = CurveToJson(CurveInterpolator.Normalize(cCpu)),          // 兼容旧字段
            ["curve_cpu"] = CurveToJson(CurveInterpolator.Normalize(cCpu)),
            ["curve_gpu"] = gpu.TryGetValue(mode, out var cGpu) && cGpu.Count > 0
                ? CurveToJson(CurveInterpolator.Normalize(cGpu))
                : CurveToJson(CurveInterpolator.Normalize(cCpu)),
            // SYS：**空数组 = 这一档不控制第三路**，界面据此把 SYS 编辑器显示为"未启用"
            ["curve_sys"] = sys.TryGetValue(mode, out var cSys) && cSys.Count > 0
                ? CurveToJson(CurveInterpolator.Normalize(cSys))
                : new JsonArray(),
        };
    }

    /// <summary>界面播报完「切模式换了曲线」后调用。</summary>
    public JsonObject AckSwitch()
    {
        _switch = null;
        return new JsonObject { ["ok"] = true };
    }

    // ================================================================ 模式（manual ↔ auto）

    /// <summary>
    /// `auto` = 软件曲线接管；`manual` = 用户钉死转速（不是"关掉自动"，开机仍会被拉回 auto）。
    ///
    /// ⚠️ 为什么"自动"指软件曲线、而不是交回 EC（2026-10-13 实测，2026-11-18 补充）：
    ///   ① 写组里只有 0x0205 一个风扇命令，没有 auto/max 语义；
    ///   ② 0x0205 写 UFA=0 → 风扇**停转**，EC 不接管；
    ///   ③ EC 拿到非零 UFA 就照那个值一直转。
    ///   ⇒ 切"自动"= 让曲线接管；真要还给固件是**另一件事**：`SetEnabled(false)` /
    ///     `Stop(release:true)` 会发 `0x0206=0` + 三路 UFA=`0xFF`（见 `EcHal.ReleaseToEc`），
    ///     几秒内就回到固件自己的温度曲线，不再需要重启/睡眠唤醒。
    /// </summary>
    public JsonObject SetMode(string mode)
    {
        if (mode is not ("auto" or "manual"))
            return Fail("模式只能是 auto / manual");

        // 软件曲线关着的时候两种模式都不该进来（2026-11-18）：
        //   · manual = 手动钉转速，用户明确要求"必须开了软件曲线才能用手动风扇控制"；
        //   · auto   = 软件曲线接管，曲线压根不允许跑，回一句清楚的原因比"启动了又自停"好。
        if (!CurveEnabled)
            return new JsonObject
            {
                ["ok"] = false,
                ["need_curve"] = true,
                ["mode"] = "auto",
                ["error"] = "「自定义风扇」未开启：风扇现在由 EC 固件自动调速；"
                            + "要用自定义曲线或手动转速，请先在散热页卡头打开它",
            };

        if (mode == "auto")
        {
            if (!_hw.WritesEnabled)
                return new JsonObject
                {
                    ["ok"] = false,
                    ["need_writes"] = true,
                    ["mode"] = "manual",
                    ["error"] = "EC 写入未开启，自动曲线接不了风扇（否则风扇会停在最后的手动值上）",
                };

            var r = Start();
            if (Truthy(r["ok"]))
            {
                lock (_model.SyncRoot)
                {
                    if (_model.Presets["fan"] is JsonObject fan) fan["mode"] = "auto";
                    _model.Save();
                }
                r["mode"] = "auto";
                r["note"] = "已切自动：由软件曲线按温度调速。要把风扇还给 EC 固件（不用软件曲线），"
                            + "关掉卡头的「自定义风扇」即可（会发交回命令，几秒内生效）";
            }
            return r;
        }

        var res = Stop(release: false);
        lock (_model.SyncRoot)
        {
            if (_model.Presets["fan"] is JsonObject fan2) fan2["mode"] = "manual";
            _model.Save();
        }
        res["mode"] = "manual";
        return res;
    }
}
