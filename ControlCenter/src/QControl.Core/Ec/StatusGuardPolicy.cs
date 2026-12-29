namespace QControl.Core.Ec;

/// <summary>读取 0x0200 之后，为抵消其把 0x0206 从 0 置为 1 的副作用该做的恢复动作。</summary>
public enum StatusGuardAction
{
    /// <summary>不需要恢复（采集 / 观察 / 纯探针，或 EC 里本来就在接管状态）。</summary>
    None,

    /// <summary>只写 0x0206=0，把接管标志清回自动。</summary>
    ClearTakeoverOnly,

    /// <summary>写 0x0206=0 并把三路 UFA 全写 0xFF，连可能残留的目标转速一起交回固件。</summary>
    ReleaseFanToEc,
}

/// <summary>
/// 0x0200 读副作用的恢复判据 —— 纯逻辑，可单测。
///
/// <para>
/// 本机实测：读取 0x0200 会把 0x0206 从 0 置为 1。因此默认非接管状态下，每拍读完 0x0200
/// 都必须把 0x0206 清回 0，否则固件会被切到接管状态。但三路 UFA 的 0xFF 交回只需在
/// 「首次（清掉进程崩溃可能留下的残留目标）」做一次；之后本进程没有钉过转速，
/// 每拍再写一遍 0x0205 只是给 8051 的 ACPI 邮箱施加无谓的写负载。
/// </para>
/// </summary>
public static class StatusGuardPolicy
{
    public static StatusGuardAction Decide(
        bool canGuard,
        bool controlling,
        bool beforeZero,
        bool ufaClearedOnce,
        bool fanWriteRejected)
    {
        if (!canGuard || controlling || !beforeZero) return StatusGuardAction.None;
        // 本会话 UFA 已被拒时绝不每拍撞 0x0205；已经交回过一次后也不必再重复清 UFA。
        return fanWriteRejected || ufaClearedOnce
            ? StatusGuardAction.ClearTakeoverOnly
            : StatusGuardAction.ReleaseFanToEc;
    }
}
