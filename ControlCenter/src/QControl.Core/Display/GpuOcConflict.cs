using System.Collections.Generic;
using System.Linq;
using QControl.Core.Localization;

namespace QControl.Core.Display;

/// <summary>
/// 会与本控制中心抢同一套显卡时钟偏移的第三方超频工具（进程名，小写比较）。
///
/// 为什么需要单主人：本控制中心读/写 NVML 的 <c>nvmlDeviceGet/SetClockOffsets</c>，
/// 而微星小飞机等工具走 NVAPI 的 P-state / V-F 曲线与 clock boost。两套 API 不一定共享
/// 当前偏移读数，却可能落到驱动里同一套时钟状态 —— 一边写 0 / 新值，另一边的超频就可能被顶掉。
/// 与 EC 的「原厂控制中心在跑 ⇒ 全部通信停」同一口径：检测到这类工具在跑时，本控制中心
/// 不写显卡超频，并把原因如实告诉用户。只做提示与拦写，不关闭第三方进程。
/// </summary>
public static class GpuOcConflict
{
    public static readonly string[] KnownTools =
    [
        "msiafterburner.exe",                         // MSI Afterburner
        "precisionx1.exe", "precisionx_x64.exe",      // EVGA Precision X1 / X
        "gputweakii.exe", "gputweakiii.exe",          // ASUS GPU Tweak
        "xtremeengine.exe",                           // GIGABYTE XTREME Gaming Engine
    ];

    /// <summary>从运行中的进程名列表里挑出命中的第三方工具，返回真实大小写、去重后逗号拼接；无命中返回 null。</summary>
    public static string? Join(IEnumerable<string?>? runningNames)
    {
        if (runningNames is null) return null;
        var hits = runningNames
            .Where(n => !string.IsNullOrEmpty(n)
                        && KnownTools.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return hits.Length == 0 ? null : string.Join(", ", hits);
    }

    /// <summary>给界面 / 接口错误用的说明，与 CPU 外部调校工具同一措辞口径。</summary>
    public static string Message(string conflict)
        => Loc.T("检测到外部显卡超频工具正在运行（") + conflict
           + Loc.T("）：它可能同时改写显卡时钟偏移，已暂停写入；退出后自动恢复。");
}
