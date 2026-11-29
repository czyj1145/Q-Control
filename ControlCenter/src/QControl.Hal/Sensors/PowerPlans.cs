using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using QControl.Core.Model;
using QControl.Hal.Sys;

namespace QControl.Hal.Sensors;

/// <summary>
/// Windows 电源计划列表（`GET /api/power/plans`）。
///
/// 解析 `powercfg` 的输出：
/// <code>
///   powercfg /list
///   GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (平衡)
///   电源方案 GUID: ... (高性能) *
/// </code>
/// 三件事必须容忍（否则换个语言/版本就全空）：
///   ① 前缀词不固定（英文 `Power Scheme GUID:`、简中 `电源方案 GUID:`）⇒ 只认
///      `GUID:` 后面那 36 位 + 括号里的名字，前缀一律不管；
///   ② 当前方案用行尾的 `*` 标记，位置在括号**之后**；
///   ③ 输出编码是系统代码页，不是 UTF-8（见 `Sys/Shell.cs`）。
/// </summary>
public static partial class PowerPlans
{
    /// <summary>名字里的括号只能是"(平衡)"这种，不跨行、不贪婪。</summary>
    [GeneratedRegex(@"GUID:\s*([0-9a-fA-F\-]{36})\s*\((.+?)\)\s*(\*)?\s*$",
        RegexOptions.IgnoreCase)]
    private static partial Regex PlanLine();

    /// <summary>GUID 白名单：写操作前必须过这一关（`powercfg /setactive` 会拒绝坏 GUID，
    /// 但拒绝得晚，先自己拦掉更清楚）。</summary>
    public static bool IsGuid(string? s) => PowerPlanPick.IsGuid(s);

    /// <summary>
    /// 按名字挑一条的计划（同名多条时给确定性答案：正在用的 &gt; 系统自带 &gt; 第一条）。
    /// 规则本体在 <see cref="PowerPlanPick"/> —— 那里是纯字符串逻辑、有单测；
    /// 这里只是让调用方不必同时 import 两个命名空间。
    /// </summary>
    public static string? PickByName(IEnumerable<(string? Guid, string? Name)> plans,
                                     string? want, string? active, out int matches)
        => PowerPlanPick.PickByName(plans, want, active, out matches);

    public static bool IsStock(string? guid) => PowerPlanPick.IsStock(guid);

    /// <summary>
    /// 这条计划是谁造的 —— 读注册表里的 `FriendlyName`，判据是**名字的形态**：
    ///
    /// ```
    /// 平衡    @C:\WINDOWS\system32\powrprof.dll,-15,Balanced   ← MUI 资源引用（Windows 自带，跟随系统语言）
    /// 办公    办公                                            ← 写死的文本（创建它的程序填的）
    /// ```
    ///
    /// 为什么不用"GUID 在不在标准表里"（<see cref="IsStock"/>）：那是猜。
    /// 这条能直接答"它是不是 Windows 自带的"，而用户问的正是这个 ——
    /// 本机三条非系统计划（办公 / 游戏 / 高性能）的描述分别是「办公模式 / 游戏模式 / 狂暴模式」，
    /// 一眼就能看出是原厂 ControlCenter 开的档位。
    ///
    /// 返回 `"system"` / `"vendor"`；**读不到就返回 null**（界面不标）——
    /// 拿不准来源时宁可空着，也别把"我读不到"显示成"这是厂商的"。
    /// </summary>
    private static string? SourceOf(string guid)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(SchemesKey + "\\" + guid);
            if (key?.GetValue("FriendlyName") is not string name || name.Length == 0) return null;
            return name.StartsWith('@') ? "system" : "vendor";
        }
        catch
        {
            // 注册表读不到（权限 / 键被删）⇒ 不标，别猜
            return null;
        }
    }

    /// <summary>电源计划都挂在这个键下，每台机器一致（不是每用户方案）。</summary>
    private const string SchemesKey = @"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes";

    /// <summary>
    /// 一条计划的关键数值（**有效值**，已经算上继承）。
    ///
    /// 为什么不用注册表：`HKLM\…\PowerSchemes\&lt;guid&gt;` 下只有"自己覆盖过"的项 ——
    /// 本机 平衡 / 办公 / 游戏 三条在注册表里**一个值都没有**（继承 powrprof 的编译期默认），
    /// 直接读会得到空，而 `powercfg /query` 报的是 5% / 5%。所以要么跑 powercfg（每条一次，
    /// 百毫秒级），要么走 powrprof 的 `PowerReadACValueIndex`（进程内，微秒级，且同样返回合并后的有效值）。
    /// 选后者：5 条计划 × 6 个值 = 全在 1 毫秒内读完，还能放心在刷新时反复调。
    ///
    /// 任何一项读失败就是 `null`（界面那边整项不显示）—— 不拿默认值糊过去。
    /// </summary>
    public readonly record struct PlanValues(
        int? MinAc, int? MinDc, int? MaxAc, int? MaxDc, int? CoolAc, int? CoolDc,
        int? BrightAc = null, int? BrightDc = null)
    {
        /// <summary>一个值都没有 ⇒ 调用方当"读不到"处理。</summary>
        public bool Any => MinAc is not null || MinDc is not null || MaxAc is not null
                           || MaxDc is not null || CoolAc is not null || CoolDc is not null
                           || BrightAc is not null || BrightDc is not null;
    }

    // 与 powercfg 的别名一一对应（这几个 GUID 是微软固定值，不随语言变）
    private static readonly Guid SubProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static readonly Guid ThrottleMin = new("893dee8e-2bef-41e0-89c6-b55d0929964c");
    private static readonly Guid ThrottleMax = new("bc5038f7-23e0-4960-96da-33abaf5935ec");
    private static readonly Guid SysCoolPol = new("94d3a615-a899-4ac5-ae2b-e4d8f634367f");

    // CPU 功耗调节的两项（2026-11-26）。都在「处理器电源管理」子组下、都是隐藏项，
    // `powercfg /q` 默认列不出来 —— 只能走 powrprof 的 ValueIndex 接口读写。
    // ⚠️ PERFBOOSTMODE：0 = 禁用 Turbo（实测 80W → 20W），2 = Aggressive（本机默认）。
    private static readonly Guid BoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");
    // ⚠️ PERFEPP：能效偏好 0~100（本机默认 33），越大越省电。软调，别当硬上限用。
    private static readonly Guid PerfEpp = new("36687f9e-e3a5-4dbf-b1dc-15eb381c6863");

    // 「显示」子组里的「显示器亮度」（powercfg 的 SUB_VIDEO / VIDEONORMALLEVEL）——
    // 切档会切电源计划，而亮度是计划里的一项，所以界面要能直接看到每条计划是多少。
    private static readonly Guid SubVideo = new("7516b95f-f776-4464-8c53-06167f40cc99");
    private static readonly Guid VideoNormalLevel = new("aded5e82-b909-4619-9949-f5d71dac0bcb");

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr root, ref Guid scheme,
                                                     ref Guid sub, ref Guid setting, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr root, ref Guid scheme,
                                                     ref Guid sub, ref Guid setting, out uint value);

    // 写入端（「CPU 功耗调节」用，2026-11-26）：改的是电源方案里的索引，不是 MSR。
    // ⚠️ 写 HKLM 下的 PowerSchemes 需要管理员 —— 控制中心本来就是 HighestAvailable 启动。
    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(IntPtr root, ref Guid scheme,
                                                      ref Guid sub, ref Guid setting, uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(IntPtr root, ref Guid scheme,
                                                      ref Guid sub, ref Guid setting, uint value);

    /// <summary>改完索引必须重新 apply 活动方案，Windows 才会当场认（否则要等下次切计划）。</summary>
    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr root, ref Guid scheme);

    /// <summary>当前活动的方案 GUID（`LocalAlloc` 出来的一块，调用方负责 LocalFree）。</summary>
    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr activePolicyGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    /// <summary>
    /// 当前活动方案的 GUID —— **进程内一次调用**，不起 `powercfg`。
    ///
    /// 为什么必须换成它（2026-11-28 晚）：`/api/power/cpu-limit` 是**每秒**读一次的状态口，
    /// 而它原来为了拿这个 GUID 去跑 `powercfg /list`（起进程 + 等输出，实测 15~60 ms）。
    /// 界面上"读 PL1/PL2 好慢"的另一半就是这个 —— 用户什么都不点，它在后台每秒起一个进程。
    /// 拿不到就回 null，调用方退回解析 `powercfg /list` 的老路（宁可慢，也不能读不到）。
    /// </summary>
    public static Guid? ActiveScheme()
    {
        try
        {
            if (PowerGetActiveScheme(IntPtr.Zero, out var p) != 0 || p == IntPtr.Zero) return null;
            try { return Marshal.PtrToStructure<Guid>(p); }
            finally { LocalFree(p); }
        }
        catch
        {
            return null;    // 老系统 / 接口不可用：交给老路
        }
    }

    /// <summary>读一条计划的处理器上下限、散热方式与屏幕亮度（交流 / 电池各一份）。</summary>
    public static PlanValues Values(string? guid)
    {
        if (!Guid.TryParse(guid, out var scheme)) return default;

        // ⚠️ `sub` 必须当参数传：早先写死 SubProcessor，加「显示」子组时只能再抄一份。
        static int? Read(bool ac, Guid scheme, Guid sub, Guid setting)
        {
            try
            {
                var set = setting;
                var rc = ac
                    ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out var v)
                    : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out v);
                return rc == 0 ? (int)v : null;      // 0 = ERROR_SUCCESS
            }
            catch
            {
                // 老系统没有这两个导出（Vista 起就有，理论上不会）⇒ 当读不到
                return null;
            }
        }

        return new PlanValues(
            Read(true, scheme, SubProcessor, ThrottleMin), Read(false, scheme, SubProcessor, ThrottleMin),
            Read(true, scheme, SubProcessor, ThrottleMax), Read(false, scheme, SubProcessor, ThrottleMax),
            Read(true, scheme, SubProcessor, SysCoolPol), Read(false, scheme, SubProcessor, SysCoolPol),
            Read(true, scheme, SubVideo, VideoNormalLevel), Read(false, scheme, SubVideo, VideoNormalLevel));
    }

    /// <summary>返回 `{"plans":[{"guid","name","source"}…],"active":guid|null}`。
    /// `source` 可能缺席（<see cref="SourceOf"/> 读不到时）—— 契约里它是可空的。
    /// ⚠️ 数值**不进**这个契约：只有界面用得上，走 <see cref="Values"/> 单独读，
    ///    别为了显示"5–100%"让 /api/power/plans 多背十几个字段。</summary>
    public static JsonObject List()
    {
        var plans = new JsonArray();
        string? active = null;

        foreach (var line in Shell.RunText("powercfg", "/list").Split('\n'))
        {
            var m = PlanLine().Match(line.TrimEnd('\r'));
            if (!m.Success) continue;

            var guid = m.Groups[1].Value;
            var row = new JsonObject
            {
                // ⚠️ 名字里偶尔带空格（"高性能 模式"），去首尾空白即可，别做别的清洗
                ["guid"] = guid,
                ["name"] = m.Groups[2].Value.Trim(),
            };
            if (SourceOf(guid) is { } src) row["source"] = src;
            plans.Add(row);

            if (m.Groups[3].Success) active = guid;
        }

        return new JsonObject { ["plans"] = plans, ["active"] = active };
    }

    /// <summary>
    /// 切换电源计划。**必须看退出码**（2026-10-17 的教训）：
    /// `powercfg /setactive` 在「GUID 已删除 / 被安全软件拦 / 权限不足」时返回非 0，
    /// 旧实现写完就报 ok=True —— 界面提示已切换，系统实际没变。
    /// </summary>
    public static JsonObject SetActive(string? guid)
    {
        if (!IsGuid(guid))
            return new JsonObject { ["ok"] = false, ["error"] = "非法 GUID" };

        var (code, _, err) = Shell.Run("powercfg", $"/setactive {guid}");
        if (code != 0)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["guid"] = guid,
                ["error"] = code is null
                    ? $"powercfg 没跑起来：{err}"
                    : $"powercfg /setactive 失败（返回 {code}）",
            };
        }
        return new JsonObject { ["ok"] = true, ["guid"] = guid };
    }

    // ================================================================ CPU 功耗调节
    //
    // ⚠️ 这里**不碰** PL1/PL2（MSR 0x610，用户态写不了：NtSystemDebugControl 恒返回
    //    STATUS_DEBUGGER_INACTIVE），也不用「最大处理器状态」（PROCTHROTTLEMAX）——
    //    后者写进去能读回来、读着一切正常，但在 Intel HWP 机器上**实际不生效**
    //    （2026-11-26 本机实测：设 30%，满负载仍跑 171~186% ≈ 3.9GHz / 80W）。
    //    真正管用的是 PERFBOOSTMODE（禁 Turbo）与 PERFEPP（能效偏好），见 CpuTuning。

    /// <summary>
    /// 汇总「CPU 功耗」整块状态：真 PL1/PL2 + FIVR 四路电压偏移（都走 PawnIO 的 IntelMSR 模块）
    /// + 降级手段（Turbo / 能效偏好）。
    /// `pl_available=false` 意味着驱动不在 ⇒ 界面只摆降级那一套，绝不假装 PL 能调。
    ///
    /// ⚠️ 2026-11-28：**只留这一条通道**，Intel XTU 的桥接已整个删掉（用户定：不要多余依赖）。
    ///    原来的双路是"XTU 优先、TS 退路"，两套各写各的（BIOS OC 表 vs MSR）⇒ 同一个旋钮两个主人，
    ///    出现过"写 70/70、六秒后读回 80/80"。现在只有 MSR，易失，开机由 CpuPowerBoot 重放。
    /// </summary>
    public static JsonObject CpuLimitState()
    {
        int? pl1 = null, pl2 = null;
        bool? pl1Enabled = null, pl2Enabled = null;
        var locked = false;
        var available = false;

        if (QControl.Hal.Msr.PkgPowerLimitMsr.Read() is { } t)
        {
            pl1 = t.Pl1Watts; pl2 = t.Pl2Watts; locked = t.Locked;
            // 使能位（bit15 / bit47）：0 = 这条墙不生效，但瓦数里照样留着上一次的值。
            // 必须报给界面，否则就成了"写着 110 W、CPU 根本不按它限"的假状态（2026-11-29）。
            pl1Enabled = t.Pl1Enabled; pl2Enabled = t.Pl2Enabled;
            available = true;
        }

        // 电压走 MSR 0x150（与 PL 同一台设备）。读不到就整块电压不显示。
        var volt = QControl.Hal.Msr.FivrOffset.ReadAll();

        var tuning = CpuTuningState();
        return new JsonObject
        {
            ["ok"] = true,
            // CPU 厂商（2026-11-28）：功耗墙与欠压是 Intel 专有 MSR，AMD 上 pl/volt 必然都不可用。
            // 界面靠这个字段把话说准（「不支持 AMD」而不是「通道不可用」—— 后者会让人去重装驱动）。
            // 认不出来就是 null，**不默认 intel**。
            ["cpu_vendor"] = QControl.Core.Power.CpuVendors.ToWire(
                QControl.Core.Power.CpuVendors.Classify(CpuSensors.VendorId)),
            ["pl_available"] = available,
            ["pl1_w"] = pl1,
            ["pl2_w"] = pl2,
            // null = 这一拍没读到（不是"未启用"）。界面只对明确的 false 做提示。
            ["pl1_enabled"] = pl1Enabled,
            ["pl2_enabled"] = pl2Enabled,
            ["locked"] = locked,
            ["source"] = available ? "pawnio" : "none",
            // ThrottleStop 在跑 ⇒ 它会持续把 MSR 改回自己的设定值。读照旧（读到的就是真值），
            // 但界面据此收起滑块、改成一行说明；写入侧见 SetCpuLimit 的拒绝分支。
            ["ts_running"] = QControl.Hal.Msr.ThrottleStopGuard.IsRunning(),
            // 不可用时的原因（界面拿它显示一行说明：宁可说清"为什么没有"，也别让控件凭空消失）
            ["tune_reason"] = available && volt is not null
                ? null
                : (QControl.Hal.Msr.MsrAccess.LastError
                   ?? (available ? "四路电压读不出来（模块不放行 0x150）" : "MSR 通道不可用")),
            // 六路电压偏移（mV，≤0）。本机当前：core -125 / gt -24 / cache -125 /
            // gt_unslice -24 / sa 0 / e_cache -125 —— 起点不是 0，
            // ⚠️ 但那是用户先前用 ThrottleStop 调的，不是出厂默认（2026-11-28 用户纠正）。
            ["volt_available"] = volt?.Complete ?? false,
            ["core_offset_mv"] = volt?.Core,
            ["cache_offset_mv"] = volt?.Cache,
            ["gt_offset_mv"] = volt?.Gt,
            ["gt_unslice_offset_mv"] = volt?.GtUnslice,
            ["sa_offset_mv"] = volt?.Sa,
            ["e_cache_offset_mv"] = volt?.ECache,
            ["boost"] = tuning["boost"]?.DeepClone(),
            ["epp"] = tuning["epp"]?.DeepClone(),
        };
    }

    /// <summary>
    /// 写 PL1 / PL2（瓦特）与四路电压偏移（mV）。
    ///
    /// 顺序：**电压先在，PL 在后** —— 两者是独立旋钮，但电压写失败更值得让用户看到
    /// （那是"欠压被固件拦了"这种结构性问题），不该被 PL 的成功掩盖。
    /// 范围钳制在 <see cref="QControl.Core.Power.CpuPowerLimit"/> / <see cref="QControl.Core.Power.CpuVoltageLimit"/>，
    /// 真写与读回校验都在 Hal 里（<see cref="QControl.Hal.Msr.PkgPowerLimitMsr.Write"/> /
    /// <see cref="QControl.Hal.Msr.FivrOffset.Write"/>）。
    /// </summary>
    public static JsonObject SetCpuLimit(
        int? pl1Watts, int? pl2Watts,
        int? coreMv = null, int? cacheMv = null, int? gtMv = null,
        int? gtUnsliceMv = null, int? saMv = null, int? eCacheMv = null,
        bool? enableWalls = null)
    {
        // ---- 0. ThrottleStop 在跑就拒绝 ----
        // 它与 PawnIO 的驱动互不干扰，但写的是同一批 MSR（0x610 / 0x150）：TS 按自己的 profile
        // 持续回写，实测我们写 70/70 W、六秒后读回 80/80 W。此时"写成功"是假象，不如直接说清。
        if (QControl.Hal.Msr.ThrottleStopGuard.IsRunning())
            return new JsonObject
            {
                ["ok"] = false,
                ["ts_running"] = true,
                ["source"] = "pawnio",
                ["error"] = "ThrottleStop 正在运行：它会按自己的设定持续改写 MSR（功耗墙与电压都会被覆盖），"
                            + "现在调了几秒后就会被改回去。请先退出 ThrottleStop，再在这里调整。",
            };

        var cur = QControl.Hal.Msr.PkgPowerLimitMsr.Read();
        var voltNow = QControl.Hal.Msr.FivrOffset.ReadAll();
        if (cur is null && voltNow is null)
            return new JsonObject { ["ok"] = false, ["error"] = "没有可用的 MSR 通道（PawnIO / IntelMSR 模块不可用）" };

        // ---- 1. 电压偏移 ----
        var wroteAnyVolt = false;
        foreach (var (plane, want) in new[]
                 {
                     (QControl.Hal.Msr.FivrPlane.Core, coreMv),
                     (QControl.Hal.Msr.FivrPlane.Cache, cacheMv),
                     (QControl.Hal.Msr.FivrPlane.Gt, gtMv),
                     (QControl.Hal.Msr.FivrPlane.GtUnslice, gtUnsliceMv),
                     (QControl.Hal.Msr.FivrPlane.Sa, saMv),
                     (QControl.Hal.Msr.FivrPlane.ECache, eCacheMv),
                 })
        {
            if (want is not { } mv) continue;

            var v = QControl.Core.Power.CpuVoltageLimit.Clamp(mv);
            var (okV, got, errV) = QControl.Hal.Msr.FivrOffset.Write(plane, v);
            if (!okV)
            {
                return new JsonObject
                {
                    ["ok"] = false,
                    ["pl_available"] = cur is not null,
                    ["source"] = "pawnio",
                    ["volt_available"] = voltNow?.Complete ?? false,
                    ["error"] = errV ?? "设置电压失败",
                };
            }
            _ = got;
            wroteAnyVolt = true;
        }

        // 写成功才记下来（MSR 易失，不记就等于每次重启/唤醒都回到固件默认）
        if (wroteAnyVolt)
            QControl.Hal.Msr.CpuPowerBoot.SaveVoltages(
                coreMv, cacheMv, gtMv, gtUnsliceMv, saMv, eCacheMv);

        // ---- 2. PL1 / PL2 ----
        JsonObject result;
        if (cur is not { } now)
        {
            result = new JsonObject
            {
                ["ok"] = wroteAnyVolt,
                ["pl_available"] = false,
                ["source"] = "pawnio",
            };
            if (!wroteAnyVolt) result["error"] = "读不到 MSR 0x610";
        }
        else if (now.Locked)
        {
            result = new JsonObject
            {
                ["ok"] = false,
                ["pl_available"] = true,
                ["pl1_w"] = now.Pl1Watts,
                ["pl2_w"] = now.Pl2Watts,
                ["locked"] = true,
                ["source"] = "pawnio",
                ["error"] = "MSR 0x610 被固件锁定",
            };
        }
        else
        {
            // 当前值参与上限：别的机型原厂墙可能比默认量程高（如 PL2 200 W），
            // 用固定 175 当上限会把"原样写回"变成"偷偷改小"。
            var pl1 = QControl.Core.Power.CpuPowerLimit.ClampPl1(pl1Watts ?? now.Pl1Watts, now.Pl1Watts);
            var pl2 = QControl.Core.Power.CpuPowerLimit.ClampPl2(pl2Watts ?? now.Pl2Watts, now.Pl2Watts);

            var (ok, after, error) = QControl.Hal.Msr.PkgPowerLimitMsr.Write(pl1, pl2, enableWalls);
            if (ok) QControl.Hal.Msr.CpuPowerBoot.Save(pl1, pl2);

            result = new JsonObject
            {
                ["ok"] = ok,
                ["pl_available"] = true,
                ["pl1_w"] = after is { } p ? p.Pl1Watts : pl1,
                ["pl2_w"] = after is { } q ? q.Pl2Watts : pl2,
                // 使能位原样带回去：值为 true 才是"这条墙真的在生效"。
                // 界面拿它判断"写进去了但没生效"（固件把这条墙关着）—— 那种情况不能报成成功。
                ["pl1_enabled"] = after?.Pl1Enabled,
                ["pl2_enabled"] = after?.Pl2Enabled,
                ["locked"] = after is { } c && c.Locked,
                ["source"] = "pawnio",
            };
            if (error is not null) result["error"] = error;
        }

        // ---- 3. 回包必须带电压现值：界面靠它渲染，不带就永远停在上一次的旧值 ----
        var voltAfter = QControl.Hal.Msr.FivrOffset.ReadAll();
        result["volt_available"] = voltAfter?.Complete ?? false;
        result["core_offset_mv"] = voltAfter?.Core;
        result["cache_offset_mv"] = voltAfter?.Cache;
        result["gt_offset_mv"] = voltAfter?.Gt;
        result["gt_unslice_offset_mv"] = voltAfter?.GtUnslice;
        result["sa_offset_mv"] = voltAfter?.Sa;
        result["e_cache_offset_mv"] = voltAfter?.ECache;
        return result;
    }


    /// <summary>读活动计划的 `PERFBOOSTMODE`（0 = 禁用 Turbo）与 `PERFEPP`（0~100）。</summary>
    public static JsonObject CpuTuningState()
    {
        // ⚠️ 先问系统"现在哪条计划是活动的"（进程内一次调用），**不要**为了这一条信息去跑
        //    `powercfg /list` 并解析它的输出 —— 这个函数在状态口上每秒被调一次（2026-11-28）。
        //    只有 PowerGetActiveScheme 不可用时才退回老路。
        var scheme = ActiveScheme();
        if (scheme is null)
        {
            var info = List();
            if (info["active"] is not JsonValue av || !av.TryGetValue<string>(out var guid)
                || !Guid.TryParse(guid, out var parsed))
            {
                return new JsonObject { ["ok"] = false, ["boost"] = null, ["epp"] = null };
            }
            scheme = parsed;
        }

        var boost = ReadIndex(scheme.Value, BoostMode);
        var epp = ReadIndex(scheme.Value, PerfEpp);

        return new JsonObject
        {
            ["ok"] = boost is not null && epp is not null,
            ["boost"] = boost is null ? null : JsonValue.Create(boost.Value > 0),
            ["epp"] = epp is null ? null : JsonValue.Create(epp.Value),
        };
    }

    private static int? ReadIndex(Guid scheme, Guid setting)
    {
        try
        {
            var sub = SubProcessor;
            var set = setting;
            var rc = PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, out var v);
            return rc == 0 ? (int)v : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 写 CPU 功耗调节的两项，**所有电源计划一起写**（切性能模式会换计划，
    /// 只写当前那条的话一切档就被换回默认值）。两个参数都可省，只写给了的那个。
    ///
    /// 回包：`{"ok", "boost", "epp", "applied", "failed"?}`，`boost`/`epp` 是**写完读回**的值
    /// （界面拿它渲染，不拿用户拖出来的数字糊）；一条都没写成功就带 `error`。
    /// </summary>
    public static JsonObject SetCpuTuning(bool? boost, int? epp)
    {
        var info = List();
        var plans = info["plans"] as JsonArray ?? new JsonArray();
        var applied = 0;
        var failed = new JsonArray();

        foreach (var node in plans)
        {
            if (node is not JsonObject o) continue;
            if (o["guid"] is not JsonValue jv || !jv.TryGetValue<string>(out var gs)) continue;
            if (!Guid.TryParse(gs, out var scheme)) { failed.Add(gs); continue; }

            var okRow = true;
            if (boost is { } b)
                okRow &= WriteIndex(scheme, BoostMode, (uint)QControl.Core.Power.CpuTuning.BoostValue(b));
            if (epp is { } e)
                okRow &= WriteIndex(scheme, PerfEpp, (uint)QControl.Core.Power.CpuTuning.ClampEpp(e));

            if (okRow) applied++;
            else failed.Add(gs);
        }

        // 索引写进注册表了，活动方案要再 apply 一次才当场生效。
        if (info["active"] is JsonValue av && av.TryGetValue<string>(out var ag)
            && Guid.TryParse(ag, out var active))
        {
            try { PowerSetActiveScheme(IntPtr.Zero, ref active); } catch { /* 不致命：下次切计划也会生效 */ }
        }

        var ok = applied > 0 && failed.Count == 0;
        var res = new JsonObject { ["ok"] = ok };

        // 回读真值：写完读什么就回什么；读不到给 null，界面据此退回上一次真值
        if (info["active"] is JsonValue a2 && a2.TryGetValue<string>(out var ags)
            && Guid.TryParse(ags, out var act))
        {
            var rb = ReadIndex(act, BoostMode);
            var re = ReadIndex(act, PerfEpp);
            res["boost"] = rb is null ? null : JsonValue.Create(rb.Value > 0);
            res["epp"] = re is null ? null : JsonValue.Create(re.Value);
        }
        else
        {
            res["boost"] = null;
            res["epp"] = null;
        }

        res["applied"] = applied;
        if (failed.Count > 0) res["failed"] = failed;
        if (applied == 0) res["error"] = "没有一条电源计划写入成功";
        return res;
    }

    private static bool WriteIndex(Guid scheme, Guid setting, uint value)
    {
        try
        {
            var sub = SubProcessor;
            var set = setting;
            var ac = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, value);
            var dc = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref sub, ref set, value);
            return ac == 0 && dc == 0;
        }
        catch
        {
            return false;
        }
    }
}
