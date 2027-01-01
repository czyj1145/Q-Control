using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using QControl.Core.Model;
using QControl.Core.Localization;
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

    /// <summary>当前活动的方案 GUID（`LocalAlloc` 出来的一块，调用方负责 LocalFree）。</summary>
    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr root, out IntPtr activePolicyGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr mem);

    /// <summary>读方案 / 子组 / 设置项的显示名；子组与设置项给 NULL 就是问**方案**本身的名字。</summary>
    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    private static extern uint PowerReadFriendlyName(IntPtr root, ref Guid scheme,
        IntPtr sub, IntPtr setting, StringBuilder? buffer, ref uint length);

    /// <summary>`PowerEnumerate` 的 `ACCESS_SCHEME`：枚举本机全部电源计划。</summary>
    private const uint AccessScheme = 16;

    /// <summary>枚举第 <paramref name="index"/> 条电源计划（16 字节 GUID）；没有更多项时返回非 0。</summary>
    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerEnumerate(IntPtr rootPowerKey, IntPtr schemeGuid,
        IntPtr subGroupOfPowerSettingsGuid, IntPtr powerSettingGuid, uint accessFlags, uint index,
        byte[] buffer, ref uint bufferSize);

    /// <summary>进程内切换当前用户的电源计划；0 = 成功。</summary>
    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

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

    /// <summary>`ERROR_MORE_DATA` —— 问尺寸时的正常返回（缓冲不够，但 required 已填好）。</summary>
    private const uint ErrorMoreData = 234;

    /// <summary>`ERROR_NO_MORE_ITEMS` —— PowerEnumerate 枚举到末尾的正常返回。</summary>
    private const uint ErrorNoMoreItems = 259;

    /// <summary>
    /// 当前活动方案的**显示名**（跟随系统语言）。读不到返回 null，调用方整行不显示。
    ///
    /// 为什么不解析注册表的 `FriendlyName`：系统自带方案在那儿是
    /// `@C:\WINDOWS\system32\powrprof.dll,-15,Balanced` 这种 MUI 资源引用（见 <see cref="SourceOf"/>），
    /// 直接摆到界面上就是一串路径。`PowerReadFriendlyName` 由系统解好，省掉这层猜测。
    ///
    /// 也不用 <see cref="List"/>：这个名字是硬件采集里顺手读的一路，只问当前方案名，
    /// 走 powrprof 是进程内一次调用，不用顺带枚举整张列表。
    /// </summary>
    public static string? ActiveSchemeName()
        => ActiveScheme() is { } guid ? SchemeName(guid) : null;

    /// <summary>一条计划的显示名（跟随系统语言）；读不到返回 null。</summary>
    private static string? SchemeName(Guid guid)
    {
        try
        {
            // 第一轮给空缓冲拿**字节数**（含结尾 NUL），第二轮才真读。
            var len = 0u;
            var sizing = PowerReadFriendlyName(IntPtr.Zero, ref guid, IntPtr.Zero, IntPtr.Zero, null, ref len);
            if (sizing is not (0 or ErrorMoreData) || len < 4) return null;

            var buf = new StringBuilder((int)(len / 2 + 2));
            if (PowerReadFriendlyName(IntPtr.Zero, ref guid, IntPtr.Zero, IntPtr.Zero, buf, ref len) != 0)
                return null;

            var name = buf.ToString().Trim();
            return name.Length > 0 ? name : null;
        }
        catch
        {
            return null;   // 接口不可用（理论上不会，powrprof 从 Vista 起就有）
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
        // 进程内枚举（PowerEnumerate）：跑一次 `powercfg /list` 要起一个子进程（几十毫秒），
        // 刷新列表和按名字解析都卡在这一下；powrprof 同一条 API 是微秒级。
        // 枚举拿不到（接口异常 / 返回空）才退回解析 `powercfg /list` 的老路。
        try
        {
            var plans = new JsonArray();
            var buf = new byte[16];
            for (uint index = 0; index < 64; index++)
            {
                uint size = (uint)buf.Length;
                var rc = PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                    AccessScheme, index, buf, ref size);
                if (rc == ErrorNoMoreItems) break;
                if (rc != 0 || size != buf.Length) return ListByPowerCfg();   // 异常：交给 powercfg 兜底
                var g = new Guid(buf);
                var guid = g.ToString();
                var row = new JsonObject
                {
                    ["guid"] = guid,
                    // 名字里偶尔带空格（"高性能 模式"），SchemeName 已去首尾空白
                    ["name"] = SchemeName(g) ?? guid,
                };
                if (SourceOf(guid) is { } src) row["source"] = src;
                plans.Add(row);
            }
            if (plans.Count > 0)
                return new JsonObject { ["plans"] = plans, ["active"] = ActiveScheme()?.ToString() };
        }
        catch
        {
            // 走到下面的 powercfg 兜底
        }
        return ListByPowerCfg();
    }

    /// <summary>解析 `powercfg /list` 的老路（进程内枚举不可用时的兜底）。</summary>
    private static JsonObject ListByPowerCfg()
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
    /// 切换电源计划。**必须看返回码**（2026-10-17 的教训）：
    /// `powercfg /setactive` 在「GUID 已删除 / 被安全软件拦 / 权限不足」时返回非 0，
    /// 旧实现写完就报 ok=True —— 界面提示已切换，系统实际没变。
    ///
    /// <para>
    /// 2026-12 起先走进程内 `PowerSetActiveScheme`（与 `powercfg /setactive` 同一个 API，
    /// 省掉每切一档起一个子进程的百毫秒）；返回非 0 才退回 `powercfg` 拿退出码与报错文案。
    /// 已经在用的那条直接算成功、不重放：界面切档按 GUID 直通时不再自己先查一遍在用哪条，
    /// 而 Windows 对「切到当前方案」也会整套重放（屏幕闪、亮度跳一下）。
    /// </para>
    /// </summary>
    public static JsonObject SetActive(string? guid)
    {
        var pinned = QControl.Core.Model.PowerPlanPick.PinnedGuid(guid);
        if (pinned is null)
            return new JsonObject { ["ok"] = false, ["error"] = Loc.T("非法 GUID") };

        var g = Guid.Parse(pinned);
        if (ActiveScheme() == g)
            return new JsonObject { ["ok"] = true, ["guid"] = pinned, ["unchanged"] = true };

        try
        {
            var target = g;
            if (PowerSetActiveScheme(IntPtr.Zero, ref target) == 0)
                return new JsonObject { ["ok"] = true, ["guid"] = pinned };
        }
        catch
        {
            // 落到 powercfg 兜底
        }

        var (code, _, err) = Shell.Run("powercfg", $"/setactive {pinned}");
        if (code != 0)
        {
            return new JsonObject
            {
                ["ok"] = false,
                ["guid"] = pinned,
                ["error"] = code is null
                    ? Loc.T($"powercfg 没跑起来：{err}")
                    : Loc.T($"powercfg /setactive 失败（返回 {code}）"),
            };
        }
        return new JsonObject { ["ok"] = true, ["guid"] = pinned };
    }

    // ================================================================ CPU 功耗调节
    //
    // 功率调校只有一条路：MSR（0x610 的 PL1/PL2、0x150 的六路欠压），经 PawnIO 的 IntelMSR 模块。
    // ⚠️ 2026-11-29 用户定：电源计划的 Turbo 开关 / 能效偏好（PERFBOOSTMODE / PERFEPP）整块删掉 ——
    //    那一套是"没有 ring0 通道时"的降级手段，现在有真通道了，留着只是多一个主人。

    /// <summary>
    /// 汇总「CPU 功耗」整块状态：真 PL1/PL2 + FIVR 六路电压偏移（都走 PawnIO 的 IntelMSR 模块）。
    /// `pl_available=false` 意味着驱动不在 ⇒ 界面把整块置灰并说清原因，绝不假装 PL 能调。
    ///
    /// ⚠️ 2026-11-28：**只留这一条通道**，Intel XTU 的桥接已整个删掉（用户定：不要多余依赖）。
    ///    现在只有 MSR，易失，开机由 CpuPowerBoot 重放。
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
            // ⚠️ 这是"同时运行时的兼容"，不是依赖：我们既不替它收尾，也不等它退出做别的事。
            ["ts_running"] = QControl.Hal.Msr.ThrottleStopGuard.IsRunning(),
            // XTU 只看它的程序进程：常驻服务（XTU3SERVICE）开不开软件都在跑，算进来界面永远显示接管。
            ["xtu_running"] = QControl.Hal.Msr.XtuGuard.IsRunning(),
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
            // 本次开机**固件（BIOS / XTU）写进 0x150 的偏移**：界面用它把「不偏移」讲清楚 ——
            // 配置里的 0 是"不叠加我们的偏移"，落成的就是这份值，不是清零。
            // null = 还没采到（同一开机的第二次启动不会再采，见 CpuPowerBoot.CaptureFirmwareOffsets）。
            ["bios_offsets"] = OffsetsJson(QControl.Hal.Msr.CpuPowerBoot.FirmwareOffsets),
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
        bool? enableWalls = null, bool recordWrites = true, bool clearVoltages = false,
        bool clearOwnedZero = false)
    {
        // ---- 0. ThrottleStop 在跑就拒绝 ----
        // 它与 PawnIO 的驱动互不干扰，但写的是同一批 MSR（0x610 / 0x150）：TS 按自己的 profile
        // 持续回写，实测我们写 70/70 W、六秒后读回 80/80 W。此时"写成功"是假象，不如直接说清。
        // ⚠️ 这是"同时运行时的兼容"，不是依赖 —— 我们只在它跑着的时候让路，不替它收尾、不等它退出。
        if (QControl.Hal.Msr.ThrottleStopGuard.IsRunning())
            return new JsonObject
            {
                ["ok"] = false,
                ["ts_running"] = true,
                ["source"] = "pawnio",
                ["error"] = Loc.T("ThrottleStop 正在运行：它会按自己的设定持续改写 MSR（功耗墙与电压都会被覆盖），")
                            + Loc.T("现在调了几秒后就会被改回去。请先退出 ThrottleStop，再在这里调整。"),
            };

        // XTU 同理，但它的表现不是持续回写，而是**在应用配置 / 系统恢复时**重写一遍：
        // 我们写完那一刻读回是对的，几秒后（或睡眠唤醒后）就被它改回去了。
        // 判定只认 XTU 程序进程（不含常驻服务）：服务自己不会去写 MSR，是程序在应用配置时下发的。
        if (QControl.Hal.Msr.XtuGuard.IsRunning())
            return new JsonObject
            {
                ["ok"] = false,
                ["xtu_running"] = true,
                ["source"] = "pawnio",
                ["error"] = Loc.T("Intel XTU 正在运行：它会在应用配置或系统恢复时改写同一批 MSR")
                            + Loc.T("（功耗墙与偏移电压都会被覆盖），这里改的值随后会被改回。")
                            + Loc.T("请先退出 XTU，再在这里调整。"),
            };

        var cur = QControl.Hal.Msr.PkgPowerLimitMsr.Read();
        var voltNow = QControl.Hal.Msr.FivrOffset.ReadAll();
        if (cur is null && voltNow is null)
            return new JsonObject { ["ok"] = false, ["error"] = Loc.T("没有可用的 MSR 通道（PawnIO / IntelMSR 模块不可用）") };

        // ---- 0b. PL2 < PL1 的组合一律拒绝（2026-11-29 用户定：不能只提示）----
        // ⚠️ 必须放在写电压**之前**：SetCpuLimit 是先写电压后写墙，等发现墙非法再回头，
        //    就已经留下"欠压生效了、墙没动"的半截状态。
        //    只在真的要动墙时判（pl1/pl2 至少一个给了值）：总开关关闭那次 `{null, null, 0…}`
        //    只是归零欠压，不该被旧配置里的一对非法墙挡住。
        //    只给了一个墙时，另一头按当前 MSR 补齐 —— 防止"只改 PL1、把 PL2 留在下面"溜过去。
        //    钳制后的目标墙在这里一次算好，0c（要不要记账）与第 2 步（写墙）共用。
        int? wantPl1 = null, wantPl2 = null;
        if (cur is { } wallNow && (pl1Watts is not null || pl2Watts is not null))
        {
            wantPl1 = QControl.Core.Power.CpuPowerLimit.ClampPl1(pl1Watts ?? wallNow.Pl1Watts, wallNow.Pl1Watts);
            wantPl2 = QControl.Core.Power.CpuPowerLimit.ClampPl2(pl2Watts ?? wallNow.Pl2Watts, wallNow.Pl2Watts);
            if (QControl.Core.Power.CpuPowerLimit.PairError(wantPl1.Value, wantPl2.Value) is { } pairError)
                return new JsonObject
                {
                    ["ok"] = false,
                    ["pl_pair_invalid"] = true,
                    ["pl1_w"] = wantPl1,
                    ["pl2_w"] = wantPl2,
                    ["pl_available"] = true,
                    ["source"] = "pawnio",
                    ["error"] = pairError,
                };
        }

        // ---- 0c. 先算清这一趟到底要写什么 ----
        // 电压：过 ResolveWrite 后非 null，且与当前读回不一致（±1 mV 内视为已在位，不再重复写）。
        // 功耗墙：给了 pl1/pl2、0x610 没被锁、且钳制后的目标（瓦数或使能位）与现值不同。
        // 什么都不用写的请求（六路全「不偏移」/ 值已在位且墙没动 / 墙被锁着）不记待确认：
        // 否则一次空应用就留下 60 秒窗口，进程在这期间被杀会被下次启动判成未确认写入 ——
        // 白白回滚一次并关掉 CPU 调校总开关。
        var zeroSkipped = new List<string>();
        var zeroCleared = new List<string>();
        var voltSteps = new List<(QControl.Hal.Msr.FivrPlane Plane, int WriteMv, bool Already)>();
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

            // ⚠️ 0（「不偏移」）= **什么都不写**。以前发 0 会把 BIOS / XTU / TS 设的偏移
            //    抹掉（电压升高、温度上去），而且每次开机重放都再清一遍（2026-12-13 用户定）。
            if (QControl.Core.Power.CpuVoltageLimit.ResolveWrite(v, clearVoltages) is not { } write)
            {
                // 切套 / 重放路径（clearOwnedZero）：这一路配置是「不偏移」，但硬件里的
                // 负偏移可能是**上一套由本程序写入的残留**（当前读回 == 已确认提交值）。
                // 自己写的自己清：只有这种残留才把 0 真的写下去；外部设定（BIOS / XTU / TS）、
                // 读不到的、我们没写过的，一律维持「不写」。
                if (clearOwnedZero && v == 0
                    && QControl.Core.Power.CpuVoltageLimit.OwnedResidue(
                        voltNow?.Of(plane), CommittedMv(plane)))
                {
                    voltSteps.Add((plane, 0,
                        QControl.Core.Power.CpuVoltageLimit.AlreadyAt(voltNow?.Of(plane), 0)));
                    zeroCleared.Add(PlaneName(plane));
                }
                else
                {
                    zeroSkipped.Add(PlaneName(plane));
                }
                continue;
            }

            var curMv = voltNow?.Of(plane);
            voltSteps.Add((plane, write, QControl.Core.Power.CpuVoltageLimit.AlreadyAt(curMv, write)));
        }

        // 用与 PkgPowerLimitMsr.Write 同一套位级判据：解出来的整数瓦数相等不代表寄存器不用动。
        var willWritePl = cur is { Locked: false } wallOpen && wantPl1 is { } w1 && wantPl2 is { } w2
                          && QControl.Hal.Msr.PkgPowerLimitMsr.NeedsWrite(wallOpen, w1, w2, enableWalls);
        var willWrite = willWritePl || voltSteps.Any(s => !s.Already);

        // ---- 0d. 写之前先落一笔"待确认"日志（2026-12-02）----
        // 顺序必须是「先记账、后写 MSR」：欠压压过头会当场蓝屏，那时已经没有机会再记账了。
        // 记不上（盘满）也照写 —— 失去的只是"下次开机自动回退"这一层，不该因此拒绝用户的调整。
        //
        // ⚠️ `recordWrites: false` 只给**重放**用（开机 / 唤醒把已确认的配置再写一遍）：
        //    重放的值在 60 秒确认期里本来就不该被当成"一次新冒险" —— 记了会留下一个假 pending，
        //    那个窗口内任何一次进程重启（双击图标起第二个实例、覆盖安装、自检实例）都会被
        //    下次启动判成"同一次开机内被强杀"，把用户的总开关关掉（2026-12-06 反馈的
        //    "开机后 CPU 配置有时候是关着的"）。真正的连环崩风险由 BugcheckProbe 的蓝屏硬证据兜。
        // ⚠️ `willWrite` 为假（没有任何一条真的会发出去）时同样不记：见 0c。
        if (recordWrites && willWrite) QControl.Hal.Msr.CpuPowerBoot.BeginChange();

        // ---- 1. 电压偏移 ----
        // ⚠️ 逐路记**实际写进去的钳制值**，而不是最后拿原始入参去落盘：
        //    入参可能超出 [-150, 0] 被 Clamp 过，硬件里是钳制后的值；
        //    拿原始值记账会让下次开机重放一个从没写过的数（2026-12-06 审查 B5）。
        int? wroteCore = null, wroteCache = null, wroteGt = null,
             wroteGtUnslice = null, wroteSa = null, wroteECache = null;
        // 写后读回（或"已在位"那一路的当前值）：回包用它回填六路，末尾不再整轮重读。
        int? readCore = null, readCache = null, readGt = null,
             readGtUnslice = null, readSa = null, readECache = null;
        var wroteAnyVolt = false;

        // 某一路失败**不能**直接返回：前面已经写进硬件的平面必须照样记账，
        // 否则持久化记录与硬件真实状态脱节（下次开机就按旧值重放）——
        // 也不能对用户说"失败"就完事，得说清哪几路已经生效了。
        string? voltError = null;
        string? blockSource = null;
        var voltFailed = false;
        QControl.Hal.Msr.FivrPlane? failedPlane = null;
        int? failedWantedMv = null, failedReadbackMv = null;

        foreach (var (plane, write, already) in voltSteps)
        {
            if (voltFailed) break;      // 已经失败过：后面的不再往下写，免得一路失败带走一片

            int? got;
            if (already)
            {
                // 目标与当前读回已经在 ±1 mV 内：不再重复写。省的不只是一次 MSR 事务 ——
                // 功耗墙被固件锁住时自动重试每 30 秒来一趟，以前会把六路欠压原样重写一遍。
                got = voltNow?.Of(plane);
            }
            else
            {
                var (okV, nowV, errV) = QControl.Hal.Msr.FivrOffset.Write(plane, write);
                if (!okV)
                {
                    voltFailed = true;
                    voltError = errV ?? "设置电压失败";
                    failedPlane = plane;
                    failedWantedMv = write;
                    failedReadbackMv = nowV;
                    break;
                }
                got = nowV;
            }

            // 已经在位（本次跳过写）同样算"已生效"：它本来就在硬件里，配置与日志要把它记下来。
            wroteAnyVolt = true;
            // 记的就是写进去的那个值：负值，或切套清残留时真的写下去的 0。
            switch (plane)
            {
                case QControl.Hal.Msr.FivrPlane.Core: wroteCore = write; readCore = got; break;
                case QControl.Hal.Msr.FivrPlane.Cache: wroteCache = write; readCache = got; break;
                case QControl.Hal.Msr.FivrPlane.Gt: wroteGt = write; readGt = got; break;
                case QControl.Hal.Msr.FivrPlane.GtUnslice: wroteGtUnslice = write; readGtUnslice = got; break;
                case QControl.Hal.Msr.FivrPlane.Sa: wroteSa = write; readSa = got; break;
                case QControl.Hal.Msr.FivrPlane.ECache: wroteECache = write; readECache = got; break;
            }
        }

        // 写成功才记下来（MSR 易失，不记就等于每次重启/唤醒都回到固件默认）。
        // 部分成功也记那几路 —— SaveVoltages 对 null 是"保持原记录"，正好对上"这一路没写"。
        if (wroteAnyVolt)
            QControl.Hal.Msr.CpuPowerBoot.SaveVoltages(
                wroteCore, wroteCache, wroteGt, wroteGtUnslice, wroteSa, wroteECache);

        string? voltApplied = null;
        var undervoltBlocked = false;
        if (voltFailed)
        {
            var done = new List<string>();
            if (wroteCore is { } v1) done.Add($"core {v1}");
            if (wroteCache is { } v2) done.Add($"cache {v2}");
            if (wroteGt is { } v3) done.Add($"gt {v3}");
            if (wroteGtUnslice is { } v4) done.Add($"gt_unslice {v4}");
            if (wroteSa is { } v5) done.Add($"sa {v5}");
            if (wroteECache is { } v6) done.Add($"e_cache {v6}");
            var applied = done.Count > 0 ? string.Join(" / ", done) : null;
            var blocked = voltError?.Contains(
                QControl.Hal.Msr.FivrOffset.ProtectionErrorTag, StringComparison.OrdinalIgnoreCase) == true;
            blockSource = blocked
                ? QControl.Hal.Msr.UndervoltBlockProbe.Wire(QControl.Hal.Msr.UndervoltBlockProbe.Detect())
                : null;

            // 普通「应用」请求失败即止步，不动功耗墙；
            // 显式清零请求（复位 / 恢复出厂 / 关总开关补交）要继续走到功耗墙：见 ContinueWallAfterVoltFailure。
            if (!ContinueWallAfterVoltFailure(clearVoltages))
            {
                // 如实回报：哪几路已经在硬件里生效（值一并带回），哪一路失败。
                var fail = new JsonObject
                {
                    ["ok"] = false,
                    ["pl_available"] = cur is not null,
                    ["source"] = "pawnio",
                    ["volt_available"] = voltNow?.Complete ?? false,
                    ["volt_written"] = wroteAnyVolt,
                    ["volt_applied"] = applied,
                    ["volt_failed"] = true,
                    ["undervolt_blocked"] = blocked,
                    ["error"] = (wroteAnyVolt ? Loc.T($"部分电压已生效（{string.Join(" / ", done)}），") : "")
                                + voltError,
                };
                AttachUndervoltFailureDetail(fail, failedPlane, failedWantedMv, failedReadbackMv, blockSource);
                return fail;
            }

            voltApplied = applied;
            undervoltBlocked = blocked;
        }

        // 「不偏移」那几路一个字节都没写 —— 这是**正常结果**（用户要的就是"不干预"），
        // 不能报成失败：否则界面上点「应用」会得到一句错，采样线程也会每 30 秒重试一次。
        var zeroOnly = !wroteAnyVolt && zeroSkipped.Count > 0;

        // ---- 2. PL1 / PL2 ----
        JsonObject result;
        var wallApplied = false;
        string? wallError = null;
        if (cur is not { } now)
        {
            wallError = Loc.T("读不到 MSR 0x610");
            result = new JsonObject
            {
                ["ok"] = wroteAnyVolt || zeroOnly,
                ["pl_available"] = false,
                ["source"] = "pawnio",
            };
            if (!wroteAnyVolt && !zeroOnly) result["error"] = wallError;
        }
        else if (pl1Watts is null && pl2Watts is null)
        {
            // 只改电压：功耗墙一个字节都不动。
            // ⚠️ 不能走下面"用当前值补齐"的分支 —— 那会把寄存器里的现值（很可能是
            //    ThrottleStop 或别的工具留下的）原样写回，还记成"Q-Control 设的墙"，
            //    下次开机就按这份值重放（2026-12-03 把 TS 的 80 W 写进了 cpu-power.json）。
            //    "没传墙"≠"把当前墙写一遍"，这两件事必须分开。
            result = new JsonObject
            {
                ["ok"] = wroteAnyVolt || zeroOnly,
                ["pl_available"] = true,
                ["pl1_w"] = now.Pl1Watts,
                ["pl2_w"] = now.Pl2Watts,
                ["pl1_enabled"] = now.Pl1Enabled,
                ["pl2_enabled"] = now.Pl2Enabled,
                ["locked"] = now.Locked,
                ["source"] = "pawnio",
                ["walls_untouched"] = true,
            };
            if (!wroteAnyVolt && !zeroOnly) result["error"] = Loc.T("没有可写入的项");
        }
        else if (now.Locked)
        {
            wallError = Loc.T("MSR 0x610 被固件锁定");
            result = new JsonObject
            {
                ["ok"] = false,
                ["pl_available"] = true,
                ["pl1_w"] = now.Pl1Watts,
                ["pl2_w"] = now.Pl2Watts,
                ["locked"] = true,
                ["source"] = "pawnio",
                ["error"] = wallError,
            };
        }
        else
        {
            // 钳制后的目标墙在 0b 已算好（同一对值，不重算）：当前值参与上限 ——
            // 别的机型原厂墙可能比默认量程高（如 PL2 200 W），用固定 175 当上限会把"原样写回"变成"偷偷改小"。
            var pl1 = wantPl1 ?? now.Pl1Watts;
            var pl2 = wantPl2 ?? now.Pl2Watts;

            var (ok, after, error) = QControl.Hal.Msr.PkgPowerLimitMsr.Write(pl1, pl2, enableWalls);
            if (ok) QControl.Hal.Msr.CpuPowerBoot.Save(pl1, pl2);
            wallApplied = ok;
            if (!ok) wallError = error ?? Loc.T("写 MSR 0x610 失败");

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
        // 起始快照（voltNow）+ 每一路写后读回（read*）已经覆盖六路，不再整轮重读（省 12 次 MSR 事务）。
        // 只有起始快照没读到时（voltNow 为 null）才回退整读：那时手里没有未写几路的真值。
        var voltAfter = voltNow is { } vn
            ? new QControl.Hal.Msr.FivrOffsetValues(
                Core: readCore ?? vn.Core,
                Gt: readGt ?? vn.Gt,
                Cache: readCache ?? vn.Cache,
                GtUnslice: readGtUnslice ?? vn.GtUnslice,
                Sa: readSa ?? vn.Sa,
                ECache: readECache ?? vn.ECache)
            : QControl.Hal.Msr.FivrOffset.ReadAll();
        result["volt_available"] = voltAfter?.Complete ?? false;
        result["core_offset_mv"] = voltAfter?.Core;
        result["cache_offset_mv"] = voltAfter?.Cache;
        result["gt_offset_mv"] = voltAfter?.Gt;
        result["gt_unslice_offset_mv"] = voltAfter?.GtUnslice;
        result["sa_offset_mv"] = voltAfter?.Sa;
        result["e_cache_offset_mv"] = voltAfter?.ECache;
        // ⚠️ 墙的写入结果**不能代表电压**：顺序是先写电压后写墙，墙被固件锁死 / 写失败时
        //    六路欠压其实已经生效了。调用方（CpuConfigSet）据此仍要保存电压，否则下一次
        //    重放会按旧配置把刚写进去的电压冲掉（2026-11-29）。
        result["volt_written"] = wroteAnyVolt;
        // 请求了「不偏移」的那几路：一个字节都没写（不是失败，也不清零）。
        if (zeroSkipped.Count > 0)
            result["volt_zero_skipped"] = new JsonArray(
                zeroSkipped.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray());
        // 切套清残留：这几路真的把本程序上一套写入的欠压写回了 0（外部设定不会被碰）。
        if (zeroCleared.Count > 0)
            result["volt_zero_cleared"] = new JsonArray(
                zeroCleared.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray());
        if (voltFailed)
        {
            // 显式清零请求里电压被固件拒收（如 Undervolt Protection）：0x150 与 0x610 是两组
            // 独立寄存器，功耗墙已按请求交回；按部分完成回报并保留欠压未清零的原因。
            ApplyVoltFailureOutcome(result,
                wallRequested: pl1Watts is not null || pl2Watts is not null,
                wallApplied: wallApplied,
                wallError: wallError,
                voltError: voltError,
                undervoltBlocked: undervoltBlocked,
                voltApplied: voltApplied);
            AttachUndervoltFailureDetail(result, failedPlane, failedWantedMv, failedReadbackMv, blockSource);
        }
        return result;
    }

    /// <summary>把失败那一路的平面 / 目标值 / 读回值 / 拦截来源附到回包，供界面给出准确的欠压被拒说明。</summary>
    public static void AttachUndervoltFailureDetail(
        JsonObject result, QControl.Hal.Msr.FivrPlane? plane, int? wantedMv, int? readbackMv,
        string? blockSource = null)
    {
        if (plane is null) return;
        result["undervolt_failed_plane"] = plane.Value.ToString();
        result["undervolt_wanted_mv"] = wantedMv;
        result["undervolt_readback_mv"] = readbackMv;
        if (blockSource is not null) result["undervolt_block_source"] = blockSource;
    }

    /// <summary>
    /// 电压写入失败后是否仍继续交回功耗墙。
    /// 普通「应用」请求失败即止步、不动墙（避免把半截请求当成功）；
    /// 显式清零请求（「复位」/ 恢复出厂 / 关总开关补交）必须继续：0x150 与 0x610 是两组独立寄存器，
    /// 固件拒收欠压清零（如 Undervolt Protection）不应连累功耗墙交回固件。
    /// </summary>
    public static bool ContinueWallAfterVoltFailure(bool clearVoltages) => clearVoltages;

    /// <summary>
    /// 显式清零请求里电压写入失败时的回包收尾：功耗墙写成按完成回报（ok=true），
    /// 保留 volt_failed / volt_error / undervolt_blocked 说明欠压未清零；
    /// 墙也没写成时 ok=false，错误说明同时带上电压与功耗墙两头的原因。
    /// </summary>
    public static JsonObject ApplyVoltFailureOutcome(
        JsonObject result, bool wallRequested, bool wallApplied, string? wallError,
        string? voltError, bool undervoltBlocked, string? voltApplied)
    {
        var wallOk = wallRequested && wallApplied;
        var reason = voltError ?? "设置电压失败";
        result["ok"] = wallOk;
        result["wall_written"] = wallOk;
        result["volt_failed"] = true;
        result["volt_error"] = reason;
        result["undervolt_blocked"] = undervoltBlocked;
        if (voltApplied is not null) result["volt_applied"] = voltApplied;
        if (wallOk)
        {
            result.Remove("error");
        }
        else
        {
            result["error"] = wallRequested && wallError is not null ? reason + "；" + wallError : reason;
        }
        return result;
    }

    /// <summary>回包里报"哪一路没动"用的名字（与配置键 / 界面一致）。</summary>
    private static string PlaneName(QControl.Hal.Msr.FivrPlane plane) => plane switch
    {
        QControl.Hal.Msr.FivrPlane.Core => "core",
        QControl.Hal.Msr.FivrPlane.Cache => "cache",
        QControl.Hal.Msr.FivrPlane.Gt => "gt",
        QControl.Hal.Msr.FivrPlane.GtUnslice => "gt_unslice",
        QControl.Hal.Msr.FivrPlane.Sa => "sa",
        QControl.Hal.Msr.FivrPlane.ECache => "e_cache",
        _ => "?",
    };

    /// <summary>
    /// 已确认提交记录里这一路的写入值（切套清残留的对照基准）。
    /// 没提交过 / 没写过返回 null —— <see cref="QControl.Core.Power.CpuVoltageLimit.OwnedResidue"/>
    /// 会把它当成"不是我们的残留"，维持不写。
    /// </summary>
    private static int? CommittedMv(QControl.Hal.Msr.FivrPlane plane)
    {
        var c = QControl.Hal.Msr.CpuPowerBoot.CommittedValues;
        return plane switch
        {
            QControl.Hal.Msr.FivrPlane.Core => c.CoreMv,
            QControl.Hal.Msr.FivrPlane.Cache => c.CacheMv,
            QControl.Hal.Msr.FivrPlane.Gt => c.GtMv,
            QControl.Hal.Msr.FivrPlane.GtUnslice => c.GtUnsliceMv,
            QControl.Hal.Msr.FivrPlane.Sa => c.SaMv,
            QControl.Hal.Msr.FivrPlane.ECache => c.ECacheMv,
            _ => null,
        };
    }

    /// <summary>固件基线 → 界面用的 JSON（null = 没采到）。键名与配置字段一致。</summary>
    private static JsonObject? OffsetsJson(QControl.Core.Power.CpuFirmwareOffsets? fw)
    {
        if (fw is not { } f) return null;
        return new JsonObject
        {
            ["core"] = f.Core,
            ["cache"] = f.Cache,
            ["e_cache"] = f.ECache,
            ["gt"] = f.Gt,
            ["gt_unslice"] = f.GtUnslice,
            ["sa"] = f.Sa,
        };
    }
}
