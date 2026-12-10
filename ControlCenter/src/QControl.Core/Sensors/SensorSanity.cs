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

    /// <summary>滤掉越界或非有限的功耗值。null 保留为 null，交给既有的整行隐藏约定。</summary>
    public static double? GpuPowerW(double? watts)
        => watts is { } w && double.IsFinite(w) && w >= 0 && w <= GpuPowerMaxW ? w : null;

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
