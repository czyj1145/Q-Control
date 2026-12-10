namespace QControl.Core.Power;

/// <summary>
/// 插拔电源适配器时的性能模式自动切换规则（原厂控制中心的同款行为：
/// 拔掉适配器 ⇒ 切办公模式省电，插回去 ⇒ 恢复原来那一档）。
///
/// 这里**只做判断、不碰硬件**：真正写 EC / 切电源计划在 App 层的
/// `AppState.PowerMode.cs`。分成两半的理由是这一半是纯函数，
/// 能被单元测试逐条钉住（写 EC 的那一半只能在真机上验）。
/// </summary>
public static class PowerModePolicy
{
    /// <summary>省电档的键名（与 `presets.perf.modes` 的键一致）。</summary>
    public const string Office = "office";

    /// <summary>性能档的键名（与 `presets.perf.modes` / `last_mode` 一致）。</summary>
    public const string Game = "game";
    public const string Beast = "beast";

    /// <summary>
    /// 刚拔掉适配器：该切到哪一档。null = 什么都不做。
    /// 认不出当前档（<paramref name="currentMode"/> 为 null，例如换过机型/固件改了 APMD 码）
    /// 时也不动 —— 不知道现在是什么档，就没有"切走再切回"可言。
    /// </summary>
    public static string? TargetOnBattery(string? currentMode)
        => currentMode is null || currentMode == Office ? null : Office;

    /// <summary>
    /// 刚插回适配器：该恢复到哪一档。null = 什么都不做。
    /// <paramref name="currentMode"/> 与记住的档一致 ⇒ 本来就在那一档（用户自己切回去了），
    /// 不必再写一次 EC。
    /// </summary>
    public static string? TargetOnAc(string? remembered, string? currentMode)
        => remembered is null || remembered == Office || remembered == currentMode ? null : remembered;

    /// <summary>
    /// 电池上用户自己换了档（点界面上别的模式 / 按 FN+3）⇒ 之前记下的
    /// "插回电恢复成哪一档"应当作废：那是我们替他记的，他既然自己选了，就别再拿旧档覆盖他。
    ///
    /// ⚠️ 电池上"合法停留"的档有两个：<see cref="Office"/>（切换成功）和
    /// <paramref name="remembered"/>（切换没成功或还没写）。<b>只排除办公档不够</b>
    /// （2026-12-10 审查）：拔电后写 EC 失败时当前档仍是 remembered，旧判据会把它读成
    /// "用户手动切档"，日志谎报、账也白销 —— 用户什么都没做。
    /// </summary>
    public static bool UserTookOver(string? currentMode, string? remembered)
        => remembered is not null && currentMode is not null
           && currentMode != Office && currentMode != remembered;

    /// <summary>
    /// 开机时该恢复成哪一档（`perf.last_mode` 的回放规则）。null = 什么都不做。
    ///
    /// 与 <see cref="TargetOnAc"/> 的区别只在"记的是哪一档"：那边记的是"拔电前那一档"，
    /// 这边记的是"用户最后自己选的那一档"（`perf.last_mode`）。
    ///
    /// ⚠️ <paramref name="lastMode"/> 为 null / 认不出 ⇒ 一律返回 null。从没在这个程序里
    ///    选过档的机器，开机**一个字节都不写** —— 这是"默认态不能被读成默认动硬件"那条线。
    /// ⚠️ 当前档认不出（<paramref name="currentMode"/> 为 null）⇒ 也返回 null：
    ///    不知道现在是什么档就不该替用户判定"要不要恢复"，交给上层等下一拍。
    /// ⚠️ 当前已经是那一档 ⇒ 返回 null（不写重复命令）。
    /// </summary>
    public static string? BootRestoreTarget(string? lastMode, string? currentMode)
    {
        if (lastMode is not (Office or Game or Beast)) return null;
        if (currentMode is null) return null;
        return lastMode == currentMode ? null : lastMode;
    }

    /// <summary>
    /// 翻转确认：这一拍读到的 <paramref name="plugged"/> 能不能当真。
    ///
    /// 为什么需要（2026-11-17）：本机的 `GetSystemPowerStatus` 会偶发把 `ACLineStatus`
    /// 报成 0（电池），0.92~1.72 秒后又自己回 1 —— 实测四次，每次都触发了一次
    /// "拔电 → 切办公 → 插回 → 恢复"的 EC 写入。用户的原话是"我没断开电源"。
    ///
    /// 判据只有两条：要么这个值本来就已确认（<paramref name="confirmed"/> 相同），
    /// 要么它已经连续保持够 <paramref name="confirmMs"/>（真拔插不会 2 秒内插回去）。
    /// </summary>
    public static bool FlipConfirmed(bool? confirmed, bool plugged, long nowMs, long sinceMs, int confirmMs)
        => confirmed == plugged || nowMs - sinceMs >= confirmMs;
}
