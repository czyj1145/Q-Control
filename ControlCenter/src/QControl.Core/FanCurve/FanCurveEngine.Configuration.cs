using System.Text.Json.Nodes;
using QControl.Core.Model;
using QControl.Core.Localization;

namespace QControl.Core.FanCurve;

public sealed partial class FanCurveEngine
{
    // ================================================================ 配置（每次现读）

    /// <summary>
    /// `presets.fan`。**每次访问都重新取** —— 记事本改完 model.json 即生效。
    /// <para>
    /// 取的时候顺手做**双曲线迁移**：老配置只有单条 `curve`，第一次访问时
    /// 复制进 `curve_cpu`/`curve_gpu`（档位档案里的那份在 `perf.modes[档].fan`）并落盘。
    /// 放在这里而不是启动时，是因为单测/`--ui-shot` 之类的路径会直接
    /// <see cref="Step"/> 而不走 <see cref="Start"/>，那些路径同样要能读到拆分后的配置。
    /// </para>
    /// <para>
    /// 在原锁内读取标量或生成独立结果，禁止返回配置树里的活节点。
    /// 对外输出整份状态时仍深拷贝，避免并发编辑或 JSON 父节点冲突。
    /// </para>
    /// </summary>
    private T ReadCfg<T>(Func<JsonObject, T> read)
    {
        lock (_model.SyncRoot)
        {
            var fan = _model.Presets["fan"] as JsonObject;
            if (fan is null)
            {
                fan = new JsonObject();
                _model.Presets["fan"] = fan;
            }
            if (fan["curve_cpu"] is null || fan["curve_gpu"] is null) MigrateSplitCurves(fan);
            return read(fan);
        }
    }

    private JsonObject Cfg => ReadCfg(static fan => (JsonObject)fan.DeepClone());

    /// <summary>
    /// 单曲线 → CPU/GPU 双曲线的一次性迁移（幂等）。
    /// 老 `curve` 同时喂两路：旧语义就是"两个风扇同一个目标"，迁移后不能变。
    ///
    /// ⚠️ **`presets.default.json` 里绝不能出现 `curve_cpu` / `curve_gpu`**：
    ///    `ModelStore` 启动时会把出厂默认深合并进内存配置，老用户的 model.json 只有
    ///    `curve` —— 一旦默认里带了拆分键，合并结果就是"用户的 curve + 默认的
    ///    curve_cpu/gpu"，而本引擎优先读拆分键 ⇒ **用户调好的曲线被默认曲线顶掉**。
    ///    所以拆分只能靠这里按需补，不能进出厂默认（2026-10-23 踩过，一改就 10 条测试红）。
    /// </summary>
    private void MigrateSplitCurves(JsonObject fan)
    {
        lock (_model.SyncRoot)
        {
            if (fan["curve_cpu"] is not null && fan["curve_gpu"] is not null) return;

            // ⚠️ 只有**真的改动了**才落盘。以前是无条件 `_model.Save()`，
            //    而 `Cfg` 在 Step / State 里被访问十几次（每秒数次）——
            //    配置里连 `curve` 都没有时（恢复出厂后被手改删掉），等于每秒
            //    整棵树序列化 + fsync + Move 好几次，还要跟采样线程抢 model 锁。
            var dirty = false;
            var one = fan["curve"]?.DeepClone();
            if (fan["curve_cpu"] is null && one is not null) { fan["curve_cpu"] = one.DeepClone(); dirty = true; }
            if (fan["curve_gpu"] is null && one is not null) { fan["curve_gpu"] = one.DeepClone(); dirty = true; }

            // `mode_curves*` 的搬移不在这里做了（2026-11-17）：档位档案统一由
            // `ModeBundle.Migrate` 在 ModelStore.Load 里搬到 `perf.modes[档].fan`。
            // 两处都搬会出现"运行期又把 fan.mode_curves_cpu 建回来"的半新半旧状态。
            if (dirty) _model.Save();
        }
    }

    public int MinDuty => Bounds.Clamp("fan_duty", ReadCfg(static fan => Num(fan, "min_duty", 30)));

    public int MaxDuty => Math.Max(Bounds.Clamp("fan_duty", ReadCfg(static fan => Num(fan, "max_duty", 100))), MinDuty);

    // ⚠️ 这两个值同样要过边界表（`limits.json` 里有 `hysteresis` 0.5~10 / `min_interval` 2~60）。
    //    以前是裸读配置：手改 model.json 写 `hysteresis: 20` ⇒ 首轮之后再不改速、温度墙
    //    也永远退不出来；写 `min_interval: 0` ⇒ 每轮都刷一次 EC，和采样线程抢队列。
    //    用 ClampDouble 而不是 Clamp：迟滞 0.5 °C、间隔 2.5 s 这类小数值不能被抹成整数。
    public double Hysteresis => Bounds.ClampDouble("hysteresis", ReadCfg(static fan => Num(fan, "hysteresis", 2.0)));
    public double MinInterval => Bounds.ClampDouble("min_interval", ReadCfg(static fan => Num(fan, "min_interval", 6.0)));

    /// <summary>温度保护墙，热读，夹在 `LIMITS.temp_wall`（60~100）内。</summary>
    public int Wall => Bounds.Clamp("temp_wall", ReadCfg(static fan => Num(fan, "temp_wall", 95)));

    public string Source => ReadCfg(static fan => Str(fan, "source")) ?? "cpu";

    /// <summary>
    /// `presets.fan.mode`：`auto` = 软件曲线在管，`manual` = 用户钉死转速。
    ///
    /// 开机接管与自愈都要读它：**manual 是用户的明确选择，不能抢**
    /// （抢了就是「用户钉了 60%，重启后自己变成曲线」）。
    /// </summary>
    public string FanMode => ReadCfg(static fan => Str(fan, "mode")) ?? "auto";

    /// <summary>
    /// `presets.fan.curve_enabled`：**软件曲线总开关**。默认 `false` ——
    /// 2026-11-18 用户定：默认让风扇听 EC 固件（开机一个字节都不写 UFA），
    /// 软件曲线属于"自定义"功能，要用户自己打开。
    ///
    /// <para>
    /// 为什么"开机不写"是最干净的固件控制：写 0x0205 的 0 是停转、非零就照那个值一直转
    /// （见 <c>EcHal.SetFans</c>），一旦写过就必须显式交回（`0x0206=0` + 三路 UFA=`0xFF`，
    /// 见 <c>EcHal.ReleaseToEc</c>）。所以三种状态这么表达 ——
    ///   · 关（本次进程没写过 UFA）：固件自己按温度调速；
    ///   · 开：曲线接管，按 CPU/GPU 各自曲线写 UFA；
    ///   · 运行中关掉：**写完交回命令就真回到固件**（2026-11-18 实测 8 秒内 1497→3802 RPM）。
    /// </para>
    /// <para>
    /// 只有交回**失败**（写入被拒 / 固件不认 `0x0206`）时，EC 才继续钉着最后一次写入的转速，
    /// 那时才需要睡眠唤醒或重启复位。界面与回包按这两种情况分开说（见 <see cref="SetEnabled"/>）。
    /// </para>
    /// <para>
    /// ⚠️ 老配置里的 `enabled` **不再被读**：那个键历史上恒为 true（"曲线不能关"），
    /// 用它当开关会让所有老用户升级后自动开着曲线，与"默认固件控制"相反。
    /// 它现在只作镜像字段（写配置时跟 <c>curve_enabled</c> 同步），给旧脚本看。
    /// </para>
    /// </summary>
    public bool CurveEnabled => ReadCfg(static fan => Truthy(fan["curve_enabled"]));

    /// <summary>当前**正在生效**的档位：跟随 = EC 模式；固定 = 锁定的那档。</summary>
    public string? ActiveMode
    {
        get
        {
            if (ReadCfg(static fan => Truthy(fan["bind_mode"]))) return _perfKey;
            var fm = ReadCfg(static fan => Str(fan, "fixed_mode"));
            return fm is not null && ModeKeys.Contains(fm) ? fm : null;
        }
    }

    /// <summary>全局生效曲线（= CPU 那一路，兼容旧字段名 `curve`）。</summary>
    public List<CurvePoint> Curve => ReadCfg(static fan => ParseCurve(fan["curve_cpu"] ?? fan["curve"]));

    /// <summary>CPU 风扇曲线（UFA1）。</summary>
    public List<CurvePoint> CurveCpu => ReadCfg(static fan => ParseCurve(fan["curve_cpu"] ?? fan["curve"]));

    /// <summary>GPU 风扇曲线（UFA2）。</summary>
    public List<CurvePoint> CurveGpu => ReadCfg(static fan => ParseCurve(fan["curve_gpu"] ?? fan["curve"]));

    /// <summary>
    /// 第三路（SYS / UFA3）曲线。**空 = 这一路不由曲线控制** ——
    /// 此时 <c>EcHal.SetFans</c> 会让 SYS 跟 `max(CPU, GPU)`（三风扇机型的既有行为），
    /// 两风扇机型则直接写 255（= 忽略）。
    ///
    /// ⚠️ 故意**不**退回 `curve_cpu`：SYS 是机箱/供电那一路，跟着 CPU 曲线跑等于
    ///    悄悄给它一条从没人看过的曲线。要控制就拿一条自己的（界面里选「SYS 风扇」）。
    /// </summary>
    public List<CurvePoint> CurveSys => ReadCfg(static fan => ParseCurve(fan["curve_sys"]));

    public Dictionary<string, List<CurvePoint>> ModeCurves() => ModeCurvesOf(ModeBundle.FanCpu);

    public Dictionary<string, List<CurvePoint>> ModeCurvesCpu() => ModeCurvesOf(ModeBundle.FanCpu);

    public Dictionary<string, List<CurvePoint>> ModeCurvesGpu() => ModeCurvesOf(ModeBundle.FanGpu);

    public Dictionary<string, List<CurvePoint>> ModeCurvesSys() => ModeCurvesOf(ModeBundle.FanSys);

    /// <summary>
    /// 从**档案**读每档的某一路曲线（`presets.perf.modes[档].fan.cpu/gpu/sys`）。
    ///
    /// 2026-11-17 归位：以前散在 `fan.mode_curves_cpu` / `mode_curves_gpu`，和灯效的
    /// `backlight.mode_profiles` 各存一处。老配置由 `ModeBundle.Migrate` 在载入时搬过来，
    /// 所以这里**只认新位置** —— 双读会让"到底哪份是真的"永远说不清。
    /// </summary>
    private Dictionary<string, List<CurvePoint>> ModeCurvesOf(string slot)
    {
        var outDict = new Dictionary<string, List<CurvePoint>>(StringComparer.Ordinal);
        // ⚠️ 枚举必须在 SyncRoot **里面**（2026-12-10 审查）：`Presets` 是活的配置树，
        //    采样线程和 HTTP 线程都从这里读，而界面保存 / 导入原厂曲线在锁内**原地**改
        //    同一批 JsonArray。`JsonObject` 并发读写抛 InvalidOperationException ——
        //    落在采样帧里整页降级成"断线"，落在 GET /api/fancurve 就是一条 500。
        //    与 `Cfg` 注释里那条 2026-12-06 审查 B4 是同一类问题。
        //    这里不必深拷贝：ParseCurve 出来的是新建的 List，锁外没人再碰那棵树。
        lock (_model.SyncRoot)
        {
            foreach (var k in ModeKeys)
                if (ModeBundle.FanCurve(_model.Presets, k, slot) is JsonArray { Count: > 0 } arr)
                    outDict[k] = ParseCurve(arr);
        }
        return outDict;
    }

    // ================================================================ 插值

    /// <summary>线性插值求目标转速（含配置上下限钳制）。</summary>
    /// <summary>
    /// 实时控制路径按温度取目标转速：用单调平滑插值，让可变间距的控制点之间连续过渡。
    /// 原厂曲线采样（<see cref="OemFanCurve.Sample"/>）仍走线性插值，两者不要混用。
    /// </summary>
    public int Interp(IReadOnlyList<CurvePoint>? curve, double temp)
        => CurveInterpolator.InterpSmooth(curve, temp, MinDuty, MaxDuty);

    // ================================================================ 模式跟着走

    /// <summary>
    /// 采样循环每秒喂一次 EC 里的当前性能模式。
    ///
    /// 为什么必须由后端观测而不是只做界面按钮：性能模式可以被**外部**改动
    /// （原厂控制中心、Fn 快捷键直接写 EC 的 APMD），只有每秒读真值，
    /// 「曲线跟着模式走」才能对那些改动也生效。
    /// </summary>
    public void ObservePerfMode(string? key)
    {
        if (key is null || !ModeKeys.Contains(key)) return;

        if (_perfKey is null)
        {
            // 首次只记录、不换曲线：启动瞬间用户可能刚在界面上改过曲线，
            // 直接拿档位曲线盖回去会把那次编辑吞掉。
            // 但绑定本来就开着时首次要对齐，否则"开了绑定、重启后还停在别的模式曲线上"。
            _perfKey = key;
            if (ReadCfg(static fan => Truthy(fan["bind_mode"]))) ApplyModeCurve(key, announce: false);
            return;
        }
        if (key == _perfKey) return;
        _perfKey = key;
        if (!ReadCfg(static fan => Truthy(fan["bind_mode"]))) return;
        ApplyModeCurve(key, announce: true);
    }

    /// <summary>
    /// 把某档位的**一对**曲线（cpu + gpu）切进全局，并**清掉写入节流**让下一轮立刻生效。
    ///
    /// 不清 `_lastWrite` 的话，切模式后新曲线要等满 min_interval（默认 6 秒）才写 ——
    /// 用户看到的是"切了没反应"，又是一次"功能坏了"的误判。
    /// </summary>
    private bool ApplyModeCurve(string key, bool announce)
    {
        var mcCpu = ModeCurvesCpu();
        var mcGpu = ModeCurvesGpu();
        var mcSys = ModeCurvesSys();
        var hasCpu = mcCpu.TryGetValue(key, out var cCpu) && cCpu.Count > 0;
        var hasGpu = mcGpu.TryGetValue(key, out var cGpu) && cGpu.Count > 0;
        // SYS 是第三路：**没配就切回"不控制"**（把 curve_sys 清空），
        // 让 EcHal 走"跟最热/255"的兜底 —— 不能因为切了个模式就悄悄给 SYS 一条曲线。
        var hasSys = mcSys.TryGetValue(key, out var cSys) && cSys.Count > 0;
        if (!hasCpu && !hasGpu) return false;

        lock (_model.SyncRoot)
        {
            if (_model.Presets["fan"] is not JsonObject fan) return false;
            if (hasCpu) fan["curve_cpu"] = CurveToJson(cCpu!);
            if (hasGpu) fan["curve_gpu"] = CurveToJson(cGpu!);
            if (hasSys) fan["curve_sys"] = CurveToJson(cSys!);
            else fan.Remove("curve_sys");
            // 兼容镜像：旧配置文件与外部脚本仍读 `curve`（= CPU 那一路）
            fan["curve"] = (fan["curve_cpu"]?.DeepClone());
            _lastWrite = 0.0;
            if (announce)
                _switch = new JsonObject { ["to"] = key, ["duty"] = null, ["at"] = _now() };
            _model.Save();
        }
        return true;
    }

    /// <summary>配置被外部重置（恢复出厂）后，把全局曲线重新对齐当前模式。</summary>
    public bool Realign()
    {
        if (!ReadCfg(static fan => Truthy(fan["bind_mode"]))) return false;
        if (_perfKey is null || !ModeKeys.Contains(_perfKey)) return false;
        return ApplyModeCurve(_perfKey, announce: false);
    }

    /// <summary>
    /// 「读原厂曲线 / 恢复三档默认」之后用：**跟随和固定两种模式都**把当前生效档的
    /// 档案曲线同步进全局生效曲线并清节流，让下一轮（≤1 秒）就用上。
    ///
    /// 为什么不能只用 <see cref="Realign"/>：它只认跟随模式（`bind_mode=true`），
    /// 固定模式下直接 return false —— 用户固定着一条曲线时导入原厂档案，界面/EC
    /// 会停在旧曲线上，直到切一次模式才更新，看着就像"导入没生效"。
    /// </summary>
    public bool RealignActive()
    {
        var key = ActiveMode ?? _perfKey;
        return key is not null && ModeKeys.Contains(key) && ApplyModeCurve(key, announce: false);
    }
}
