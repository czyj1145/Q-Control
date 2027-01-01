using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Core.Devices;

/// <summary>
/// 一台机器的「能做什么」判定 —— **全项目唯一的写许可判定口**。
///
/// HAL / 界面 / HTTP 三处都问 <see cref="WritesAllowed"/>，不各自推。
/// 机型档案的只读视图：一份档案解析完就不再改，**不可变**。
/// 用户总闸（<see cref="EcOverride"/>）作为构造参数，改总闸 = 造一个新 Device。
///
/// 为什么做成不可变：总闸与 caps 分开缓存时，缓存必须同时记住"建缓存时的总闸值"，
/// 否则会出现「设置页关了 EC、散热页还在」（2026-10-18 踩过）。
/// 不可变以后这个坑从根上消失。
/// </summary>
public sealed class Device
{
    public JsonObject Raw { get; }
    public MatchResult? Reason { get; }
    /// <summary>用户总闸：null = 跟随档案，true/false = 用户在设置页的明确选择。</summary>
    public bool? EcOverride { get; }

    public string Id { get; }
    public string Name { get; }
    public string Vendor { get; }
    public string Mold { get; }
    public bool Verified { get; }

    /// <summary>
    /// **这台机器的型号名就是档案标定过的那台**（档案顶层 `calibrated_for` 命中本机 SMBIOS
    /// 型号名）。`Verified` 是档案的属性（"在某台参考机上标定过"），这个才是"本机"。
    ///
    /// <para>
    /// 为什么必须分开（2026-12-08 现场）：档案是按**模具家族**认领的 —— NL5 那份连
    /// `vendor_registry: ^NL5$` / 板号 / BIOS 里的模具码都算命中，于是同模具的别的型号
    /// （隐星 G15，老版 NL5 固件 + ControlCenter 3.0）也继承了 `verified: true`，
    /// 连带继承了「每拍读 `0x0207`」。那台固件不一定实现这条命令，EC 会卡在半条命令上，
    /// 用户看到的是关机要长按、拔电 30 秒 —— 而且**不打开原厂控制中心也照样卡**。
    /// </para>
    /// <para>
    /// 与 <see cref="MachineTrusted"/> 一起构成「本机可信」：EC 通信准入与 `0x0207` 的发放都看它。
    /// 用户总闸（<see cref="WritesAllowed"/>）仍是独立的写开关，两者是"与"的关系，不是替代。
    /// </para>
    /// </summary>
    public bool CalibratedForMachine { get; }

    /// <summary>
    /// 这份档案来自**用户档案目录**（`%ProgramData%\Q-Control\devices\*.json`）——
    /// 也就是「一键采集」在这台机器上采出来的那一份，或者用户自己为这台机器写的。
    ///
    /// <para>
    /// 它是**机器级**的证据：内置档案按模具家族认领，同一份会被别的型号继承；而用户目录里的
    /// 档案是"有人在这台机器上跑过一次采集"的产物。所以它和 <see cref="CalibratedForMachine"/>
    /// 一起构成 <see cref="MachineTrusted"/>，采集完重启就能用 EC，不必等内置档案。
    /// </para>
    /// </summary>
    public bool FromUserProfile { get; }

    /// <summary>
    /// **这台机器本身可信** = （档案验过 ∧ 型号名就是档案里 `calibrated_for` 那台）
    /// **或** 档案来自用户目录（本机采集 / 手写）。
    ///
    /// <para>
    /// 全项目唯一的「本机可信」判据口。两个用处：
    /// <list type="bullet">
    /// <item>`0x0207`（SYS 第三路）与第三路 UFA3 的发放 —— 见 <see cref="SysChannelAllowed"/>；</item>
    /// <item>**EC 通信的准入**（2026-12-08）：`AppState` 的传输闸门对不可信的机器一条命令都不发
    ///   （读也不发），只有用户主动跑「一键采集 / 观察」时才放行。现场依据：隐星 G15 只是把程序
    ///   打开、几秒内 EC 就卡死，之后 ACPI EC 事务（含关机那条）全部超时 —— 那台固件上的任何
    ///   一条命令都是在赌。</item>
    /// </list>
    /// </para>
    /// </summary>
    /// <summary>
    /// 本机可信（EC 通信准入）：通常来自「档案验过 ∧ 型号名命中 `calibrated_for`」或
    /// 用户档案，但按 SKU 升级档案时继承升级前那台的结论 —— 升级只换了更专用的命令表与
    /// 风扇路数，不代表这台机器忽然变成未适配。注意它**不**授予 `0x0207` 的信用，
    /// 后者仍看 <see cref="SysReadable"/>。
    /// </summary>
    public bool MachineTrusted => _machineTrusted;

    /// <summary>
    /// 本机身份本身足以放行 `0x0207`（SYS 第三路）：档案验过且型号名命中标定，或来自
    /// 本机采集。按 SKU 升级的档案不算 —— 它只是同一台已可信机器的命令表替换，不会
    /// 凭空多出「这台固件实现 0x0207」的证据。
    /// </summary>
    public bool SysReadable => (Verified && CalibratedForMachine) || FromUserProfile;

    private readonly bool _machineTrusted;

    /// <summary>
    /// 这次解析**到底有没有判过「这台机器」**（<see cref="MachineTrusted"/> 的依据是否成立）。
    ///
    /// <para>
    /// 只有 `DeviceResolver`（手上有 SMBIOS 身份）能给出 true；直接 `new Device(json)`
    /// 的调用方（单测、黄金样本、纯转换工具）拿不到身份 ⇒ false。
    /// 用途只有一个：**提示文案别撒谎** —— 没判过就不能对用户说"此机型尚未完成适配"，
    /// 那会把一台可能标定过的机器说成未适配。判定本身（闸门）不看这个位。
    /// </para>
    /// </summary>
    public bool TrustKnown { get; }

    /// <summary>
    /// 本机可以发 `0x0207`（SYS 第三路）= 档案验过 **且** 型号名就是标定过的那台。
    /// 这是**必要条件**，不是充分条件 —— 最终还要 `SysChannelAllowed`（本来就得是三风扇）。
    /// </summary>

    /// <summary>
    /// **这台机器到底允不允许碰第三路**（读 `0x0207`、给 UFA3 下发目标转速）。
    ///
    /// <para>
    /// 三个条件全中才算：**本机可信**（见 <see cref="MachineTrusted"/>）∧ **档案自己声明了三风扇**
    /// （`Fans >= 3` 且 `FansSource` 是 `profile` 或 `gpu`）。
    /// </para>
    /// <para>
    /// `gpu` 为什么算声明（2026-12-12）：同一型号、同一个 SKU 也可能装不同代显卡，风扇数跟着显卡走
    /// —— 隐星 G16 的 50 系三风扇、40 系两风扇，SMBIOS 与 SKU 完全一样。这张映射是作者按机型
    /// 配置写的（`ec.fans_by_gpu`），判出来的是"这台装了什么显卡"，比 SKU 的"属于哪个档"更接近硬件事实。
    /// 按 SKU 判上来的（`sku`）仍然不算。
    /// </para>
    /// <para>
    /// 为什么这么严（2026-12-08）：`0x0207` 是原厂"按 SKU 有条件才发"的命令，
    /// 对着不认它的固件每拍发一条，EC 会卡在半条命令上，之后整条 ACPI EC 事务链
    /// （含关机）一起等超时 —— 用户看到的是关机要长按、拔电 30 秒。
    /// 同模具的别的型号（隐星 G15）与"靠 SKU 判成三路"的机器都不该替它们赌这一下，
    /// 宁可少一个 SYS 圈：要它就给这台机器自己一份三风扇的档案（跑一键采集）。
    /// </para>
    /// <para>
    /// 写侧同样用它：不是这台机器的第三路，就不给 UFA3 下发转速（写 0xFF
    /// = 固件语义里的"这一路别动"）。
    /// </para>
    /// </summary>
    public bool SysChannelAllowed
        => SysReadable && Ec.Fans >= 3
           && (string.Equals(Ec.FansSource, "profile", StringComparison.Ordinal)
               || string.Equals(Ec.FansSource, "gpu", StringComparison.Ordinal));
    /// <summary>档案层面的写入许可（未写则跟随 verified）。**不是**最终判据。</summary>
    public bool ProfileWrites { get; }
    public EcSpec Ec { get; }
    public IReadOnlyList<string> Notes { get; }
    public IReadOnlyList<string> MatchedBy { get; }

    /// <summary>
    /// 这台机器的**固件功耗墙**（`power.firmware_pl`，一对 W）。null = 档案没记录。
    ///
    /// ⚠️ 是**机器级**的一个值，不是"每档一对"（2026-11-29 真机标定：让原厂 ControlCenter 自己
    ///    切办公 / 游戏 / 狂暴，`0x610` 全程不变 ⇒ 固件不按档写这个寄存器；每档限功率是 EC/VRM 压的）。
    ///    "三档原厂墙"那个建模是错的，别再改回去。
    /// ⚠️ 拿到 null 时**不许退回任何内置数字**（35/55/110 是各档实测功耗，不是墙）。
    ///    正确行为是"不动功耗墙 + 把话说清"，见 <see cref="CpuFirmwarePl"/> 的注释。
    /// </summary>
    public (int Pl1, int Pl2)? FirmwarePl()
        => QControl.Core.Power.CpuFirmwarePl.Of(Raw["power"]);

    /// <summary>
    /// AMD 功耗写入白名单（`power.amd_ppt`）。null = 档案没声明 / 写坏。
    /// 是否最终可写还要过 <see cref="Verified"/>、<see cref="CalibratedForMachine"/>、
    /// 管理员、原厂进程与硬件身份匹配；这里只做档案解析。
    /// </summary>
    public QControl.Core.Power.AmdPowerDeviceProfile? AmdPowerProfile()
        => QControl.Core.Power.AmdPowerDeviceProfile.FromPower(Raw["power"]);

    /// <summary>
    /// 该档 **BIOS/DPTF 动态维护的 PL1**（`power.dptf_pl1_by_mode[档]`，W）。null = 档案没记。
    ///
    /// 与 <see cref="FirmwarePl"/> 是两回事：那个是 MSR `0x610` 里的机器级一对值（原厂切档不动它）；
    /// 这个是原厂按档改的那一份（BIOS/DPTF 动态 PL1），CPU 取两者更严的一个。
    /// 用途只有一个：MSR 调得比它高时，在界面上说清"再高也不会生效"。
    /// </summary>
    public int? DptfPl1For(string? modeKey)
        => QControl.Core.Power.CpuFirmwarePl.DptfPl1Of(Raw["power"], modeKey);

    /// <summary>
    /// 键盘之外的独立灯珠（`ec.kb_extra_lights`，名字 → EC 0x0100 槽位地址）。
    /// 目前只认 `logo` / `tail`；**当前只有猎刃16 声明了 Logo**，没有机型声明尾灯。
    /// 它们**不属于键盘 A/B/C 分区**，不进 `caps.kb_zones`；没声明的机型返回空表。
    /// <para>
    /// ⚠️ 档案里写了地址 ≠ 这台机器一定有那颗灯，还要过 <see cref="ExtraLightsByProfile"/>：
    /// 按 SKU 升级过来的档案不算"识别到有灯"，见那里的说明。
    /// </para>
    /// </summary>
    public IReadOnlyDictionary<string, int> ExtraLightAddrs
        => ExtraLightsByProfile ? _extraLightsDeclared : EmptyExtraLights;

    private static readonly IReadOnlyDictionary<string, int> EmptyExtraLights
        = new Dictionary<string, int>(StringComparer.Ordinal);

    private readonly IReadOnlyDictionary<string, int> _extraLightsDeclared;

    /// <summary>
    /// 这台机器**按身份判定**该不该有独立灯珠 —— 也就是最终结论，没有用户开关覆盖。
    ///
    /// <para>
    /// 为什么要跟风扇路数分开：`ec.kb_extra_lights` 写在机型档案里，而机型档案可能是
    /// **按 EC SKU 升级**过来的（三风扇 ⇒ 猎刃16）。但同模具的三风扇机不一定都有 Logo ——
    /// 让「风扇几路」连带决定「有没有灯」，就会给没灯的机器画出一个 Logo 色块。
    /// 所以这里单独一个位：只有名字（SMBIOS 品牌+型号）直接命中档案时才为 true。
    /// </para>
    /// <para>
    /// 2026-11-18 用户要求去掉设置页那个「自动 / 强制开 / 关」三态：识别到就该有效果，
    /// 识别不到就不该出现 —— 不该让用户去纠正软件的判断。真机名字没认出来但确实有灯的，
    /// 靠档案修（改 `match` 正则或放 `%ProgramData%\Q-Control\devices\*.json`），不靠开关。
    /// </para>
    /// </summary>
    public bool ExtraLightsByProfile { get; }

    /// <summary>
    /// 所有写灯/画灯路径的判据。现在**就等于身份判定结果**（保留这个名字是为了让调用点
    /// 一眼看出"这是生效值、不是档案里写了什么"）。
    /// </summary>
    public bool ExtraLightsAllowed => ExtraLightsByProfile;

    /// <summary>档案声明了灯珠、但这次没给 —— 诊断用（"不是没做，是没敢给"）。</summary>
    public bool ExtraLightsGated => _extraLightsDeclared.Count > 0 && !ExtraLightsAllowed;

    public Device(JsonObject raw, MatchResult? reason = null, bool? ecOverride = null,
                  bool extraLightsByProfile = true, bool calibratedForMachine = false,
                  bool fromUserProfile = false, bool trustKnown = false,
                  bool? machineTrusted = null)
    {
        Raw = raw ?? new JsonObject();
        Reason = reason;
        EcOverride = ecOverride;
        CalibratedForMachine = calibratedForMachine;
        FromUserProfile = fromUserProfile;
        TrustKnown = trustKnown;

        Id = Str(Raw["id"]) ?? "unsupported";
        Name = Str(Raw["name"]) ?? Id;
        Vendor = Str(Raw["vendor"]) ?? "";
        Mold = Str(Raw["mold"]) ?? "";
        Verified = Truthy(Raw["verified"]);
        _machineTrusted = machineTrusted ?? ((Verified && CalibratedForMachine) || FromUserProfile);
        // 档案没写 writes_allowed 就跟随 verified —— 未验证的档案一律只读
        ProfileWrites = Raw.ContainsKey("writes_allowed")
            ? Truthy(Raw["writes_allowed"])
            : Verified;
        Ec = new EcSpec(Raw["ec"]);
        _extraLightsDeclared = ParseExtraLights(Raw["ec"] as JsonObject);
        // 没声明灯珠的档案，"有灯"这件事根本不成立 ⇒ 别把 ByProfile 记成 true 误导诊断
        ExtraLightsByProfile = extraLightsByProfile && _extraLightsDeclared.Count > 0;
        MatchedBy = reason?.Fields ?? [];
        Notes = Raw["notes"] is JsonArray na
            ? na.Select(n => Str(n) ?? "").Where(s => s.Length > 0).ToList()
            : [];
    }

    /// <summary>
    /// Caps / Summary 的静态树缓存。注意 <see cref="Ec"/> 的 <c>fans</c> 可能由
    /// <c>ApplySku</c> 在运行期升级（见 FanCountSkuTests），所以缓存必须按路数失效；
    /// 换总闸 / 按 SKU 换档案都造新 Device，各自的缓存天然独立。
    /// 对外返回 DeepClone，保持 JsonNode 单父约束与调用方可修改性。
    /// </summary>
    private sealed class StaticTrees(int fans, JsonObject caps, JsonObject summary)
    {
        public readonly int Fans = fans;
        public readonly JsonObject Caps = caps;
        public readonly JsonObject Summary = summary;
    }

    private StaticTrees? _trees;

    private StaticTrees CurrentTrees()
    {
        var fans = Ec.Fans;
        var cached = _trees;
        if (cached is not null && cached.Fans == fans) return cached;
        var caps = BuildCaps();
        var built = new StaticTrees(fans, caps, BuildSummary(caps));
        _trees = built;
        return built;
    }

    /// <summary>换一个用户总闸值，返回新实例（当前实例不变）。</summary>
    public Device WithEcOverride(bool? value)
        => new(Raw, Reason, value, ExtraLightsByProfile, CalibratedForMachine,
                  FromUserProfile, TrustKnown, _machineTrusted);

    /// <summary>
    /// 按 EC SKU 升级到更专用的同模具档案（`FamilyFallback.TryResolveBySku` 用）。
    /// 保留本机的 EC 准入（升级前后是同一台机器），但不继承独立灯珠、不继承 `0x0207` 的
    /// 标定信用（SKU 只说产线档位，说不出灯珠与固件实现）。
    /// </summary>
    public Device WithSkuUpgrade(DeviceProfile profile, MatchResult reason)
        => new(profile.Raw, reason, EcOverride,
               extraLightsByProfile: false,
               calibratedForMachine: false,
               fromUserProfile: false,
               trustKnown: TrustKnown,
               machineTrusted: MachineTrusted);

    /// <summary>这颗开关有没有意义：档案里得有命令表，没有就写不出去。</summary>
    public bool EcCapable => Ec.Has;

    /// <summary>开关的默认态：已验证机型 = 开，未适配 = 关。</summary>
    public bool EcDefault => ProfileWrites;

    /// <summary>
    /// 最终生效的写许可 = 有命令表 ∧（用户没选过 ? 档案允许 : 用户的选择）。
    /// </summary>
    public bool WritesAllowed
    {
        get
        {
            if (!Ec.Has) return false;          // 没有命令表：开关也救不了
            return EcOverride ?? ProfileWrites;
        }
    }

    /// <summary>被拦时给用户看的一句话（几种原因必须能分清，别糊成"未验证"）。</summary>
    public string DenyHint()
    {
        if (!Ec.Has)
            return $"本机没有可用的 EC 命令表（识别为「{Name}」），"
                 + "控制中心不会向 EC 写入任何东西。";
        // 未适配（这台机器没标定过）优先于"用户把开关关了"：前者连读取都不做。
        if (TrustKnown && !MachineTrusted)
        {
            var how = MatchedBy.Count > 0 ? string.Join("、", MatchedBy) : "无";
            return $"此机型「{Name}」尚未完成适配（识别依据：{how}），EC 读写已停用；"
                 + "请在「关于 › 机型适配」中执行「一键采集」，完成后重启本程序。";
        }
        if (ProfileWrites)
            return "EC 写入已在设置页关闭（「EC 控制」开关），风扇/背光/模式都不会下发。";

        // 档案本身不许写。两种来源要分开说：
        //   · 本机采集的档案（FromUserProfile）：可信但未复核 ⇒ 用户可以在设置页自己打开；
        //   · 其余（通用兜底 / 没判过本机身份的裸档案）⇒ 按"未适配"说，这是它本来的语义。
        if (FromUserProfile)
            return $"当前机型「{Name}」用的是本机采集的档案（未复核），EC 写入默认关闭。"
                 + "可在设置页「EC 控制」里打开。";

        var why = MatchedBy.Count > 0 ? string.Join("、", MatchedBy) : "无";
        return $"当前机型「{Name}」未适配，EC 写入默认关闭（识别依据：{why}）。"
             + "请在「关于 › 机型适配」中执行「一键采集」，完成后重启本程序启用。";
    }

    /// <summary>
    /// 机型档案声明的键盘分区数（`caps.kb_zones`，0 = 没声明 / 未知）。
    ///
    /// 这是"这台机器身上有几个分区"的权威答案：`presets.backlight.zones` 里超出这个数的条目
    /// 都不是它的分区 —— 探针往别的地址（本机 8 / 7）试色会把表撑大，
    /// 界面就按撑大的条数画了（2026-11-17 "怎么变成五区了"）。裁剪规则见 BacklightZones.Limit。
    /// </summary>
    public int KbZones => IntOf((Raw["caps"] as JsonObject)?["kb_zones"]);

    /// <summary>
    /// 键盘是不是**只有亮度、没有分区彩色**（`ec.backlight_mode: "brightness"`）。
    ///
    /// 代表机型：雷神 ZERO 2023（板号 NLZE，SKU 0x33）。那台的 EC 键盘灯只有一条白光灯带，
    /// 原厂控制台也只能调三档亮度，**一个分区都没有**（用户 2026-12-02 确认：连单区都没有）；
    /// 真正能调颜色的只有 Logo 灯 / 尾灯（`ec.kb_extra_lights`），且没有「流光溢彩」。
    ///
    /// ⚠️ 为什么要单独一个位、不靠 `kb_zones == 0` 判：`kb_zones = 0` 在别处的语义是
    ///    「这台机器没声明 / 未知」（<see cref="BacklightZones.Sanitize"/> 据此不裁表）。
    ///    把"已知没有分区"与"不知道有几个分区"混成一个 0，就会把未适配机型的
    ///    默认分区表当成本机分区画出来。所以"没有分区"必须有显式来源。
    /// </summary>
    public bool BacklightBrightnessOnly
        => Str((Raw["ec"] as JsonObject)?["backlight_mode"]) == "brightness";

    /// <summary>
    /// 这台机器的键盘背光**归不归我们写** —— 判据只有一个：档案里**有没有声明** `0x0100`
    /// （`ec.cmd.backlight`）。声明的机型（NL5 / 猎刃16 / ZERO）照旧可写；没声明的一律不写。
    ///
    /// <para>
    /// 为什么不另开一个 `backlight_mode: "none"` 之类的状态键：那会造出"有命令表、但又不许写"
    /// 这种自相矛盾的组合，两处判据迟早对不上。命令表本身就是最直白的声明 ——
    /// 没有这条命令，任何调用点连子命令号都拿不到（`EcHal.Sub` 直接抛），
    /// 下发口再挡一道只为把原因说清楚。
    /// </para>
    /// <para>
    /// 代表机型：七彩虹 隐星 G15（广达 NL5 模具、老版固件）。那台键盘只有一条白光灯带、
    /// 三档亮度，亮度只跟 Fn 键走，原厂控制中心里没有背光页。2026-12-10 实测：往它写一条
    /// `0x0100`（地址 6 / 灯效 6 / 粉紫）之后，那条 ACPI EC 事务 **8 秒不返回**，此后所有
    /// EC 收发（含关机那条）一起超时，只能拔电 30 秒复位；两次卡死都是这一条命令。
    /// </para>
    /// </summary>
    public bool BacklightWritable => Ec.Sub("backlight") >= 0;


    /// <summary>
    /// 界面该摆哪几种灯效（`ec.kb_effects`，EC 灯效码）。缺省 = 原厂四码 1/3/6/7。
    ///
    /// 显式声明时**只认里面的**（钳到 0~15、去重、保序）；空数组 = 一种都不摆。
    /// 用途：有的 SKU 原厂就没有「流光溢彩」（ZERO NLZE 只有常亮 / 呼吸 / 多彩循环），
    /// 摆一个点了没反应的按钮比不摆更糟。
    /// </summary>
    public IReadOnlyList<int> KbEffects
    {
        get
        {
            if ((Raw["ec"] as JsonObject)?["kb_effects"] is not JsonArray arr) return DefaultKbEffects;
            var list = new List<int>(arr.Count);
            foreach (var node in arr)
            {
                var code = IntOf(node);
                if (code is < 0 or > 15 || list.Contains(code)) continue;
                list.Add(code);
            }
            return list;
        }
    }

    private static readonly int[] DefaultKbEffects = [1, 3, 6, 7];

    /// <summary>
    /// 对外能力表：只表达"这台机器能不能做这件事"，不含任何机型私有数值。
    /// 界面按它做减法。
    /// </summary>
    public JsonObject Caps() => CurrentTrees().Caps.DeepClone().AsObject();

    private JsonObject BuildCaps()
    {
        var explicitCaps = Raw["caps"] as JsonObject ?? new JsonObject();
        var w = WritesAllowed;
        var kbZones = IntOf(explicitCaps["kb_zones"]);

        bool Pick(string key, bool derived)
            => explicitCaps.ContainsKey(key) ? Truthy(explicitCaps[key]) : derived;

        // 路数的真源是 `ec.fans`：采集包两处一起写，SKU 探测改的也是它。
        // `caps.fan_count` 只在档案**没写** `ec.fans` 时兜底 —— 否则 SKU 判出来的
        // 三路会被一个写死的 2 盖掉，那台机器的 SYS 风扇就一直不显示。
        int? fanCount = Ec.Fans > 0
            ? Ec.Fans
            : (explicitCaps.ContainsKey("fan_count") ? IntOrNull(explicitCaps["fan_count"]) : null);

        // 显卡模式：界面**只按白名单画卡**（`ec.gfx_modes`），没声明就一张都不画。
        // ⚠️ `gfx_switch` 只表示"这台有 0x0203 这条命令"，**不是**"能切成哪几种"——
        //    写一个这台机器不存在的模式会黑屏、得刷 BIOS，所以界面的真源是 gfx_modes。
        //    写总闸关掉时白名单一起清空（不然会画出不能点的卡）。
        var gfxModes = w ? Ec.GfxModes : (IReadOnlyList<int>)Array.Empty<int>();

        var caps = new JsonObject
        {
            ["ec"] = Ec.Has,
            // 这颗「EC 控制」开关要不要出现：没有命令表就别摆假开关
            ["ec_switch"] = Ec.Has,
            ["ec_read"] = Ec.LayoutVerified,
            ["writes"] = w,
            ["fan_manual"] = Pick("fan_manual", w && Ec.Sub("fan") >= 0),
            ["fan_curve"] = Pick("fan_curve", w && Ec.Sub("fan") >= 0),
            ["fan_count"] = fanCount is { } fc ? JsonValue.Create(fc) : null,
            ["perf_modes"] = explicitCaps["perf_modes"] is JsonArray pm
                ? new JsonArray(pm.Select(x => x?.DeepClone()).ToArray())
                : new JsonArray(),
            ["gfx_switch"] = Pick("gfx_switch", w && Ec.Sub("gfx") >= 0),
            ["gfx_modes"] = new JsonArray(gfxModes.Select(m => (JsonNode?)JsonValue.Create(m)).ToArray()),
            // 分区数未知（未适配机型）⇒ 背光页画不出 A/B/C 页签，整页不给。
            // "不知道就别装作知道"：写错 LED 地址最多亮错一个区，
            // 但界面上摆三个不存在的分区等于骗人。
            ["keyboard_rgb"] = Pick("keyboard_rgb", w && Ec.Sub("backlight") >= 0) && kbZones > 0,
            ["kb_zones"] = kbZones,
            // ⚠️ 独立灯珠**不放进 Caps**：`caps` 与旧版逐条对齐（见 GoldenDeviceTests
            //    的 device_caps.json），多一个键就等于把"迁移等价"这条证据打掉。
            //    灯的判定走 `/api/device` 的 `lights` 段。
        };

        // 写总闸关掉时：不管档案里写了什么，写相关能力一律关（双保险）
        if (!w)
        {
            foreach (var k in (string[])["fan_manual", "fan_curve", "gfx_switch", "keyboard_rgb"])
                caps[k] = false;
            caps["perf_modes"] = new JsonArray();
        }
        return caps;
    }

    /// <summary>`/api/device` 的完整视图。</summary>
    public JsonObject View() => new()
    {
        ["id"] = Id,
        ["name"] = Name,
        ["vendor"] = Vendor,
        ["mold"] = Mold,
        ["verified"] = Verified,
        ["writes_allowed"] = WritesAllowed,
        // EC 控制开关三要素（设置页画开关就用这三个，别自己推默认值）
        ["ec_capable"] = EcCapable,
        ["ec_default"] = EcDefault,
        ["ec_user"] = EcOverride,
        ["caps"] = Caps(),
        ["ec"] = Ec.View(),
        ["matched_by"] = new JsonArray(MatchedBy.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
        ["notes"] = new JsonArray(Notes.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray()),
        // 独立灯珠（Logo / 尾灯）的判定结果。**故意不放进 caps** —— 那是与旧版逐条对齐的
        // 契约表，多一个键就打掉了"迁移等价"这条证据（见 GoldenDeviceTests）。
        // `gated` 说明「档案声明了但这次没给」（按 SKU 升级过来的同模具机就是这样），
        // 与「机器压根没有这颗灯」区分开，排查时不用猜。
        ["lights"] = new JsonObject
        {
            ["logo"] = ExtraLightAddrs.ContainsKey("logo"),
            ["tail"] = ExtraLightAddrs.ContainsKey("tail"),
            ["gated"] = ExtraLightsGated,
            ["by_profile"] = ExtraLightsByProfile,
        },
        // 背光页的形态与灯效清单。**同样不放进 caps**（理由同上：caps 与旧版逐条对齐）。
        //   mode = "brightness" ⇒ 键盘只有亮度（不画分区、不给键盘调色），颜色只给独立灯珠；
        //   effects ⇒ 界面该摆哪几个灯效按钮（缺省就是原厂四码）。
        ["backlight"] = new JsonObject
        {
            ["mode"] = BacklightBrightnessOnly ? "brightness" : BacklightWritable ? "rgb" : "none",
            ["effects"] = new JsonArray(KbEffects.Select(c => (JsonNode?)JsonValue.Create(c)).ToArray()),
        },
    };

    /// <summary>塞进每秒快照的精简版（`/api/status` 每次都带，别放大对象）。</summary>
    public JsonObject Summary() => CurrentTrees().Summary.DeepClone().AsObject();

    private JsonObject BuildSummary(JsonObject caps) => new()
    {
        ["id"] = Id,
        ["name"] = Name,
        ["verified"] = Verified,
        // 「这台机器本身可信」：档案验过且型号名命中 calibrated_for，或档案来自本机采集。
        // 为 false ⇒ EC 一个字节都不发（读也不发），顶栏胶囊靠它把"未适配"与"用户关掉了"分开。
        ["machine_trusted"] = MachineTrusted,
        ["writes_allowed"] = WritesAllowed,
        ["ec_capable"] = EcCapable,
        ["ec_default"] = EcDefault,
        ["ec_user"] = EcOverride,
        ["caps"] = caps.DeepClone().AsObject(),
    };

    // ---------------------------------------------------------------- 小工具

    private static string? Str(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>「真值」判定：null/false/0/空串/空集合 全是假。</summary>
    public static bool Truthy(JsonNode? n)
    {
        if (n is null) return false;
        switch (n.GetValueKind())
        {
            case System.Text.Json.JsonValueKind.True: return true;
            case System.Text.Json.JsonValueKind.False: return false;
            case System.Text.Json.JsonValueKind.Null: return false;
            case System.Text.Json.JsonValueKind.String:
                return n is JsonValue sv && sv.TryGetValue<string>(out var s) && s.Length > 0;
            case System.Text.Json.JsonValueKind.Number:
                // ⚠️ 不能用 TryGetValue<double>()：它**不做跨数值类型转换** ——
                //    `JsonValue.Create(1)` 底层是 Int32，取 double 会返回 false，
                //    于是 1 被当成"假"，用户手改的 `"enabled": 1` 会被静默忽略。
                //    统一走 JsonNumbers（零分配，语义同旧文本解析）。
                return JsonNumbers.Of(n) is { } d && d != 0;
            case System.Text.Json.JsonValueKind.Array:
                return n is JsonArray a && a.Count > 0;
            case System.Text.Json.JsonValueKind.Object:
                return n is JsonObject o && o.Count > 0;
            default: return false;
        }
    }

    private static int IntOf(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)d;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s.Trim(), out var p)) return p;
        }
        return 0;
    }

    /// <summary>只认档案明确列出的独立灯珠；野名字 / 越界地址一概丢弃（不替机器猜硬件）。</summary>
    private static IReadOnlyDictionary<string, int> ParseExtraLights(JsonObject? ec)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        if (ec?["kb_extra_lights"] is not JsonObject obj) return map;
        foreach (var (name, node) in obj)
        {
            if (name is not ("logo" or "tail")) continue;
            var addr = IntOf(node);
            if (addr is >= 1 and <= 255) map[name] = addr;
        }
        return map;
    }

    private static int? IntOrNull(JsonNode? n)
        => n is null ? null : IntOf(n);
}
