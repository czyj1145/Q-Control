namespace QControl.Core.Ec;

/// <summary>
/// `0x0207`（SYS 第三路温度 / 转速）**什么时候允许发** —— 纯判定，不碰 EC，可单测。
///
/// <para>
/// 规则（2026-12-08 定）：**只有「验证过有三风扇的那台机器」才发**。三个条件全中：
/// <list type="number">
/// <item>档案验过（`verified: true`）；</item>
/// <item>本机型号名就是档案标定过的那台（`calibrated_for` 命中）—— 只靠「同模具」落进来的不算；</item>
/// <item>**档案自己声明三风扇**（`ec.fans` ≥ 3 且路数来源是 `profile`）——
///   靠 SKU 判上来的三路不算。</item>
/// </list>
/// 同模具的双风扇机（隐星 G16 Pro / G15 / ZERO）一律**一条都不发**。
/// </para>
///
/// <para>
/// 为什么这么严（G15 现场，2026-12-07 起连着三版）：
/// <list type="bullet">
/// <item>`0x0207` 是原厂**有条件才发**的命令 —— `FanControlPortable` 判 SKU 51/52 才读
///   （反编译实证），不是"所有广达固件都实现"的公共命令；</item>
/// <item>不认它的固件不是"回个空帧"，可能是在 EC 里等一个永远不来的条件 —— 之后整条
///   ACPI EC 事务链（含关机那条）一起等超时，只有拔电长按 30 秒才清得掉；</item>
/// <item>而"猜这台有没有第三路"的每一条路子都被证明会误伤：档案按模具家族认领 ⇒
///   同模具的别的型号继承 `verified`；`fans_by_sku` 的 0x33/0x35 只有第三方证据；
///   运行时靠读 0x0207 反推第三路，本身就是"拿别人的 EC 去赌"。</item>
/// </list>
/// 所以现在不猜了：**这台机器是几路风扇，只认档案写的那几路**。要 SYS 行就给这台机器
/// 自己一份三风扇的档案（一键采集），别再借参考机或 SKU 的信用。
/// </para>
///
/// <para>
/// ⚠️ 别把这条改成"未验证 / 两风扇也探一次试试"。试的那一次正是能把别人 EC 卡住的那一次，
///    而卡住之后用户看到的不是"少一路转速"，是关机卡死。
/// </para>
/// </summary>
public static class SysReadPolicy
{
    /// <summary>
    /// 这一拍要不要读 SYS。参数全是"已知事实"，判定本身不读任何状态。
    /// </summary>
    /// <param name="profileVerified">机型档案是否已标定过（档案顶层 `verified`）。</param>
    /// <param name="machineCalibrated">
    /// 这台机器的型号名是否就是档案标定过的那台（档案顶层 `calibrated_for` 命中本机
    /// SMBIOS 型号名）。**只靠同模具落进来的机型为 false**。
    /// </param>
    /// <param name="profileThreeFans">
    /// 档案自己声明了三风扇（`ec.fans` ≥ 3 且路数来源是 `profile`）。
    /// 靠 SKU 判上来的三路传 false —— 那是"这条产线有这个档"，不是"这台有第三颗风扇"。
    /// </param>
    /// <param name="hasCommand">档案声明了 `ec.cmd.sys_info`。</param>
    /// <param name="hasLayout">档案声明了 `ec.sys_layout`。</param>
    public static bool ShouldRead(bool profileVerified, bool machineCalibrated, bool profileThreeFans,
                                  bool hasCommand, bool hasLayout)
        => profileVerified && machineCalibrated && profileThreeFans && hasCommand && hasLayout;
}
