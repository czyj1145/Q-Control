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
    /// 一对墙值是否"物理上说得过去"：15 W ≤ 值 ≤ <see cref="CpuPowerLimit.HardMax"/>、PL2 ≥ PL1。
    ///
    /// ⚠️ **不套界面默认量程**（125/175）—— 别的机型原生 PL2 可能就是 200 W。
    /// 档案解析与开机观测共用这一条判据，免得两边各写一套、慢慢对不上。
    /// </summary>
    public static bool IsPlausible(int pl1, int pl2)
        => pl1 is >= CpuPowerLimit.Pl1Min and <= CpuPowerLimit.HardMax
           && pl2 is >= CpuPowerLimit.Pl2Min and <= CpuPowerLimit.HardMax
           && pl2 >= pl1;

    private static bool TryInt(JsonNode? node, out int value)
    {
        value = 0;
        if (node is null || !Bounds.TryToDouble(node, out var d)) return false;
        value = (int)Math.Round(d);
        return true;
    }
}
