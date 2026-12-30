using QControl.Core.Localization;

namespace QControl.Hal.Msr;

/// <summary>
/// FIVR 的六个电压平面。**整数值 = 写进 MSR 0x150 命令字的平面号**，别改名。
///
/// 名字与 ThrottleStop 的 FIVR 窗口一致：Core（核心）/ P Cache（P 核缓存 / Ring）/
/// E Cache（E 核 L2）/ GT（核显 slice）/ GT Unslice（核显媒体）/ SA（System Agent）。
///
/// ⚠️ **2026-11-28 修正过编号**：原来只有四路，把 `Sa = 3` 当成 System Agent —— 错。
///    用只读扫描（<see cref="FivrOffset.Scan"/>）对上用户 TS 里的设定才看明白：
///    domain 3 是 **GT Unslice**、domain 4 才是 **SA**（那台机上 SA 是 0，而 3 号读回 -24，
///    与 GT 的 -24 一致）。所以「SA」滑块以前写的其实是核显未切片那一路。
///    编号一旦再动就是改错电压，改之前必须重新用扫描 + 用户 TS 的值交叉核对。
/// </summary>
public enum FivrPlane
{
    Core = 0,
    Gt = 1,
    Cache = 2,
    GtUnslice = 3,
    Sa = 4,
    ECache = 5,
}

/// <summary>一次读回来的六个平面（mV；null = 这一路没读出来）。</summary>
public readonly record struct FivrOffsetValues(
    int? Core, int? Gt, int? Cache, int? GtUnslice, int? Sa, int? ECache)
{
    public int? Of(FivrPlane plane) => plane switch
    {
        FivrPlane.Core => Core,
        FivrPlane.Gt => Gt,
        FivrPlane.Cache => Cache,
        FivrPlane.GtUnslice => GtUnslice,
        FivrPlane.Sa => Sa,
        FivrPlane.ECache => ECache,
        _ => null,
    };

    /// <summary>六路全读到才算完整 —— 界面只在完整时才摆滑块（缺一路就不知道自己写的是什么）。</summary>
    public bool Complete => Core is not null && Gt is not null && Cache is not null
                            && GtUnslice is not null && Sa is not null && ECache is not null;
}

/// <summary>
/// 读 / 写 MSR 0x150（FIVR 电压偏移），走 <see cref="MsrAccess"/>（PawnIO 的 IntelMSR 模块）。
///
/// 为什么是它而不是 Intel XTU（2026-11-28 用户定：只留一条通道、不要多余依赖）：
///   · XTU 那条要装一个 300+ MB 的套件、跑 `XTU3SERVICE`、还要一个 net48 子进程桥接；
///     换来的旋钮还更少（没有核心 offset，倍频在 BIOS 没放开时是假成功）。
///   · 0x150 这一个 MSR 就把四路电压全包了，且和 PL 共用同一套设备、同一套读回校验。
///
/// 协议（两个独立来源交叉核对，2026-11-28 本机实测读回 -125/-24/-125/-24，与 ThrottleStop
/// 界面当时显示的设定一致；写完读回也一致）：
/// <code>
///   命令字 = bit63 | 平面&lt;&lt;40 | bit36 | bit32(写=1/读=0) | 偏移&lt;&lt;21
///   偏移   = 11 位有符号，单位 1/1024 V（-125 mV ⇒ raw 0xF000 左移 21 位）
///   读     = 先写"读命令"（bit32=0），再回读同一个 MSR 取 bit31:21
/// </code>
///
/// ⚠️ **写完必须重新发读命令再看**：写命令执行后邮箱里只剩命令字本身，
///    直接读回来是 0 —— 那不是"值是 0"，是"邮箱空了"。2026-11-28 第一版探针就栽在这儿。
/// ⚠️ 这台机器的当前值**不是 0**（core/cache -125 mV，GT/SA -24 mV），但那 -125 是
///    **用户先前用 ThrottleStop 调的，不是出厂默认**（2026-11-28 用户明确纠正；出厂原始偏移未单独验证）。
///    所以界面必须"从当前值起调"，任何"先写 0 再说"的想法都会把现有设定抹掉。
/// </summary>
public static class FivrOffset
{
    /// <summary>MSR 0x150：FIVR / OC mailbox。</summary>
    public const uint MsrOcMailbox = 0x150;

    /// <summary>邮箱 11 位有符号字段能表达的最深欠压（mV）。硬件极限，不是界面滑块的下限（-125）。</summary>
    public const int MinOffsetMv = -249;

    /// <summary>允许的最浅值 = 不偏移。加压一律不给（同类调校工具同一口径）。</summary>
    public const int MaxOffsetMv = 0;

    /// <summary>写后读回被拒时用于向上层标记「欠压写入受固件 / 系统策略限制」的关键字。</summary>
    public const string ProtectionErrorTag = "Undervolt Protection";

    private const int PlaneShift = 40;
    private const int WriteBit = 32;
    private const int ValueShift = 21;
    private const ulong ValueMask = 0x7FF;

    /// <summary>把 mV 编成命令字。写标志由调用方给（读=0 / 写=1）。</summary>
    private static ulong Command(FivrPlane plane, bool write, int milliVolts)
    {
        var units = (long)Math.Round(milliVolts * 1.024, MidpointRounding.AwayFromZero);
        // 11 位有符号：-125 mV ⇒ -128 units ⇒ 0x780 ⇒ 取低 11 位 0x780；编码用二补数
        var field = (ulong)(units & 0x7FF) & ValueMask;
        return (1UL << 63)
               | ((ulong)(int)plane << PlaneShift)
               | (1UL << 36)
               | (write ? 1UL << WriteBit : 0)
               | (field << ValueShift);
    }

    /// <summary>命令字 → mV（11 位符号扩展）。</summary>
    private static int Decode(ulong v)
    {
        var field = (long)((v >> ValueShift) & ValueMask);
        if ((field & 0x400) != 0) field -= 0x800;
        return (int)Math.Round(field / 1.024, MidpointRounding.AwayFromZero);
    }

    /// <summary>
    /// 0x150 邮箱事务锁。
    ///
    /// 读一路电压是**两条** MSR 操作：先往邮箱写命令字、再回读同一个 MSR；写一路是三条
    /// （写命令 → 写读命令 → 回读）。<see cref="MsrAccess"/> 只锁单次读写，两条之间被
    /// 别的线程插进来就会串台 —— 读回的是另一个平面的值，或者读到刚被清空的邮箱 0，
    /// 于是"写后校验"报出一个假的 Undervolt Protection（2026-12-06 审查 B3）。
    /// 采样线程的轮询与界面上的调压本来就同时存在，这把锁必须有。
    /// </summary>
    private static readonly object MailboxLock = new();

    /// <summary>
    /// 发一条"读命令"再回读同一个 MSR，拿原始值（调用方已持 <see cref="MailboxLock"/>）。
    /// 读 / 扫描 / 写后校验共用这一条事务，命令字的拼法只留一处。
    /// </summary>
    private static ulong? ReadRawLocked(FivrPlane plane)
    {
        if (!MsrAccess.Write(MsrOcMailbox, Command(plane, write: false, 0))) return null;
        return MsrAccess.Read(MsrOcMailbox);
    }

    /// <summary>读一个平面。设备不在 / 命令被拒 / 回读失败 ⇒ null。</summary>
    public static int? Read(FivrPlane plane)
    {
        lock (MailboxLock)
        {
            return ReadRawLocked(plane) is { } v ? Decode(v) : null;
        }
    }

    /// <summary>读六路。Core 与 Cache 都读不到就返回 null（整块不显示，而不是拿 0 顶替）。</summary>
    public static FivrOffsetValues? ReadAll()
    {
        if (!MsrAccess.Available) return null;

        lock (MailboxLock)
        {
            var values = new FivrOffsetValues(
                Read(FivrPlane.Core), Read(FivrPlane.Gt), Read(FivrPlane.Cache),
                Read(FivrPlane.GtUnslice), Read(FivrPlane.Sa), Read(FivrPlane.ECache));

            // Core 与 Cache 读不到就没什么可调的（这两路是主力）；其余缺了只影响自己那一行
            return values.Core is null && values.Cache is null ? null : values;
        }
    }

    /// <summary>
    /// **只读**扫描 0x150 的电压域：domain 0..<paramref name="maxDomain"/> 各发一条"读命令"，
    /// 打回原始回读值与解码结果。用来回答"这台机器到底有几路电压能调"。
    ///
    /// 背景：已实现的 0..3 是 Core / GT / Cache / SA。同一代桌面平台的 BIOS 里还有**独立的
    /// Atom L2（E-Core L2）电压偏移**，走的是同一条 mailbox ⇒ 笔记本上有没有、固件放不放行，
    /// 只能实测，不能照抄桌面。
    ///
    /// ⚠️ 只发读命令（bit32=0），不写任何设定；未知 domain 被拒也只是拿不到值。
    /// ⚠️ 回读结果在**低 32 位**（实测 0xF0002700 这种，高位是 0），所以不能拿 bit63 当判据。
    ///    低 32 位为 0 ⇒ 记为"无值"：**无法区分「这一路就是 0 mV」与「这一域根本不存在」**，
    ///    两者在 mailbox 上给出的回读一模一样（这点必须如实报，不许替固件下结论）。
    /// </summary>
    public static List<(int Domain, ulong Raw, int? Mv)> Scan(int maxDomain = 7)
    {
        var rows = new List<(int Domain, ulong Raw, int? Mv)>(maxDomain + 1);
        if (!MsrAccess.Available) return rows;

        // 整段扫描当成一个事务：中途被别的平面读写插进来，回读值就不属于这个 domain 了
        lock (MailboxLock)
        {
            for (var domain = 0; domain <= maxDomain; domain++)
            {
                if (ReadRawLocked((FivrPlane)domain) is not { } raw)
                {
                    rows.Add((domain, 0, null));
                    continue;
                }

                var hasValue = (raw & 0xFFFF_FFFF) != 0;
                rows.Add((domain, raw, hasValue ? Decode(raw) : null));
            }
        }

        return rows;
    }

    /// <summary>写一路电压偏移（mV，≤0）。回包是 `(ok, 读回值, 错误说明)`，ok **只代表写后读回一致**。
    ///
    /// 为什么不猜：固件开了 Undervolt Protection 时，写命令会被"接受"（设备返回成功）
    /// 但值不变 —— 只有读回来比对才能发现，否则界面就成了"拖了没反应"的死控件。
    /// </summary>
    public static (bool Ok, int? Now, string? Error) Write(FivrPlane plane, int milliVolts)
    {
        // 写入层自己兜底，不依赖调用方先钳制（加压与超深偏移都直接拒绝）：
        // 这两类值一旦漏进来就是改错电压，宁可在这里拦掉。
        if (milliVolts > MaxOffsetMv)
            return (false, null, $"禁止加压：偏移值必须 ≤ {MaxOffsetMv} mV（收到 {milliVolts} mV）");
        if (milliVolts < MinOffsetMv)
            return (false, null, $"偏移过深：低于 {MinOffsetMv} mV 的写入已拒绝（收到 {milliVolts} mV）");

        if (!MsrAccess.Available)
            return (false, null, "PawnIO 通道不可用（MSR 模块装不上或设备打不开）");

        // 写 + 写后读回必须是一个事务（Read 自己也会进这把锁，Monitor 可重入）
        lock (MailboxLock)
        {
            if (!MsrAccess.Write(MsrOcMailbox, Command(plane, write: true, milliVolts)))
                return (false, null, "写 MSR 0x150 被驱动拒绝");

            // ⚠️ 必须是"重新发读命令"，不能直接读 —— 见类注释
            var after = Read(plane);
            if (after is not { } got) return (false, null, "写后读不回来");

            // 1/1024 V 的量化：-125 会读回 -125；允许 1 mV 的量化误差
            if (Math.Abs(got - milliVolts) > 1)
                return (false, got, Loc.T($"写后读回不一致（写 {milliVolts} mV，读回 {got} mV）："
                    + "CPU 未接受电压偏移，可能被 BIOS 的 Undervolt Protection 或 Windows 内存完整性 / Hyper-V 阻止；"
                    + "功耗墙调整不受影响。"));

            return (true, got, null);
        }
    }
}
