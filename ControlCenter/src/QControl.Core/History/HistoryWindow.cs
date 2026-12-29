using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Core.History;

/// <summary>
/// 历史曲线时间窗（`presets.ui.history_window_s`，秒）的取值规则。
///
/// 这里集中放三件事，界面滑块、后端裁剪、`/api/model/preset` 校验共用同一份，
/// 免得三处各写一个上下限：
///   · 默认 <see cref="DefaultSec"/> = 150 秒（与早先写死的窗口一致）；
///   · 合法范围 <see cref="MinSec"/> ~ <see cref="MaxSec"/>，按 <see cref="StepSec"/> 取整
///     （手动把 model.json 改成 200 也会归到最近的 30 秒刻度，滑块不会与真值错位）；
///   · 缓冲点数安全阀 <see cref="MaxPoints"/>：采样最密 0.5 秒一拍（插电），
///     W 秒窗口约 2W 个点，安全阀留 4W（至少 600）防墙钟回拨时无限堆积。
/// </summary>
public static class HistoryWindow
{
    /// <summary>配置节与键名（`presets.ui.history_window_s`）。</summary>
    public const string ConfigSection = "ui";
    public const string ConfigKey = "history_window_s";

    /// <summary>默认时间窗（秒）。</summary>
    public const int ShortSec = 60;
    public const int DefaultSec = 150;

    /// <summary>可调范围与刻度（秒）。</summary>
    public const int MinSec = 30;
    public const int MaxSec = 1200;
    public const int StepSec = 30;

    /// <summary>
    /// 把任意读数归一到合法刻度：非数字 / 非有限值回默认值，越界钳到边界，按 <see cref="StepSec"/> 四舍五入。
    /// </summary>
    public static int Normalize(double? raw)
    {
        if (raw is not { } v || !double.IsFinite(v)) return DefaultSec;
        var snapped = Math.Round(v / StepSec, MidpointRounding.AwayFromZero) * StepSec;
        return (int)Math.Clamp(snapped, MinSec, MaxSec);
    }

    /// <summary>从配置节点读时间窗（读不到 / 类型不对回默认值）。</summary>
    public static int From(JsonNode? node) => Normalize(JsonNumbers.Of(node));

    /// <summary>
    /// 该时间窗对应的历史缓冲点数安全阀。
    /// 采样最密 0.5 秒一拍 ⇒ W 秒约 2W 点，留一倍余量 = 4W；下限 600 与历史行为一致。
    /// </summary>
    public static int MaxPoints(int windowSec) => Math.Max(600, Normalize(windowSec) * 4);
}
