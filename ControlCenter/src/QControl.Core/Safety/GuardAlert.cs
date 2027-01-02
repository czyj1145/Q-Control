namespace QControl.Core.Safety;

/// <summary>告警代码。**字符串是契约**（接口 / 日志 / 界面都用它做键），别随便改名。</summary>
public static class GuardCodes
{
    /// <summary>温度越过告警线并持续成立。</summary>
    public const string ThermalHigh = "thermal_high";

    /// <summary>温度越过危险线（同样要求持续，只是秒数更短）。</summary>
    public const string ThermalCritical = "thermal_critical";

    /// <summary>
    /// 温度读数本身不可信（读回了越界的值），超温判据因此无从成立。
    ///
    /// <para>
    /// 与「没读到」严格区分：<c>0</c> / <c>0xFFFFFFFF</c> 这类抖动值会被过滤掉，
    /// 过滤之后温度一路就当"没有传感器"处理 —— 若传感器真的坏了、或者机器真的烧到
    /// 量程之外，超温告警会**永远静默**。这条告警就是给那种情况兜底：
    /// 不把越界值喂进阈值（那会在未标定机型上天天误报「温度危险」），
    /// 但如实告诉用户"这一路温度现在判不了"。
    /// </para>
    /// </summary>
    public const string TempUnreadable = "temp_unreadable";

    /// <summary>风扇卡死（判据在 `FanStuckGuard`，这里只负责抬成一条告警）。</summary>
    public const string FanStuck = "fan_stuck";

    /// <summary>EC 链路被断路器断开（连续往返失败，写已停）。</summary>
    public const string EcLinkLost = "ec_link_lost";

    /// <summary>本该能写的场景下，写命令被守卫连续拒绝。</summary>
    public const string WriteDenied = "write_denied";

    /// <summary>EC 写入速率超过护栏阈值（写命令可能失控循环）。</summary>
    public const string WriteStorm = "write_storm";

    /// <summary>上次 MSR 写入后机器没能确认（蓝屏 / 断电 / 强杀），已自动回退并关掉 CPU 调校。</summary>
    public const string CpuRollback = "cpu_rollback";

    /// <summary>上次运行是蓝屏结束的：本次跳过超频 / 降压重放，并关掉对应开关（2026-12-02）。</summary>
    public const string BugcheckRollback = "bugcheck_rollback";

    /// <summary>上次运行期间显卡驱动被重置过一次（TDR / 事件 4101）。单次只提示，不关任何开关。</summary>
    public const string TdrOnce = "tdr_once";

    /// <summary>上次运行期间显卡驱动反复重置（≥2 次 TDR）：已关掉超频自动应用。</summary>
    public const string TdrRepeat = "tdr_repeat";

    /// <summary>我们写进 EC 的值被别的程序改掉了（原厂服务在抢 EC）。</summary>
    public const string EcDrift = "ec_drift";

    /// <summary>显卡模式写进去了，但重启后固件没有按它生效。</summary>
    public const string GfxSwitchFailed = "gfx_switch_failed";

    /// <summary>
    /// 启动保护（安全模式 / 启动静默）：检测到连续异常断电重启或刚切过显卡模式，
    /// 本次开机推后所有 EC 事务。防的是"开机 → 卡死 → 重启"循环（2027-01-02 R16 Pro）。
    /// </summary>
    public const string BootSafeMode = "boot_safe_mode";

    public static string Title(string code) => code switch
    {
        ThermalHigh => "温度偏高",
        ThermalCritical => "温度危险",
        TempUnreadable => "温度读数不可信",
        FanStuck => "风扇卡死",
        EcLinkLost => "EC 无响应",
        WriteDenied => "EC 写入被拒",
        WriteStorm => "EC 写入速率超限",
        CpuRollback => "CPU 调校已回退",
        BugcheckRollback => "蓝屏后已降级",
        TdrOnce => "显卡驱动重置过一次",
        TdrRepeat => "显卡驱动反复重置",
        EcDrift => "EC 设定被改写",
        GfxSwitchFailed => "显卡模式没切成功",
        BootSafeMode => "启动保护已生效",
        _ => code,
    };
}

/// <summary>告警级别。数值可直接比大小（谁更严重）。</summary>
public enum GuardSeverity
{
    /// <summary>提示：不影响使用，但值得知道。</summary>
    Info = 0,

    /// <summary>告警：需要用户处理或留意（高温、写入被拒）。</summary>
    Warn = 1,

    /// <summary>危险：已经处在会伤硬件/丢数据的边缘（危险温度）。</summary>
    Critical = 2,
}

public static class GuardSeverityText
{
    public static string Key(GuardSeverity s) => s switch
    {
        GuardSeverity.Critical => "critical",
        GuardSeverity.Warn => "warn",
        _ => "info",
    };

    public static string Chinese(GuardSeverity s) => s switch
    {
        GuardSeverity.Critical => "危险",
        GuardSeverity.Warn => "告警",
        _ => "提示",
    };
}

/// <summary>
/// 一条告警（不含墙钟时间：判定器只认"传进来的秒"，时间戳由 App 层落库时打）。
/// </summary>
/// <param name="Code">见 <see cref="GuardCodes"/>。</param>
/// <param name="Severity">级别（可能随条件变化上调）。</param>
/// <param name="Title">一句话标题（给界面/日志）。</param>
/// <param name="Detail">具体数值与判据（复盘时看这个）。</param>
/// <param name="HeldSeconds">这一条的条件已经持续了多久。</param>
public readonly record struct GuardAlert(
    string Code,
    GuardSeverity Severity,
    string Title,
    string Detail,
    double HeldSeconds);

/// <summary>
/// 一拍读数（判定器的唯一输入）。**全部允许 null**：读不到就不参与判据，
/// 绝不拿 0 或上一次的值冒充。
/// </summary>
public readonly record struct GuardSample(
    double? CpuTempC,
    double? GpuTempC,
    int? CpuRpm,
    int? GpuRpm,
    bool EcLinkOpen,
    string? EcLinkError,
    bool FanStuck,
    string? FanStuckReason,
    int? FanStuckFan,
    bool WritesAllowed,
    bool Admin,
    int DeniedWritesTotal,
    bool StormTripped,
    int StormBlocks,
    string? EcDrift = null,
    string? TempUnreadable = null);

/// <summary>
/// 一拍判定的结果。
/// <para>
/// <see cref="Active"/> = 现在仍然成立的告警（界面画这个）；
/// <see cref="Raised"/> = **这一拍新产生或升级**的（App 只把这一部分写进日志/告警库，
/// 否则每秒一条会立刻把日志刷满）；<see cref="Cleared"/> = 这一拍恢复的代码。
/// </para>
/// </summary>
public readonly record struct GuardSnapshot(
    IReadOnlyList<GuardAlert> Active,
    IReadOnlyList<GuardAlert> Raised,
    IReadOnlyList<string> Cleared,
    GuardSeverity? Highest)
{
    public bool Ok => Active.Count == 0;

    public static GuardSnapshot Empty { get; } = new([], [], [], null);
}
