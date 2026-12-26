using System.Text.Json.Nodes;
using QControl.Core.Devices;
using QControl.Core.Model;
using QControl.Hal.Ec;
using QControl.Hal.Wmi;

namespace QControl.App;

/// <summary>
/// 按 EC 自报的 SKU 认家族/升级到更专用的档案，而不是让用户去跑采集。
///
/// <para>
/// 为什么需要这一层：同一模具换牌子（七彩虹 隐星 G16 Pro / 雷神 猎刃 16）时，
/// SMBIOS 型号名和原厂注册表键都会变，`match` 里的指纹完全可能一个都不中 ——
/// 于是落到通用档案：没有温度偏移、写入默认关闭，等于"必须采集一遍"。
/// 但 EC 本身是同一套固件，它照样会回答"我是哪个型号"（`0x0201`）。
/// </para>
/// <para>
/// 这不是我们发明的路子：那份第三方控制台（FanControlPortable）二进制里**一个品牌串都没有**
/// （雷神/猎刃/COLORFUL/NLXB 全查不到），它压根不认机型，只按 SKU 判"是不是三风扇"。
/// 我们这里把它补齐：SKU 命中哪份档案的 `ec.fans_by_sku`，**且与当前档案同一模具家族**，就用哪份档案。
/// </para>
/// <para>
/// 三重收口，防止"认错模具然后按错的偏移读温度"：
/// <list type="number">
///   <item>只在档案**自己声明了**这个 SKU 时才认领（没写 `fans_by_sku` 的档案永不参选）；</item>
///   <item>**必须同模具家族**才换档案：`RW_GMWMI` 这个 WMI 类老广达（GM6PQ / GM7）也有，
///     SKU 在那些机器上读回同一个数不代表同一台机器 —— 光凭 SKU 认到 NL5 就是"冒充"，
///     而且会连带把写入口打开（2026-11-28 用户报障：老广达被显示成「广达 NL5」）；</item>
///   <item>已验证机型还要目标档案写明 `sku_claim_fans`、同模具且优先级更高才升级
///     —— 没这个键的机型（包括本机两风扇 G16）一个字节都不动；</item>
///   <item>换档案后 `matched_by` 里追加 <c>ec_sku</c>，界面/采集包能一眼看出"这条路是 SKU 认的"，
///     原来的名字/模具码命中依据仍保留。</item>
///   <item>**独立灯珠（Logo/尾灯）不跟这条路走**：SKU 只说得出"几路风扇"，说不出"有没有那颗灯"。
///     升级过来的档案一律 <c>extraLightsByProfile:false</c> ⇒ 不给灯；要让它有灯，
///     得靠名字命中（改档案 `match` 或放用户档案），**没有用户开关**（2026-11-18 撤掉了）。</item>
/// </list>
/// </para>
/// </summary>
internal static class FamilyFallback
{
    /// <summary>
    /// 读 SKU 最多试几次。**只在读失败时才多试** —— 一次成功就是原来的零延迟。
    /// </summary>
    private const int SkuAttempts = 4;

    /// <summary>两次尝试之间等多久（毫秒）。EC 单槽缓冲被别的进程顶掉时，隔一拍就能读到。</summary>
    private const int SkuRetryDelayMs = 400;

    /// <summary>
    /// 探一次 SKU；命中就把机型换成档案里 Claim 了它的那份。
    /// 返回 null = 没换成（读不到 SKU / 没有档案认领 / 传输失败），调用方保持原机型。
    ///
    /// <para>
    /// ⚠️ 会重试（2026-11-29）：这条路只在启动时走一次，而启动时恰恰最容易撞上
    /// `0x0201` 读空（跨进程单槽缓冲被原厂服务/别的读取者顶掉）。以前一次失败就退回家族档案，
    /// 那台机器的 Logo 灯与背光分区整轮都按家族档案走 —— 用户看到的是「重启后灯效页少了东西」。
    /// 多试几次的代价只在失败时发生（最坏 ~1.2 s），成功的机器一个字节都不多等。
    /// 四次都读空还有第二道兜底：上次成功时记进 `fan-count.json` 的 SKU 值取回来照常升级
    /// （2026-11-30）—— 没有它，备忘只能顶住风扇路数，Logo 灯与背光分区仍按家族档案走。
    /// </para>
    /// </summary>
    public static Device? TryResolveBySku(Device current, ModelStore model,
                                          FanCountMemo? memo = null, string? machineKey = null)
    {
        // 档案没声明 0x0201 就没得探（未适配的模具连命令表都可能没有）
        if (current.Ec.Sub("sku") < 0) return null;

        uint? sku = null;
        for (var attempt = 0; attempt < SkuAttempts && sku is null; attempt++)
        {
            if (attempt > 0) Thread.Sleep(SkuRetryDelayMs);
            try
            {
                // 临时一套 GmWmi/EcHal：只用它的读路径拿 SKU，拿到就丢。
                // 为什么不在正式实例上探：正式的 EcHal 是用**当前档案**造的，
                // 换档案必须连带换 EcSpec，只能重建。
                // ⚠️ 只 `using` EcHal —— 它的 Dispose 会关掉 GmWmi（见 EcHal.Dispose），
                //    两边都 using 就是同一个对象关两次。
                GmWmi? io = new(current.Ec);
                if (!io.OwnsEcChannel)
                {
                    // 另一个我们自己的进程占着 EC 通道（EcOwner）：这一份只是看板，
                    // 探测发不出去。立刻放弃，别再睡 400 ms 连试四次、刷一行"连试 4 次"。
                    // 用完马上放掉，主实例随后构造 GmWmi 才能接手。
                    io.Dispose();
                    return null;
                }
                EcHal? ec = null;
                try
                {
                    ec = new EcHal(io, () => current, model);
                    io = null;                            // 所有权交给 EcHal（它 Dispose 会关 GmWmi）
                    var got = ec.ProbeSkuOnce();
                    if (got is > 0) sku = got;             // 0 = 读空，当下一次尝试
                }
                finally
                {
                    // EcHal 没接手时异常也把 EcOwner 互斥放掉，否则主实例永远拿不到通道
                    ec?.Dispose();
                    io?.Dispose();
                }
            }
            catch
            {
                // 连不上/读不到：还有次数就再来一次，用完了保持原样（不进这条兜底）
            }
        }

        if (sku is not { } value)
        {
            // 本次读空：把上次 SKU 认领成功时记下的值取回来重走一遍升级。
            // ⚠️ 光靠 EcHal 读备忘把 fan count 顶到三路**不够**：那份备忘不含档案 id，
            //    Logo 灯、背光分区、SYS 布局都跟着档案走，仍会按家族档案跑 —— 用户看到的就是
            //    「风扇有了、重启后灯效页还是少一块」（2026-11-30 报障补的最后一环）。
            if (memo?.GetSku(machineKey) is not { } remembered)
            {
                // 这行是唯一能区分"SKU 没读到"和"档案没认领"的证据，别删
                Console.WriteLine(Loc.T($"[device] 0x0201 连试 {SkuAttempts} 次没读到 SKU，备忘里也没有：")
                                  + Loc.T("机型只按名字/家族认（同模具三风扇机的风扇路数仍有 sys_probe 兜底，")
                                  + Loc.T("但 Logo 灯与背光分区会缺）"));
                return null;
            }
            value = remembered;
            Console.WriteLine(Loc.T($"[device] 0x0201 本次没读到，按备忘里的 SKU 0x{value:X} 认机型")
                              + Loc.T("（风扇路数、Logo 灯与背光分区都按这份档案走）"));
        }

        var profile = DeviceResolver.BetterBySku(current, value);
        if (profile is null) return null;

        // 保留原来的命中依据，只追加一条 ec_sku —— 界面上能同时看到
        // 「家族码命中的」和「三风扇 SKU 升级的」，不是把旧证据抹掉。
        var fields = current.MatchedBy.Concat(["ec_sku"]).Distinct().ToList();
        var block = current.Reason?.Block is { } old ? (JsonObject)old.DeepClone() : new JsonObject();
        block["ec_sku"] = value;

        // ⚠️ 独立灯珠不跟着 SKU 升级走：SKU 只回答"几路风扇"，不回答"有没有 Logo"。
        //    同模具三风扇机一大堆，其中大头没有 Logo 灯 —— 这里给 true 就等于在别人的
        //    背光页上摆一个点了没反应的色块。只有名字命中（Resolve 直出）那条路才带灯；
        //    真机名字认不出来但确实有灯的，**改档案**（match 正则 / 用户档案），不设开关。
        //
        // ⚠️ `calibratedForMachine` 同理，**故意不给**（默认 false）：SKU 只说"我属于这条产线的
        //    哪个档"，说不出"我是哪台机器"。给它 true 就等于让一台只靠 SKU 升上来的同模具机
        //    继承猎刃16 的 0x0207 信用 —— 隐星 G15 正是这样被算成三风扇的（2026-12-08 现场）。
        // ⚠️ `trustKnown` 必须跟着 **current** 走（2026-12-10 审查）：这台的身份是真的判过
        //    （SMBIOS + EC SKU），只是"没标定过"。丢掉它，`DenyHint` 就再也走不到
        //    「此机型尚未完成适配…请执行一键采集」那一条，只剩一句含糊的"未适配、写入默认关闭"，
        //    用户按提示找不到该做什么。`fromUserProfile` 则**故意不传**：升级换的是发布档案，
        //    用户在采集向导里信任的是自己那份草案，不能顺手把新命令表也标成"本机采的、可自行开写"。
        // 换档案必须保留本机的 EC 准入（否则启动后整条 EC 读写会被未适配闸门挡死），
        // 但不继承独立灯珠与 0x0207 的标定信用（见 Device.WithSkuUpgrade）。
        var upgraded = current.WithSkuUpgrade(profile, new MatchResult(fields, block));

        if (upgraded.Ec.Fans >= 3 && current.Ec.Fans < 3)
        {
            // 记进备忘：**这条路以前不记**，于是下次开机一旦 0x0201 读不到（跨进程单槽被顶掉、
            // 开机 EC 未就绪），机器就退回家族档案的两路，靠 0x0207 现探又要等 SYS 风扇转起来
            // —— 用户看到的就是「一开始能用、重启以后 SYS 就没了」（2026-11-30 报障）。
            // SKU 是固件自己报的，和三路实测同级可信，够资格进备忘。
            memo?.Set(machineKey, upgraded.Ec.Fans, "sku", value);
            Console.WriteLine(Loc.T($"[device] 已记下这台是 {upgraded.Ec.Fans} 路风扇（依据 EC SKU 0x{value:X}），")
                              + Loc.T("下次开机不必再等 SKU / SYS 转速"));
        }

        return upgraded;
    }
}
