namespace QControl.Core.Ec;

/// <summary>
/// `0x0207`（SYS 第三路温度 / 转速）**什么时候允许发** —— 纯判定，不碰 EC，可单测。
///
/// <para>
/// 规则（2026-12-08 定）：**只有「这台机器被证明有三风扇」才发**。三个条件全中：
/// <list type="number">
/// <item>**本机可信**（`Device.MachineTrusted`）—— 档案验过 ∧ 型号名命中 `calibrated_for`，
///   **或** 档案来自本机用户目录（一键采集的产物）。只靠「同模具」落进来的不算；</item>
/// <item>**档案自己声明三风扇**（`ec.fans` ≥ 3 且路数来源是 `profile`）——
///   靠 SKU 判上来的三路不算；</item>
/// <item>档案声明了 `ec.cmd.sys_info` 与 `ec.sys_layout`。</item>
/// </list>
/// 同模具的双风扇机（隐星 G16 Pro / G15 / ZERO）一律**一条都不发**。
/// </para>
///
/// <para>
/// ⚠️ 为什么用户采集的档案可以算「本机可信」（2026-12-08 晚）：`fans: 3` 是**作者按实测**
///    写进档案的（或在已声明三风扇的机器上采集复现的），这句话本身就包含
///    "这台固件答过 0x0207、而且报了可信的 SYS 转速"这条证据，不是借参考机的命令表去赌。
///    判据要和**写侧**（`Device.SysChannelAllowed` → UFA3 下发）同源：
///    以前读侧多要求 `calibrated_for`，于是刚采集完的三风扇机只写不读 ——
///    SYS 圈没有温度、曲线也不控第三路。
/// </para>
///
/// <para>
/// ⚠️ **采集不再自己"试"这一条**（2026-12-09）：`0x0207` 从"只读通读"里摘了出去
///    （见 <see cref="EcReadGuard"/>）。以前 `MachineAdopt` 只看"档案里有没有 sys_info +
///    sys_layout"，而 generic 档案两样都有 —— 未适配机型一点「一键采集」就先发三条 0x0207，
///    在没实现它的固件上直接卡死 EC（现场：采集一开始就读不到数据、之后关机要长按）。
///    现在采集与运行期同一条判据：**档案没声明三风扇，一条都不发**。
///    代价：全新三风扇模具拿不到 SYS 读数，得由作者按实测给这台机器一份三风扇档案。
/// </para>
/// </summary>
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
/// ⚠️ 别把这条改成"有 RW_GMWMI 就探一次"或"两风扇也探一次试试"。试的那一次正是能把
///    别人 EC 卡住的那一次，而卡住之后用户看到的不是"少一路转速"，是关机卡死。
///    用户档案能进来，是因为采集时**已经**发过 0x0207 并读到过可信转速（见上一段），
///    不是"没证据也放行"。
/// </para>
/// </summary>
public static class SysReadPolicy
{
    /// <summary>
    /// 这一拍要不要读 SYS。参数全是"已知事实"，判定本身不读任何状态。
    /// </summary>
    /// <param name="machineTrusted">
    /// 本机可信（`Device.MachineTrusted`）：档案验过 ∧ 型号名命中 `calibrated_for`，
    /// **或** 档案来自本机用户目录（一键采集）。**只靠同模具 / SKU 落进来的机型为 false**。
    /// </param>
    /// <param name="profileThreeFans">
    /// 档案自己声明了三风扇（`ec.fans` ≥ 3 且路数来源是 `profile`）。
    /// 靠 SKU 判上来的三路传 false —— 那是"这条产线有这个档"，不是"这台有第三颗风扇"。
    /// </param>
    /// <param name="hasCommand">档案声明了 `ec.cmd.sys_info`。</param>
    /// <param name="hasLayout">档案声明了 `ec.sys_layout`。</param>
    public static bool ShouldRead(bool machineTrusted, bool profileThreeFans,
                                  bool hasCommand, bool hasLayout)
        => machineTrusted && profileThreeFans && hasCommand && hasLayout;
}
