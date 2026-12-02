using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace QControl.Core.Safety;

/// <summary>一条**已落库**的告警（带墙钟时间与"已读"标记，与判定器里的临时态分开）。</summary>
public sealed record GuardRecord(
    DateTimeOffset At,
    string Code,
    GuardSeverity Severity,
    string Title,
    string Detail,
    bool Acked)
{
    public JsonObject ToJson() => new()
    {
        // 本地时间（与日志/采集包同一口径，复盘时直接对时间轴）
        ["at"] = At.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        ["code"] = Code,
        ["severity"] = GuardSeverityText.Key(Severity),
        ["title"] = Title,
        ["detail"] = Detail,
        ["acked"] = Acked,
    };
}

/// <summary>
/// 告警的**内存记录**（最近 <see cref="Capacity"/> 条）+ 已读标记 + 统计。
///
/// <para>
/// 为什么只存内存：告警的意义是"这次会话发生了什么"，跨重启的历史在**主日志**里
/// （每条告警同时会打一行 `[guard] …`，由日志系统按天落盘）。在内存里再存一份
/// 持久化副本，只会在两处对不上时增加排查成本。
/// </para>
/// <para>
/// 容量 64 条：够覆盖"开机 → 跑一局游戏 → 关掉"这一整段里的所有异常，也不至于
/// 让 `/api/guard` 的响应变成一大坨。
/// </para>
/// </summary>
public sealed class GuardLog
{
    public const int Capacity = 64;

    private readonly Queue<GuardRecord> _items = new();
    private readonly object _lock = new();
    private long _total;
    private long _dropped;

    /// <summary>记一条（只由 App 层在 <see cref="GuardSnapshot.Raised"/> 非空时调）。</summary>
    public void Add(in GuardAlert alert, DateTimeOffset at)
    {
        lock (_lock)
        {
            _total++;
            _items.Enqueue(new GuardRecord(at, alert.Code, alert.Severity,
                alert.Title, alert.Detail, Acked: false));
            while (_items.Count > Capacity)
            {
                _items.Dequeue();
                _dropped++;
            }
        }
    }

    /// <summary>按时间先后（最旧在前）的快照。</summary>
    public IReadOnlyList<GuardRecord> Snapshot()
    {
        lock (_lock) return _items.ToArray();
    }

    /// <summary>未读条数（界面上挂红点用）。</summary>
    public int Unacked
    {
        get { lock (_lock) return _items.Count(i => !i.Acked); }
    }

    /// <summary>本进程累计记过多少条（含被挤出队列的）。</summary>
    public long Total
    {
        get { lock (_lock) return _total; }
    }

    /// <summary>
    /// 标记已读。<paramref name="code"/> 为 null / 空 = 全部已读。
    /// 返回这次真正被标记的条数（0 = 本来就没有未读，界面据此别弹"已处理"）。
    /// </summary>
    public int Acknowledge(string? code)
    {
        lock (_lock)
        {
            var n = 0;
            var arr = _items.ToArray();
            _items.Clear();
            foreach (var i in arr)
            {
                var acked = i.Acked
                            || string.IsNullOrWhiteSpace(code)
                            || string.Equals(i.Code, code, StringComparison.Ordinal);
                if (!i.Acked && acked) n++;
                _items.Enqueue(i with { Acked = acked });
            }
            return n;
        }
    }

    public void Clear()
    {
        lock (_lock)
        {
            _items.Clear();
            _total = 0;
            _dropped = 0;
        }
    }

    public JsonObject ToJson()
    {
        var items = Snapshot();
        return new JsonObject
        {
            ["kept"] = items.Count,
            ["total"] = Total,
            ["unacked"] = items.Count(i => !i.Acked),
            ["dropped"] = Dropped,
            // 新的在前：界面/人看的是"刚刚发生了什么"
            ["items"] = new JsonArray(items.Reverse().Select(i => (JsonNode?)i.ToJson()).ToArray()),
        };
    }

    public long Dropped
    {
        get { lock (_lock) return _dropped; }
    }

    /// <summary>报告/日志里的一段（纯文本，空的时候也要明说"没有告警"）。</summary>
    public string ToText()
    {
        var items = Snapshot();
        if (items.Count == 0) return "  没有告警记录。\n";

        var sb = new StringBuilder();
        foreach (var i in items.Reverse())
            sb.Append("  ").Append(i.At.ToString("HH:mm:ss", CultureInfo.InvariantCulture))
              .Append("  ").Append(GuardSeverityText.Chinese(i.Severity))
              .Append("  ").Append(i.Title).Append("  ").Append(i.Detail)
              .Append(i.Acked ? "（已读）" : "").AppendLine();
        return sb.ToString();
    }
}
