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
    /// 开机时该重放哪一档（`perf.last_mode` 的回放规则）。null = 什么都不做。
    ///
    /// 与 <see cref="TargetOnAc"/> 的区别有两处：那边记的是"拔电前那一档"，这边记的是
    /// "用户最后自己选的那一档"（`perf.last_mode`）；那边"已经在原档就不写"，这边
    /// **即使 EC 读回已经是那一档也要重放一次 0x0300**。
    ///
    /// ⚠️ 为什么不能按"已经在那一档"跳过（2026-12-16 机械师曙光16 反馈）：
    ///    热重启时 EC 的 APMD 会保留上一档（读回已经是狂暴模式，界面也显示在狂暴），
    ///    但固件按档给显卡的 TGP 墙 / DPTF PL1 只在真正写 0x0300 时才重设，开机后仍是
    ///    默认值（约 90W），再点一次狂暴重写同一帧才恢复；关机再开机 APMD 复位成别的档，
    ///    所以只有重启复发。原厂控制中心也是开机按 ModeBeforeDC 无条件重放一次 0x0300。
    ///
    /// ⚠️ 当前档认不出（<paramref name="currentMode"/> 为 null）⇒ 也返回 null：
    ///    这一拍 EC 没读到档位，交给上层等下一拍，不拿未知状态做判断。
    /// ⚠️ <paramref name="lastMode"/> 为 null / 认不出时，先看 <paramref name="oemLastMode"/>：
    ///    原厂控制中心把用户最后在插电时选的档记在注册表 `ModeBeforeDC` 里，开机按它重放
    ///    `0x0300`（不靠 EC 跨重启保持，APMD 不跨重启）。用户从原厂换用本控制中心、
    ///    `last_mode` 还没写过时，沿用原厂记录才是「用户最后选的那一档」；
    ///    这一步只读原厂键，不需要原厂在运行，非 NL5 机型没有该键自然跳过。
    /// ⚠️ 两份记忆都有且不一致：只有 EC 当前读回正好等于原厂那份时，才说明原厂后来切过档
    ///    （热重启 APMD 保留最后实际档，而本程序的切档会同步原厂键，不一致只可能来自原厂
    ///    或别的工具刚改过 EC）；此时跟原厂，其余仍以本程序记忆为准，避免把用户在本程序
    ///    选过的档覆盖掉。
    /// ⚠️ 两处记忆都没有时：EC 若停在默认最低档（<see cref="Office"/>）则一律返回 null ——
    ///    从没选过档的机器，开机**一个字节都不写**，守住"默认态不能被读成默认动硬件"那条线；
    ///    但 EC 当前读回是游戏 / 狂暴这类非默认档时，必须按当前档同档重放一次 0x0300。
    ///    `last_mode` 可能因为「恢复出厂」、手改配置或只按过 FN 而缺失，此时显卡 TGP 墙
    ///    仍被固件按档给（狂暴 140 W）；不重写同一帧，开机就停在默认约 90 W，
    ///    用户得手动再点一次同档才恢复。同档重放不改用户可见档位，通用且不写死任何机型数值。
    /// </summary>
    public static string? BootRestoreTarget(string? lastMode, string? currentMode,
                                            string? oemLastMode = null)
    {
        if (currentMode is not (Office or Game or Beast)) return null;
        var lastKnown = lastMode is (Office or Game or Beast);
        var oemKnown = oemLastMode is (Office or Game or Beast);
        if (lastKnown && oemKnown && !string.Equals(lastMode, oemLastMode, System.StringComparison.Ordinal))
        {
            if (string.Equals(currentMode, oemLastMode, System.StringComparison.Ordinal))
                return oemLastMode;
            return lastMode;
        }
        if (lastKnown) return lastMode;
        if (oemKnown) return oemLastMode;
        return currentMode is Game or Beast ? currentMode : null;
    }

    /// <summary>
    /// 自动切档要不要弹 OSD：开机重放是程序内部恢复（用户没做任何操作），不弹；
    /// 运行中的自动切档（拔电/插回、进程联动、还档）仍弹出来让用户知道档位变了。
    /// </summary>
    public static bool AutoSwitchShowsOsd(bool bootReplay) => !bootReplay;

    /// <summary>开机恢复时供电形态这一道门的结论。</summary>
    public enum BootPowerVerdict
    {
        /// <summary>还没有确认过（读不到 / 刚开机电池驱动未就绪 / 抖动观察中）⇒ 下一拍再看。</summary>
        Wait,
        /// <summary>已确认插着适配器 ⇒ 可以下发恢复。</summary>
        Apply,
        /// <summary>已确认在用电池 ⇒ 这次开机跳过恢复（不替用户拉功耗）。</summary>
        SkipBattery,
    }

    /// <summary>
    /// 开机恢复对供电形态的判据。传进来的是**已确认**的读数（上层用
    /// <see cref="FlipConfirmed"/> 那道确认门判），`null` = 还没确认。
    ///
    /// 为什么不能把 `null` 当成"电池"直接跳过：刚开机 `GetSystemPowerStatus` 可能还没填
    /// 状态（`plugged` 缺席），或偶发把插电报成电池 1~2 秒；一次读错就让本次开机永久放弃
    /// 恢复档位 —— 用户看到的是重启后 GPU 功耗停在默认档（约 90~100 W），必须手动再点一次
    /// 狂暴模式，而重装 / 重开机时序不同时又自己消失。
    /// </summary>
    public static BootPowerVerdict BootPower(bool? confirmedPlugged)
        => confirmedPlugged switch
        {
            null => BootPowerVerdict.Wait,
            false => BootPowerVerdict.SkipBattery,
            true => BootPowerVerdict.Apply,
        };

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
