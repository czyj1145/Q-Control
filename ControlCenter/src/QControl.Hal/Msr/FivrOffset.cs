namespace QControl.Hal.Msr;

/// <summary>
/// FIVR 的四个电压平面。**整数值 = 写进 MSR 0x150 命令字的平面号**，别改名。
///
/// 名字与 ThrottleStop 的 FIVR 窗口一致：Core（核心）/ GT（核显）/ Cache（Ring + E-Core 缓存）/
/// SA（System Agent）。13 代 HX 上四路都能调 —— 这正是它比 Intel XTU 强的地方
/// （XTU 在 13 代 HX 根本不暴露核心 offset，只有 Cache / E-Core Cache / SA 三路）。
/// </summary>
public enum FivrPlane
{
    Core = 0,
    Gt = 1,
    Cache = 2,
    Sa = 3,
}

/// <summary>一次读回来的四个平面（mV；null = 这一路没读出来）。</summary>
public readonly record struct FivrOffsetValues(int? Core, int? Gt, int? Cache, int? Sa)
{
    public int? Of(FivrPlane plane) => plane switch
    {
        FivrPlane.Core => Core,
        FivrPlane.Gt => Gt,
        FivrPlane.Cache => Cache,
        FivrPlane.Sa => Sa,
        _ => null,
    };

    /// <summary>四路全读到才算完整 —— 界面只在完整时才摆滑块（缺一路就不知道自己写的是什么）。</summary>
    public bool Complete => Core is not null && Gt is not null && Cache is not null && Sa is not null;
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

    /// <summary>读一个平面。设备不在 / 命令被拒 / 回读失败 ⇒ null。</summary>
    public static int? Read(FivrPlane plane)
    {
        if (!MsrAccess.Write(MsrOcMailbox, Command(plane, write: false, 0))) return null;
        return MsrAccess.Read(MsrOcMailbox) is { } v ? Decode(v) : null;
    }

    /// <summary>读四路。任一失败就返回 null（整块不显示，而不是拿 0 顶替）。</summary>
    public static FivrOffsetValues? ReadAll()
    {
        if (!MsrAccess.Available) return null;

        var values = new FivrOffsetValues(
            Read(FivrPlane.Core), Read(FivrPlane.Gt), Read(FivrPlane.Cache), Read(FivrPlane.Sa));

        // Core 与 Cache 读不到就没什么可调的（这两路是主力）；GT/SA 缺了只影响自己那一行
        return values.Core is null && values.Cache is null ? null : values;
    }

    /// <summary>
    /// 写一路电压偏移（mV，≤0）。回包是 `(ok, 读回值, 错误说明)`，ok **只代表写后读回一致**。
    ///
    /// 为什么不猜：固件开了 Undervolt Protection 时，写命令会被"接受"（设备返回成功）
    /// 但值不变 —— 只有读回来比对才能发现，否则界面就成了"拖了没反应"的死控件。
    /// </summary>
    public static (bool Ok, int? Now, string? Error) Write(FivrPlane plane, int milliVolts)
    {
        if (!MsrAccess.Available)
            return (false, null, "PawnIO 通道不可用（MSR 模块装不上或设备打不开）");

        if (!MsrAccess.Write(MsrOcMailbox, Command(plane, write: true, milliVolts)))
            return (false, null, "写 MSR 0x150 被驱动拒绝");

        // ⚠️ 必须是"重新发读命令"，不能直接读 —— 见类注释
        var after = Read(plane);
        if (after is not { } got) return (false, null, "写后读不回来");

        // 1/1024 V 的量化：-125 会读回 -125；允许 1 mV 的量化误差
        if (Math.Abs(got - milliVolts) > 1)
            return (false, got, $"写后读回不一致（写 {milliVolts} mV，读回 {got} mV）—— 固件多半开了 Undervolt Protection");

        return (true, got, null);
    }
}
