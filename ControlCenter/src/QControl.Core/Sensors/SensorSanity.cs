namespace QControl.Core.Sensors;

/// <summary>
/// 传感器读数的合理性判据。拿不到或明显不可能的值一律给 null，由界面整行隐藏；
/// 不给 0、也不给一个"看起来能画"的错值。
/// </summary>
public static class SensorSanity
{
    /// <summary>
    /// 显卡实时功耗上限（W）。笔记本独显的功耗墙在几十到两百瓦，桌面旗舰也不到 1000 W；
    /// 驱动把单位报成毫瓦或字段错位时会读到几千瓦，这类值不可信。
    /// </summary>
    public const double GpuPowerMaxW = 1000;

    /// <summary>可信功耗墙的下限（W）。墙读到 0 或几瓦属于驱动异常，不能拿来当判据。</summary>
    public const double GpuPowerLimitMinW = 10;

    /// <summary>
    /// 核心频率低于此值时判定为「没跑起来」（P8 / 刚唤醒 / 空闲），
    /// 此时驱动遥测即使返回几百瓦也不是真实负载。
    /// </summary>
    public const double GpuLowClockMhz = 800;

    /// <summary>低频率下不可能达到的功耗（W）。解锁到 250 W 的真负载必然伴随高频。</summary>
    public const double GpuLowClockPowerMaxW = 250;

    /// <summary>低频状态下允许相对近几拍基线突增的余量（W）。</summary>
    private const double GpuSpikeBaseW = 60;
    private const double GpuSpikeFactor = 4;
    private const double GpuSpikeMinThresholdW = 80;

    /// <summary>滤掉越界或非有限的功耗值。null 保留为 null，交给既有的整行隐藏约定。</summary>
    public static double? GpuPowerW(double? watts)
        => watts is { } w && double.IsFinite(w) && w >= 0 && w <= GpuPowerMaxW ? w : null;

    /// <summary>滤掉不可信的功耗墙值（驱动偶尔把 4294967.50 W 之类的数当墙报出来）。</summary>
    public static double? GpuPowerLimitW(double? watts)
        => watts is { } w && double.IsFinite(w) && w >= GpuPowerLimitMinW && w <= GpuPowerMaxW ? w : null;

    /// <summary>
    /// 只用绝对上界 + 同拍核心频率 + 近几拍功耗基线判假，不拿「当前功耗墙」当硬上限：
    /// 移动端显卡可解锁功耗（5080 Laptop 250 W、5070 Ti Laptop 180 W 等），
    /// 墙是驱动策略值而非物理上限，按墙砍会误杀解锁后的真实功耗。
    ///
    /// 驱动遥测失效的特征是「核心没跑起来却报几百瓦」或「相对基线瞬间跳变」，
    /// 而真实高功耗必然伴随高频率、且与前后拍连续。
    /// </summary>
    public static double? GpuPowerW(double? watts, double? clockMhz, double? recentMedianW)
    {
        var w = GpuPowerW(watts);
        if (w is null) return null;
        if (clockMhz is not { } c || c >= GpuLowClockMhz) return w;

        if (w > GpuLowClockPowerMaxW) return null;
        if (recentMedianW is { } m && m >= 5
            && w > Math.Max(GpuSpikeMinThresholdW, m * GpuSpikeFactor + GpuSpikeBaseW)) return null;
        return w;
    }

    /// <summary>显卡核心温度上限（℃）。笔记本独显满负载很少超过 110，125 留足余量。</summary>
    public const double GpuTempMaxC = 125;

    /// <summary>核心频率上限（MHz）。</summary>
    public const double ClockMaxMhz = 10_000;

    /// <summary>温度：非有限、负数或超过 125 ℃ 的值不是读数。</summary>
    public static double? TemperatureC(double? celsius)
        => celsius is { } c && double.IsFinite(c) && c >= 0 && c <= GpuTempMaxC ? c : null;

    /// <summary>占用率：百分比必须在 0~100 之间。</summary>
    public static double? Percent(double? value)
        => value is { } p && double.IsFinite(p) && p >= 0 && p <= 100 ? p : null;

    /// <summary>核心频率：非有限、负数或超过 10 GHz 的值不是读数。</summary>
    public static double? ClockMhz(double? mhz)
        => mhz is { } v && double.IsFinite(v) && v >= 0 && v <= ClockMaxMhz ? v : null;
}
