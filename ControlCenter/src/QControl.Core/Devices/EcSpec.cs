using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using QControl.Core.Ec;
using QControl.Core.Model;

namespace QControl.Core.Devices;

/// <summary>
/// 一条机型档案里的 EC 传输规格。**所有命令号都在这里** ——
/// `hal` 里不再有硬编码命令（那是 2026-10-18 之前的旧样子）。
///
/// 档案里的 EC 规格。默认值是"什么都没配"时的兜底，
/// 不是给本机用的 —— 本机走 `devices/quanta-nl5.json`。
/// </summary>
public sealed class EcSpec
{
    public string Namespace { get; }
    public string Class { get; }
    public string Instance { get; }
    public ushort ReadGroup { get; }
    public ushort WriteGroup { get; }
    public double MinGap { get; }

    /// <summary>
    /// 两条**读**命令之间的间隔（秒），档案键 `read_gap`。
    ///
    /// 与 <see cref="MinGap"/> 是两件事：`min_gap` 是"写 / 写之后至少隔多久"，
    /// 这个只管"读接读"。实测往返 12 ms，0.45 s 的保守值是整帧慢的唯一原因
    /// （见 `GmWmi.ReadGap` 的注释）。
    ///
    /// ⚠️ **档案不写就退回 <see cref="MinGap"/>**（= 今天的行为不变）。
    ///    这是刻意的：别的广达模具没测过，不该替它把间隔压到 50 ms；
    ///    要快就在那份档案里显式写 `read_gap`（本机 `quanta-nl5.json` 写了 0 = 不等）。
    /// </summary>
    public double ReadGap { get; }

    /// <summary>
    /// 一次「写批」内部两条写命令之间的间隔（秒），档案键 `burst_gap`。
    ///
    /// 什么叫写批：一次用户操作要发多条写命令 —— 典型是三区同色/神光同步，
    /// 一条 `0x0100` 只能写一个地址，三个区就是三条。
    ///
    /// 为什么可以比 <see cref="MinGap"/> 小一个数量级（本机 0.02s vs 0.2s）：
    /// `0x0100` 分支内部对 EC 有两次忙等 `While(ECRD(LKBE) ≠ …)`，
    /// **固件自己会把命令串起来**，上一条没落地时后一条的 WMI Put 就阻塞在那里 ——
    /// 原厂软件调一次色连发三条也是这么走的（用户看到的"三个区同时变"就是它）。
    /// 0.45s 那条写间隔是给"写完之后别立刻读"用的，不是给背靠背的写用的。
    ///
    /// ⚠️ **档案不写就退回逐条写**（= 今天的行为不变）。别的广达模具没测过，
    ///    不该替它把间隔压下去；要快就在那份档案里显式写 `burst_gap`。
    /// </summary>
    public double BurstGap { get; }

    /// <summary>
    /// 「整条灯带」的 LED 地址（档案键 `ec.kb_trunk_addr`），**null = 没有验证过整条地址**。
    ///
    /// 2026-11-15 真机标定（`recon/led_all_probe.py`，本机 NL5）：往 `addr = 6` 写一条
    /// `0x0100`，**三个分区同时**变成同一个颜色；而 5/4/3 各写一条时是一条一条地变。
    /// 这就是原厂「神光同步」能做到"同时"的机制 —— 不是批量写，是整条地址。
    ///
    /// ⚠️ 只在**所有分区要同一个颜色**时才能用它（分区异色必须逐区写）。
    /// ⚠️ 档案不写就别用 —— 别的模具整条地址未必是 6（历史注释里甚至有"发 6 不会覆盖
    ///    B/C"的反面记录），写错可能只亮一块或直接灭灯。
    /// </summary>
    public int? KbTrunkAddr { get; }

    /// <summary>
    /// 风扇路数（档案 `ec.fans`）。**会被 SKU 探测改**（见 <see cref="ApplySku"/>），
    /// 所以是私有 set —— 外部只读，改只有一条路。
    ///
    /// 为什么允许运行期改：三风扇机型（广达 NLY，SKU 0x33/0x34）和两风扇机型共用
    /// 一模一样的命令表，唯一的区别就是"有没有第三路"。原厂控制台是读 SKU 判的；
    /// 我们原来是靠这份 json 手写 `fans` —— 换一台机器就得手改档案，改错还会把
    /// SYS 槽写进一个不存在的位置。
    /// </summary>
    public int Fans { get; private set; }

    /// <summary>
    /// SKU → 风扇路数（档案 `ec.fans_by_sku`），键可写 `0x33` 或 `51`。
    /// **空 = 不做自动判定**，`fans` 就是最终值（未标定的模具行为一个字都不变）。
    /// </summary>
    public IReadOnlyDictionary<uint, int> FansBySku { get; }

    /// <summary>
    /// 显卡型号 → 风扇路数（档案 `ec.fans_by_gpu`，键是正则、值是路数，按声明顺序取第一条命中）。
    ///
    /// <para>
    /// 为什么需要它：同一型号、同一个 SKU 也可能装不同代显卡，而风扇数跟着显卡走 ——
    /// 隐星 G16 的 50 系是三风扇、40 系是两风扇，SMBIOS 型号名与 `0x0201` 的 SKU 完全一样，
    /// 只有显卡型号分得开。**空 = 不做自动判定**，`fans` 就是最终值。
    /// </para>
    /// <para>
    /// 档案默认值应当写成**少的那个**（两风扇）：取不到显卡名时宁可少画一路 SYS，
    /// 也不对一台两风扇的固件去问 `0x0207`。
    /// </para>
    /// </summary>
    public IReadOnlyList<(Regex Pattern, int Fans)> FansByGpu { get; }

    /// <summary>
    /// 这台机器**允许出现在界面上的显卡模式**（档案 `ec.gfx_modes`，1=混合 / 2=独显直连 / 3=集显输出）。
    ///
    /// <para>
    /// ⚠️ **空 = 一档都不给**，界面整块显卡模式不画。这是刻意的默认值：
    /// 往 EC 写一个这台机器不存在的模式，重启后可能直接黑屏开机不了，只能刷 BIOS 才能救
    /// （同模具的控制中心 open-revo 在 0.8.8 的「重要事项」里就点名了这个坑）。
    /// </para>
    /// <para>
    /// 为什么不由程序自己判：`0x0203` 只能读"现在是哪一档"，读不出"支持哪几档"；
    /// `0x0202` 的能力位在本机实测与 `0x0203` 互相矛盾（a6=1 而实际正在独显直连），
    /// 拿它判会误关或误开。唯一的合法证据是"原厂控制台里看得见这一档"，所以只认档案显式声明。
    /// </para>
    /// </summary>
    public IReadOnlyList<int> GfxModes { get; }

    /// <summary>
    /// <see cref="Fans"/> 这次是怎么定下来的：`profile`（档案写死）/ `sku`（0x0201 查表）。
    /// 只为诊断 —— 用户报"我这台是三风扇啊"时，一眼能看出是档案判错还是 SKU 表判错了。
    /// <para>
    /// ⚠️ 只有 `profile` 才算"档案声明了三风扇"。按 SKU 判上来的三路**不碰第三路**
    /// （`Device.SysChannelAllowed`）—— SKU 只说属于这条产线的哪个档，说不出这台机器
    /// 真有第三颗风扇（2026-12-08 定）。
    /// </para>
    /// </summary>
    public string FansSource { get; private set; } = "profile";

    /// <summary>
    /// SYS 那一路的读数偏移表（档案 `ec.sys_layout`），字段名 → (偏移, 长度)。
    ///
    /// ⚠️ **必须和 <see cref="Layout"/> 分开**：`layout` 的偏移是相对 `0x0200` 那一帧的，
    /// 而 SYS 路在**另一条子命令**的帧里（本机家族 = `0x0207` 的 a2=温度 / a3=转速）。
    /// 混在一张表里，等于把 0x0207 的偏移套到 0x0200 上读 —— 读出来是别的寄存器。
    /// </summary>
    public IReadOnlyDictionary<string, (int Offset, int Length)> SysLayout { get; }

    /// <summary>
    /// SYS 路读数用的子命令号（档案 `ec.cmd.sys_info`），**-1 = 没有**。
    /// 没有就不读第三路 —— 宁可不显示，也不拿别的命令的帧当 SYS 数据。
    /// </summary>
    public int SysSub => Cmd.TryGetValue("sys_info", out var v) && v is >= 0 and <= 0xFFFF ? v : -1;

    /// <summary>
    /// ACPI EC RAM 直读的扩展读数偏移表（档案 `ec.ecram_read`）：字段名 → EC RAM 偏移（0x00–0xFF）。
    ///
    /// <para>
    /// DSDT `ERAM` 字段表里有一批 AML 从不引用、但固件持续维护的活字段（NL5 实测：
    /// 散热器温度 0x59、GPU 侧第二温度 0x49、机内环境温度 0x4A、风扇实际占空 0x2E/0x2F，
    /// 见 docs/PROTOCOL.md §十二）。偏移由固件决定，**别的模具不一定一样** ——
    /// 只有作者实测过的机型才在档案里声明；没声明的字段一个字节都不读，也不借别的档案的表。
    /// </para>
    /// <para>
    /// 只读（PawnIO LpcACPIEC），不提供任何写路径；形状不对 / 偏移越界的项跳过，
    /// 一条坏声明不该把整份档案废掉。
    /// </para>
    /// </summary>
    public IReadOnlyDictionary<string, int> EcramRead { get; }

    /// <summary>读数偏移表：字段名 → (偏移, 长度)。**没标定过就为空**。</summary>
    public IReadOnlyDictionary<string, (int Offset, int Length)> Layout { get; }
    /// <summary>
    /// 布局是否已实测标定。为 false 时上层只允许回 `raw` 字节，
    /// 绝不吐 cpu_temp/fan*_rpm —— 偏移猜错等于把某个寄存器当温度显示。
    /// </summary>
    public bool LayoutVerified { get; }
    public IReadOnlyDictionary<string, int> Cmd { get; }
    public IReadOnlyList<string> FanSlots { get; }
    public IReadOnlySet<ushort> ReadOnly { get; }
    public IReadOnlyDictionary<ushort, string> Dangerous { get; }
    public IReadOnlySet<ushort> ConfirmRequired { get; }

    /// <summary>
    /// 哪些子命令的应答会**回显 group+sub**（前 4 字节）。
    ///
    /// 为什么需要这张表：P0 只在 `0x0200` 上验证过回显，P3 实测发现
    /// `0x0202` / `0x0203` / `0x0207` **不回显**（应答直接是数据，如 `14 01 02 02`，
    /// 有的命令甚至回全 0）。对它们做回显校验会把正常应答判成"被抢占"。
    ///
    /// 所以校验范围必须**由档案标定**，不能凭"EC 大概都回显"去推广 ——
    /// 那正是 P3 第一版犯的错：读状态 5/5 通过，其余三条全被误杀。
    /// </summary>
    public IReadOnlySet<ushort> EchoVerified { get; }

    /// <summary>
    /// 三路 UFA 的通用槽位表（档案没写 `ec.fan_slots` 时按它兜底）。
    /// 对外可见是给写侧用的：档案只列其中一两路时，没点名的那一路按 255（= 这一路别动）
    /// 补齐，不能留 0（0 = 停转）—— 见 <c>EcHal.FanUfa</c>。
    /// </summary>
    public static readonly string[] GenericFanSlots = ["d0", "a", "d2"];

    public EcSpec(JsonNode? data)
    {
        var o = data as JsonObject ?? new JsonObject();

        Namespace = Str(o["wmi_namespace"]) ?? @"root\WMI";
        Class = Str(o["wmi_class"]) ?? "RW_GMWMI";
        Instance = Str(o["wmi_instance"]) ?? "";
        ReadGroup = (ushort)Num(o["read_group"], 0xFA00);
        WriteGroup = (ushort)Num(o["write_group"], 0xFB00);

        // 0 / null / 空串都回落 0.2（按「取值失败就用默认值」处理）
        var gap = NumDouble(o["min_gap"]);
        MinGap = gap is > 0 ? gap!.Value : 0.2;

        // 读间隔：档案写了才敢放开（见 ReadGap 的 ⚠️）。0 = **完全不等**（本机这种情况：
        // 一发读的真实耗时 ~10 ms 本身就是天然间隔），缺失 = 跟 min_gap 一样。
        var rgap = NumDouble(o["read_gap"]);
        ReadGap = rgap is not null ? Math.Max(0, rgap.Value) : MinGap;

        // 写批间隔：档案写了才敢连发（见 BurstGap 的 ⚠️）。0 / 缺失 = 关闭，逐条按写间隔。
        var bgap = NumDouble(o["burst_gap"]);
        BurstGap = bgap is > 0 ? bgap!.Value : 0;

        // 整条地址：档案写了一个合法地址才认（见 KbTrunkAddr 的 ⚠️）。0 / 缺失 = 没有。
        var trunk = Num(o["kb_trunk_addr"], -1);
        KbTrunkAddr = trunk is > 0 and <= 0xFF ? trunk : null;

        Fans = Num(o["fans"], 0);

        var bySku = new Dictionary<uint, int>();
        if (o["fans_by_sku"] is JsonObject fbo)
        {
            foreach (var (k, v) in fbo)
            {
                // 路数只认 1..4：0 或负数写进来当作"没写"，别把风扇数改成 0 让整行消失
                if (TrySku(k, out var sku) && TryInt(v, out var n) && n is >= 1 and <= 4)
                    bySku[sku] = n;
            }
        }
        FansBySku = bySku;

        var byGpu = new List<(Regex, int)>();
        if (o["fans_by_gpu"] is JsonObject fgo)
        {
            foreach (var (k, v) in fgo)
            {
                if (k.Length == 0 || !TryInt(v, out var n) || n is < 1 or > 4) continue;
                try { byGpu.Add((new Regex(k, RegexOptions.IgnoreCase), n)); }
                catch (ArgumentException) { /* 正则写坏当没写：一条坏的不能把整份表废掉 */ }
            }
        }
        FansByGpu = byGpu;

        Layout = ParseLayout(o["layout"]);
        LayoutVerified = Bool(o["layout_verified"]) && Layout.Count > 0;

        // SYS 路：单独的偏移表 + 单独的子命令（见 SysLayout 的 ⚠️）
        SysLayout = ParseLayout(o["sys_layout"]);

        // EC RAM 直读偏移表：只认 0x00–0xFF 的合法偏移，其余项跳过（不整份报废）
        var ecram = new Dictionary<string, int>(StringComparer.Ordinal);
        if (o["ecram_read"] is JsonObject eao)
            foreach (var (k, v) in eao)
            {
                if (k.Length == 0) continue;
                var off = Num(v, -1);
                if (off is >= 0 and <= 0xFF) ecram[k] = off;
            }
        EcramRead = ecram;

        var cmd = new Dictionary<string, int>(StringComparer.Ordinal);
        if (o["cmd"] is JsonObject co)
            foreach (var (k, v) in co)
                cmd[k] = Num(v, -1);
        Cmd = cmd;

        var slots = new List<string>();
        if (o["fan_slots"] is JsonArray sa)
            foreach (var n in sa) if (Str(n) is { Length: > 0 } s) slots.Add(s);
        FanSlots = slots.Count > 0 ? slots : GenericFanSlots;

        var ro = new HashSet<ushort>();
        if (o["read_only"] is JsonArray roa)
            foreach (var n in roa) if (CmdTable.Parse(Str(n)) is { } c) ro.Add(c);
        ReadOnly = ro;

        var dg = new Dictionary<ushort, string>();
        if (o["dangerous"] is JsonObject dgo)
            foreach (var (k, v) in dgo)
                if (CmdTable.Parse(k) is { } c) dg[c] = Str(v) ?? "";
        Dangerous = dg;

        var cf = new HashSet<ushort>();
        if (o["confirm_required"] is JsonArray cfa)
            foreach (var n in cfa) if (CmdTable.Parse(Str(n)) is { } c) cf.Add(c);
        ConfirmRequired = cf;

        var ev = new HashSet<ushort>();
        if (o["echo_verified"] is JsonArray eva)
            foreach (var n in eva) if (CmdTable.Parse(Str(n)) is { } c) ev.Add(c);
        EchoVerified = ev;

        // 显卡模式白名单：只认 1..3（见 <see cref="GfxModes"/>）；写错值当没写，
        // 顺序统一升序 = 界面列序。缺键 / 空数组都等于"一档不给"。
        var gfxModes = new List<int>();
        if (o["gfx_modes"] is JsonArray gma)
            foreach (var n in gma)
                if (TryInt(n, out var m) && m is >= 1 and <= 3 && !gfxModes.Contains(m))
                    gfxModes.Add(m);
        gfxModes.Sort();
        GfxModes = gfxModes;
    }

    /// <summary>子命令号；未配置返回 <paramref name="fallback"/>（默认 -1 = "不支持"）。</summary>
    public int Sub(string name, int fallback = -1)
        => Cmd.TryGetValue(name, out var v) ? v : fallback;

    /// <summary>档案里有没有命令表 —— 没有就什么都写不出去，别摆个假开关。</summary>
    public bool Has => Cmd.Count > 0;

    /// <summary>
    /// 按固件型号 SKU 定风扇路数（档案 `ec.fans_by_sku`）。命中且与当前值不同才改，
    /// 返回是否改了 —— 调用方只在 true 时才值得写一行日志。
    ///
    /// <para>
    /// 只在档案**显式**列了这张表时才生效：别的广达模具没标过 SKU，不该替它猜
    /// "SKU 51 就是三风扇"那套结论（那是 NLY 的实证，不是通用规律）。
    /// </para>
    /// </summary>
    public bool ApplySku(uint sku)
    {
        if (!FansBySku.TryGetValue(sku, out var n) || n <= 0 || n == Fans) return false;

        Fans = n;
        FansSource = "sku";
        return true;
    }

    /// <summary>
    /// 按显卡型号定风扇路数（档案 `ec.fans_by_gpu`）。命中且与当前值不同才改，
    /// 返回改成的路数；null = 没声明 / 取不到显卡名 / 没命中 / 与当前一致。
    ///
    /// <para>
    /// 与 <see cref="ApplySku"/> 的区别在"证据强度"：SKU 只说属于这条产线的哪个档，
    /// 所以按 SKU 判上来的三路**不碰第三路**；而这张表是作者按机型配置写的
    /// （同型号 50 系三风扇 / 40 系两风扇），判出来的路数算档案声明 —— 见
    /// `Device.SysChannelAllowed`。
    /// </para>
    /// </summary>
    public int? ApplyGpu(string? gpuName)
    {
        if (string.IsNullOrWhiteSpace(gpuName)) return null;

        foreach (var (pattern, n) in FansByGpu)
        {
            if (!pattern.IsMatch(gpuName)) continue;
            // 命中第一条规则就给结论：同值直接返回 null，不再看后面的规则。
            // 旧写法把"同值"也当成 continue，规则重叠时后一条会把已认定的路数改掉
            // （档案作者把更具体的规则写在后面就会踩到；2026-12-16 审查）。
            if (n == Fans) return null;
            Fans = n;
            FansSource = "gpu";
            return n;
        }

        return null;
    }

    /// <summary>`/api/device` 里的 ec 块（十六进制大写，与早先实现一字不差）。</summary>
    public JsonObject View()
    {
        var cmd = new JsonObject();
        foreach (var (k, v) in Cmd.Where(kv => kv.Value >= 0).OrderBy(kv => kv.Key, StringComparer.Ordinal))
            cmd[k] = $"0x{v:X4}";

        return new JsonObject
        {
            ["wmi_class"] = Class,
            ["wmi_instance"] = Instance,
            ["read_group"] = $"0x{ReadGroup:X4}",
            ["write_group"] = $"0x{WriteGroup:X4}",
            ["fans"] = Fans,
            // 这个路数是"怎么定下来的"（profile / sku），排查"我这台明明三风扇"用
            ["fans_source"] = FansSource,
            ["layout_verified"] = LayoutVerified,
            ["cmd"] = cmd,
        };
    }

    // ---------------------------------------------------------------- 解析小工具
    // 档案里的数字既可能是 512 也可能是 "0x0200"（十六进制更可读），两种都要吃。

    /// <summary>
    /// `{"cpu_temp":[4,4], …}` → 偏移表。形状不对的项**跳过**（不整份档案报废）：
    /// 一份写错一个键的 json 不该让整台机器变成"未适配"。
    /// </summary>
    private static Dictionary<string, (int Offset, int Length)> ParseLayout(JsonNode? node)
    {
        var layout = new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        if (node is not JsonObject lo) return layout;

        foreach (var (k, v) in lo)
        {
            if (v is not JsonArray arr || arr.Count < 2) continue;
            // 长度只认 1..4（字节 / 半字 / 三字节 / 字）；越界按 4 处理，免得读越界
            if (TryInt(arr[0], out var off) && TryInt(arr[1], out var len)
                && off >= 0 && off < EcFrame.Size)
            {
                var l = len is >= 1 and <= 4 ? len : 4;
                // ⚠️ 必须夹到帧尾：`[30,4]` 只判 off<32 会通过，而 EcFrame.U32(30) 因越界
                //    **返回 0 且不抛** ⇒ 界面"温度恒为 0"、风扇那一路永远不写，还宣称布局已验证。
                if (off + l > EcFrame.Size) l = EcFrame.Size - off;
                if (l > 0) layout[k] = (off, l);
            }
        }
        return layout;
    }

    /// <summary>`"0x33"` / `"51"` → SKU 数值。解析不了返回 false（这一项跳过）。</summary>
    private static bool TrySku(string? key, out uint sku)
    {
        sku = 0;
        var s = (key ?? "").Trim();
        if (s.Length == 0) return false;
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return uint.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber,
                                 System.Globalization.CultureInfo.InvariantCulture, out sku);
        return uint.TryParse(s, System.Globalization.NumberStyles.Integer,
                             System.Globalization.CultureInfo.InvariantCulture, out sku);
    }

    private static string? Str(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool Bool(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    /// <summary>
    /// 取值规则：bool / null 一律回默认值，数字直接用，
    /// 字符串按 base 0 解析（`0x` / `0o` / `0b` / 十进制都认），失败回默认值。
    /// ⚠️ bool 不算数字是刻意的 —— 在动态类型语言里 true 会被当成 1，
    ///    若不先排除，`"fans": true` 会被当成 1。
    /// </summary>
    private static int Num(JsonNode? n, int fallback)
    {
        if (n is not JsonValue v) return fallback;
        var kind = n.GetValueKind();
        if (kind == System.Text.Json.JsonValueKind.True || kind == System.Text.Json.JsonValueKind.False)
            return fallback;
        if (kind == System.Text.Json.JsonValueKind.Number)
            return v.TryGetValue<int>(out var i) ? i : fallback;
        if (kind == System.Text.Json.JsonValueKind.String && v.TryGetValue<string>(out var s))
        {
            s = s.Trim();
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return int.TryParse(s[2..], System.Globalization.NumberStyles.HexNumber,
                                    System.Globalization.CultureInfo.InvariantCulture, out var h) ? h : fallback;
            if (s.StartsWith("0b", StringComparison.OrdinalIgnoreCase))
                return int.TryParse(s[2..], System.Globalization.NumberStyles.BinaryNumber,
                                    System.Globalization.CultureInfo.InvariantCulture, out var b2) ? b2 : fallback;
            return int.TryParse(s, out var d) ? d : fallback;
        }
        return fallback;
    }

    /// <summary>浮点版：`min_gap` 这类允许小数的字段用它（`"0.2"` 字符串也要吃）。</summary>
    private static double? NumDouble(JsonNode? n)
    {
        if (n is not JsonValue v) return null;
        switch (n.GetValueKind())
        {
            case System.Text.Json.JsonValueKind.Number:
                return v.TryGetValue<double>(out var d) ? d : null;
            case System.Text.Json.JsonValueKind.String:
                return double.TryParse(v.GetValue<string>().Trim(),
                                       System.Globalization.NumberStyles.Float,
                                       System.Globalization.CultureInfo.InvariantCulture, out var s)
                    ? s : null;
            default:
                return null;      // bool 同样不算数值（见 Num 的注释）
        }
    }

    private static bool TryInt(JsonNode? n, out int value)
    {
        value = 0;
        if (n is not JsonValue v) return false;
        if (n.GetValueKind() == System.Text.Json.JsonValueKind.Number)
            return v.TryGetValue(out value);
        if (n.GetValueKind() == System.Text.Json.JsonValueKind.String)
            return int.TryParse(v.GetValue<string>().Trim(), out value);
        return false;
    }
}
