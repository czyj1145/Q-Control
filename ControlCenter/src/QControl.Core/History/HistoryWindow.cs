using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Core.History;

/// <summary>总览和采样缓冲共用两档时长，旧配置的其它时长回到 150 秒。</summary>
public static class HistoryWindow
{
    public const string ConfigSection = "ui";
    public const string ConfigKey = "history_window_s";
    public const int ShortSec = 60;
    public const int DefaultSec = 150;
    // 插电时每秒两点。保留一倍余量，防止系统时钟回拨导致缓冲无限增长。
    public const int MaxPoints = DefaultSec * 4;

    public static bool IsSupported(double? seconds) => seconds is ShortSec or DefaultSec;

    public static int From(JsonNode? node) => JsonNumbers.Of(node) == ShortSec ? ShortSec : DefaultSec;
}
