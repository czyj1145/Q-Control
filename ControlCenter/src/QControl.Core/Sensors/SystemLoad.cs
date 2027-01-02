namespace QControl.Core.Sensors;

/// <summary>
/// 系统级 CPU / GPU 占用判定：界面与后台采样据此在满载时降频让路。
///
/// <para>
/// 阈值取「用户已经能感到卡」的区间：CPU 85% / GPU 90% 算高负载，
/// 回落到 CPU 70% / GPU 80% 以下才算平静（迟滞，避免在阈值边上反复切节拍）。
/// 读不到读数（null）按「不是高负载」处理 —— 不能因为传感器缺测就把自己钉在降载档。
/// </para>
/// </summary>
public static class SystemLoad
{
    public const double CpuHighPct = 85;
    public const double GpuHighPct = 90;
    public const double CpuCalmPct = 70;
    public const double GpuCalmPct = 80;

    public static bool IsHigh(double? cpuPct, double? gpuPct)
        => cpuPct is >= CpuHighPct || gpuPct is >= GpuHighPct;

    public static bool IsCalm(double? cpuPct, double? gpuPct)
        => cpuPct is not >= CpuCalmPct && gpuPct is not >= GpuCalmPct;
}

/// <summary>
/// 高负载状态机（连续拍数 + 迟滞）：单拍尖峰不降频，持续高负载才进入，持续回落才退出。
///
/// <para>
/// 为什么需要它：CPU / GPU 被别的程序（游戏、渲染、烤机）吃满时，本程序继续按 2 Hz 采样、
/// 0.5 s 刷新界面，既跟满载的程序抢 CPU，也会让界面在 GPU 满载时更卡。降一档到 1 Hz
/// 对读数与风扇曲线几乎没有感知差异，却把本程序在这段时间的占用减半。
/// </para>
/// <para>
/// 纯判定、不碰硬件与 UI，方便单测；状态由调用方（采样线程 / 主窗口）各自持有。
/// </para>
/// </summary>
public sealed class LoadCadencePolicy
{
    /// <summary>连续这么多拍高占用才进入高负载档（插电 500 ms 一拍 ⇒ 约 1.5 秒）。</summary>
    public const int EnterTicks = 3;

    /// <summary>连续这么多拍回落到平静水位才退出（约 2 秒）。</summary>
    public const int ExitTicks = 4;

    private int _high;
    private int _calm;

    /// <summary>当前是否处于高负载档。</summary>
    public bool HighLoad { get; private set; }

    /// <summary>喂一拍读数。返回 true 表示状态发生了翻转（调用方据此切换节拍）。</summary>
    public bool Observe(double? cpuPct, double? gpuPct)
    {
        if (!HighLoad)
        {
            if (!SystemLoad.IsHigh(cpuPct, gpuPct)) { _high = 0; return false; }
            if (++_high < EnterTicks) return false;
            _high = 0;
            _calm = 0;
            HighLoad = true;
            return true;
        }

        if (!SystemLoad.IsCalm(cpuPct, gpuPct)) { _calm = 0; return false; }
        if (++_calm < ExitTicks) return false;
        _high = 0;
        _calm = 0;
        HighLoad = false;
        return true;
    }

    public void Reset()
    {
        _high = 0;
        _calm = 0;
        HighLoad = false;
    }
}
