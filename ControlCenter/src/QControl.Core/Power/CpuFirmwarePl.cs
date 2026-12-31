using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Core.Power;

/// <summary>
/// 机型档案里的「**固件功耗墙**」（`devices/*.json` 的 `power.firmware_pl`，一对 `[PL1, PL2]`）。
///
/// 为什么是**一对**而不是三档表（2026-11-29 真机标定后改）：
///   以前这里按档存三对（35/55/110 + 157），假设"EC 每档有一对墙"。实测推翻了这个假设：
///     ① 让原厂 ControlCenter 自己切办公 / 游戏 / 狂暴，同时读 `0x610` —— **三档全程不变**；
///     ② 我们切档（写 EC 0x0300）它也不变；
///     ③ 原厂注册表、原厂安装目录里都没有功耗字段，原厂主程序里也扫不到 35/55/110 的常量表。
///   ⇒ 这台机器的每档限功率是 EC/VRM 自己压的，**不经过 MSR**；`0x610` 里只有"最后一次被写的值"。
///   所以"固件墙"是**机器级的一个值**（开机时由 BIOS/EC 写一次），不是档级的三个值。
///   那 35/55/110 是"各档实际功耗"的实测值，不是墙 —— 别再拿它当原厂值写回 MSR。
///
/// 值从哪来：`power.firmware_pl` 由作者实测填写；没有就靠**本机开机观测**（<see cref="FirmwarePlBook"/>）。
/// 两边都没有 ⇒ null ⇒ 所有调用方一律"不动功耗墙"，并如实说清（重启后固件值会自己回来）。
/// </summary>
public static class CpuFirmwarePl
{
    /// <summary>从档案的 `power` 节点取固件墙；缺项 / 写坏 / 数值不合理 ⇒ null。</summary>
    public static (int Pl1, int Pl2)? Of(JsonNode? power)
    {
        if (power is not JsonObject p) return null;
        if (p["firmware_pl"] is not JsonArray a || a.Count != 2) return null;
        if (!TryInt(a[0], out var pl1) || !TryInt(a[1], out var pl2)) return null;
        return IsPlausible(pl1, pl2) ? (pl1, pl2) : null;
    }

    /// <summary>
    /// **BIOS / DPTF 按系统模式维护的那一份 PL1**（W）—— 机型档案 `power.dptf_pl1_by_mode[档]`。
    ///
    /// 为什么单独一个字段（2026-11-29 用户实测）：
    ///   原厂切办公 / 游戏 / 狂暴时，`0x610` 不变，但 BIOS/DPTF 的动态 PL1 按档变
    ///   （本机 35 / 55 / 110 W）。那一份是 BIOS/DPTF 在运行时写进 MMIO 的副本，CPU 取它与 MSR
    ///   中**更严**的一份 ⇒ 界面把 MSR 调到比它还高，实际长时功耗不会超过它。不标出来的话，
    ///   「写着 110 W 却只跑到 35 W」就成了假状态（本项目最忌讳那种）。
    ///
    /// ⚠️ 只有**作者实测过的机型**才有这个节点；缺项 ⇒ null ⇒ 界面什么都不标（不猜）。
    /// ⚠️ 值必须过 <see cref="CpuPowerLimit.Pl1Min"/>~<see cref="CpuPowerLimit.HardMax"/>；
    ///    越界一律当没写 —— 档案是人能手改的。
    /// </summary>
    public static int? DptfPl1Of(JsonNode? power, string? modeKey)
    {
        if (power is not JsonObject p || string.IsNullOrEmpty(modeKey)) return null;
        if (p["dptf_pl1_by_mode"] is not JsonObject m) return null;
        if (m[modeKey] is not JsonNode n || !Bounds.TryToDouble(n, out var d)) return null;
        var w = (int)Math.Round(d);
        return w is >= CpuPowerLimit.Pl1Min and <= CpuPowerLimit.HardMax ? w : null;
    }

    /// <summary>
    /// 一对墙值是否"物理上说得过去"：15 W ≤ 值 ≤ <see cref="CpuPowerLimit.HardMax"/>、PL2 ≥ PL1。
    ///
    /// ⚠️ **不套界面默认量程**（125/175）—— 别的机型原生 PL2 可能就是 200 W。
    /// 档案解析与开机观测共用这一条判据，免得两边各写一套、慢慢对不上。
    /// </summary>
    public static bool IsPlausible(int pl1, int pl2)
        => pl1 is >= CpuPowerLimit.Pl1Min and <= CpuPowerLimit.HardMax
           && pl2 is >= CpuPowerLimit.Pl2Min and <= CpuPowerLimit.HardMax
           && pl2 >= pl1;

    /// <summary>
    /// 把 MCHBAR 动态一对折算成「关闭配置 / 恢复出厂的交回目标」：不低于当前 MSR 的值。
    ///
    /// <para>
    /// 动态 PL1 随系统档位漂移，而只读通道拿不到"最高档的上限"。若正在低档位时把 MSR 直接
    /// 写成这一档的动态值，切到更高档位后 MSR 就会变成新的瓶颈。取 max 可保证这次交回
    /// 不会比之前更严；本机狂暴档动态值恰是 110/157，与静态基线一致，其余档也只会交回 110/157。
    /// </para>
    /// <para>
    /// ⚠️ 这个方法只用于**缺完整固件墙**的兜底，且调用方必须先用 <see cref="FirmwarePl2Cap"/>
    /// 把当前 MSR 封顶在固件 PL2 以内 —— 当前 MSR 本身可能是用户或外部工具设的高墙，
    /// 无条件取上包会把异常高墙固化成"固件墙"（见 <see cref="RestoreTarget"/>）。
    /// </para>
    /// </summary>
    public static (int Pl1, int Pl2)? RestorePair((int Pl1, int Pl2) dynamic,
                                                  (int Pl1, int Pl2)? currentMsr)
    {
        if (!IsPlausible(dynamic.Pl1, dynamic.Pl2)) return null;
        var pl1 = Math.Max(dynamic.Pl1, currentMsr?.Pl1 ?? 0);
        var pl2 = Math.Max(Math.Max(dynamic.Pl2, currentMsr?.Pl2 ?? 0), pl1);
        return IsPlausible(pl1, pl2) ? (pl1, pl2) : null;
    }

    /// <summary>
    /// 关闭配置 / 恢复出厂时真正交回固件的一对墙。
    ///
    /// <para>
    /// 当前 MSR **不是固件证据**：它可能是用户调高、或外部工具留下的值。把它纳入上包会导致
    /// 「交回固件」反而把 300/350 W 这类异常高墙写回 0x610（已知完整固件墙 110/157 W 时尤其危险）。
    /// 所以：
    /// <list type="number">
    /// <item>完整固件墙（档案 / 开机观测）与当刻 DPTF 动态墙都是固件侧证据，取两者上包；</item>
    /// <item>缺完整固件墙时，才允许当前 MSR 参与上包（避免低档位交回把 MSR 钉成新瓶颈），
    ///   但必须不超过 <paramref name="firmwarePl2Cap"/> —— MCHBAR 的固件 PL2 与档位无关，
    ///   是本机固件上限的可信依据；超过它说明那不是固件值，直接忽略。</item>
    /// </list>
    /// </para>
    /// </summary>
    public static (int Pl1, int Pl2)? RestoreTarget(
        (int Pl1, int Pl2)? full,
        (int Pl1, int Pl2)? dynamic,
        (int Pl1, int Pl2)? currentMsr,
        int? firmwarePl2Cap)
    {
        if (full is { } f)
            return dynamic is { } d ? RestorePair(f, d) : IsPlausible(f.Pl1, f.Pl2) ? f : null;

        if (dynamic is not { } dyn) return null;

        // 没有固件 PL2 上限证据时，只允许当前 MSR 不超过动态墙自身，绝不无条件抬到高值。
        var cap = firmwarePl2Cap is { } c && IsPlausible(c, c) ? c : dyn.Pl2;
        var safeNow = currentMsr is { } m
                      && IsPlausible(m.Pl1, m.Pl2)
                      && m.Pl1 <= cap && m.Pl2 <= cap
            ? m
            : ((int Pl1, int Pl2)?)null;
        return RestorePair(dyn, safeNow);
    }

    /// <summary>
    /// 只交回固件 PL2（没有完整一对）时，MSR 的 PL1 若高于它，必须一并压到 PL2。
    ///
    /// <para>
    /// Intel 要求 PL2 ≥ PL1；若当前 MSR 留着 200/200 这类外部高墙，而固件 PL2 只有 157 W，
    /// 只传 PL2 会让 `SetCpuLimit` 的配对校验拒绝整笔交回 —— 恢复出厂时连六路欠压清零都做不了。
    /// 此时把 PL1 压到 PL2 是唯一能让 PL2 生效、且不会制造新瓶颈的方向（CPU 本就受 MCHBAR
    /// 的固件 PL2 限制）。当前 PL1 不高于 PL2 时返回 null ⇒ 保持原值，绝不往高抬。
    /// </para>
    /// </summary>
    public static int? Pl1CeilingForPl2Only(int? currentPl1, int pl2)
        => currentPl1 is { } cur && cur > pl2 ? pl2 : null;

    /// <summary>
    /// 本套配置复位默认 PL1 的兜底限制：只有机器级固件墙可依据（档案缺少该档实测、
    /// 本机也还没观测到该档）时，不得把已经设得更低的配置反向抬到最高档的墙。
    /// 否则低档位（游戏 / 办公）的 DPTF 上限低于固件墙时，用户设的 55 W 点「复位」会变成 110 W。
    /// </summary>
    public static int GuardResetDefault(int wallPl1, int? savedPl1)
        => savedPl1 is { } saved && saved < wallPl1 ? saved : wallPl1;

    private static bool TryInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is null || !Bounds.TryToDouble(node, out var d)) return false;
        value = (int)Math.Round(d);
        return true;
    }
}
