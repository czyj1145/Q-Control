namespace QControl.Core.Ec;

/// <summary>
/// `0x0207`（SYS 第三路温度 / 转速）**什么时候允许发** —— 纯判定，不碰 EC，可单测。
///
/// <para>
/// 规则只有一条（2026-12-07 定）：**档案没在这台机器上验过（`verified: false`），
/// 就一条 `0x0207` 都不发**。验证过的档案（NL5 / 猎刃 16 / ZERO）照旧按风扇路数与
/// 探测节奏读。
/// </para>
///
/// <para>
/// 为什么要把这条单独拎出来（G15 现场）：
/// <list type="bullet">
/// <item>`0x0207` 是原厂**有条件才发**的命令 —— `FanControlPortable` 判 SKU 51/52 才读
///   （反编译实证），不是"所有广达固件都实现"的公共命令；</item>
/// <item>通用档案（`quanta-gmwmi-generic`）的认领条件只有「存在 RW_GMWMI」，
///   覆盖的是我们**一台都没实测过**的机器。这类机器不回话时未必是"回个空帧"，
///   可能是在 EC 里等一个永远不来的条件 —— 之后整条 ACPI EC 事务链（含关机那条）
///   一起等超时，只有拔电长按 30 秒才清得掉；</item>
/// <item>代价很小：少一个 SYS 圆圈。要它的机器跑一次「一键采集」就能把档案验成
///   verified，那时这条自动放行。</item>
/// </list>
/// </para>
///
/// <para>
/// ⚠️ 别把这条改成"未验证也探一次试试"。试的那一次正是能把别人 EC 卡住的那一次，
///    而卡住之后用户看到的不是"少一路转速"，是关机卡死。
/// </para>
/// </summary>
public static class SysReadPolicy
{
    /// <summary>
    /// 这一拍要不要读 SYS。参数全是"已知事实"，判定本身不读任何状态。
    /// </summary>
    /// <param name="profileVerified">机型档案是否已在这台机器上实测过（档案顶层 `verified`）。</param>
    /// <param name="fans">当前认定的风扇路数（≥3 = 本来就要读 SYS）。</param>
    /// <param name="sysProbe">档案是否允许"靠读 0x0207 发现第三路"（`ec.sys_probe`）。</param>
    /// <param name="probeDue">探测节奏是否到点（见 <see cref="ThirdFanProbe.ShouldSample"/>）。</param>
    /// <param name="hasCommand">档案声明了 `ec.cmd.sys_info`。</param>
    /// <param name="hasLayout">档案声明了 `ec.sys_layout`。</param>
    public static bool ShouldRead(bool profileVerified, int fans, bool sysProbe, bool probeDue,
                                  bool hasCommand, bool hasLayout)
        => profileVerified && hasCommand && hasLayout
           && (fans >= 3 || (fans < 3 && sysProbe && probeDue));
}
