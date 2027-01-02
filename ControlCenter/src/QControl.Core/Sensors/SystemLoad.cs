namespace QControl.Core.Sensors;

/// <summary>
/// 系统级 CPU / GPU 占用判定：后台据此识别整机是否处于持续高负载。
///
/// <para>
/// 阈值取「用户已经能感到卡」的区间：CPU 85% / GPU 90% 算高负载，
/// 回落到 CPU 70% / GPU 80% 以下才算平静（迟滞，避免在阈值边上反复切档）。
/// 读不到读数（null）按「不是高负载」处理 —— 不能因为传感器缺测就把自己钉在高负载档。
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
/// 高负载状态机（连续拍数 + 迟滞）：单拍尖峰不算，持续高负载才进入，持续回落才退出。
///
/// <para>
/// 用途：整机被别的程序（游戏、渲染、烤机）吃满时，后台**只暂缓看不见的周期维护**
/// （工作集修剪、GC 提交回收这类会阻塞或制造缺页的重活），让采样、历史与界面刷新
/// 仍按正常节拍运行 —— 读数不能因为满载变慢或停更。
/// </para>
/// <para>
/// 纯判定、不碰硬件与 UI，方便单测；状态由采样线程持有。
/// </para>
/// </summary>
public sealed class HighLoadPolicy
{
    /// <summary>连续这么多拍高占用才进入高负载档（插电 500 ms 一拍 ⇒ 约 1.5 秒）。</summary>
    public const int EnterTicks = 3;

    /// <summary>连续这么多拍回落到平静水位才退出（约 2 秒）。</summary>
    public const int ExitTicks = 4;

    private int _high;
    private int _calm;

    /// <summary>当前是否处于高负载档。</summary>
    public bool HighLoad { get; private set; }

    /// <summary>喂一拍读数。返回 true 表示状态发生了翻转（调用方据此决定是否暂缓维护）。</summary>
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
