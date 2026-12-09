namespace QControl.Core.Ec;

/// <summary>
/// 「这条读命令能不能发」—— 纯判定，不碰 EC，可单测。
///
/// <para>
/// 采集 / 报告 / 采样都会把档案声明为只读的命令**通读一遍**（`ec.read_only`）。
/// 对 `0x0200` / `0x0201` / `0x0202` / `0x0203` 是安全的：它们是原厂对**所有** SKU 都发的公共读。
/// </para>
///
/// <para>
/// `0x0207` 不是。原厂 `FanControlPortable` 判 SKU 51/52 才读（反编译实证），
/// 没实现它的固件不是"回个空帧"，而是让整条 ACPI EC 事务链一起等超时 ——
/// 现场表现就是**采集一开始就读不到数据**，之后关机要长按电源键、拔电 30 秒才清得掉。
/// 所以它从"公共只读"里摘出来，单独由 <see cref="SysReadPolicy"/> 放行。
/// </para>
///
/// <para>
/// ⚠️ **别把 `0x0207` 加回 `ec.read_only` 的通读列表**（2026-12-09 之前就是这样）：
/// 未适配机型借 `quanta-gmwmi-generic` 的命令表，一点「一键采集」就先把这一条发出去，
/// 于是整个采集在第一段就死 —— 报告里只剩一行"EC 读 0x0207（gpu_info）失败"。
/// 档案里保留这个键是**证据**（这台固件有这一组），不是"允许通读"的许可。
/// </para>
/// </summary>
public static class EcReadGuard
{
    /// <summary>SYS 第三路（原厂 VGAT / RPM5 也在这一组）：有条件才发的读命令。</summary>
    public const ushort ConditionalSys = 0x0207;

    /// <summary>项目铁律：EC RAM 测试区，连读都不读。</summary>
    public const ushort Forbidden = 0x0400;

    /// <summary>
    /// 这条读命令现在能不能发。
    /// </summary>
    /// <param name="sub">读组号。</param>
    /// <param name="allowSys">
    /// 这台机器被证明有三风扇（`Device.SysChannelAllowed`：档案自己声明 `fans>=3` 且路数来源是
    /// profile）。false 时 `0x0207` 一条都不发。
    /// </param>
    public static bool Allowed(ushort sub, bool allowSys)
    {
        if (sub == Forbidden) return false;
        if (sub == ConditionalSys) return allowSys;
        return true;
    }

    /// <summary>档案声明了这条有条件命令（用来决定"要不要在报告里解释为什么没读"）。</summary>
    public static bool Declares(ushort sub) => sub == ConditionalSys;
}
