namespace QControl.Core.Updates;

/// <summary>同一个安装包的一处下载地址。名字只给用户看，地址才是真正请求的 URL。</summary>
/// <param name="Name">通道名（GitHub / Gitee / 本地测试源）。</param>
/// <param name="Url">https 下载地址。</param>
/// <param name="Priority">测速结果相近时的优先级：值小的排前面（发布源优先）。</param>
public sealed record DownloadChannel(string Name, string Url, int Priority);

/// <summary>一次测速的结果。只统计真正读到的字节，连接失败的不进这里。</summary>
/// <param name="Channel">被测的通道。</param>
/// <param name="Bytes">实际读到的字节数。</param>
/// <param name="ElapsedSeconds">从发请求到读完这些字节的耗时（含连接与首字节）。</param>
public readonly record struct ChannelProbe(DownloadChannel Channel, long Bytes, double ElapsedSeconds)
{
    /// <summary>太短/太快的样本不可信（DNS 与 TLS 握手会把它放大成假速度）。</summary>
    private const long MinBytes = 16 * 1024;

    public double BytesPerSecond
        => Bytes > 0 && ElapsedSeconds > 0 ? Bytes / ElapsedSeconds : 0;

    public bool IsUsable => Bytes >= MinBytes && BytesPerSecond > 0;
}

/// <summary>
/// 把并发测速结果排成下载顺序：**按实测速度降序**，速度接近时按发布源优先级。
///
/// 纯函数，放 Core 是为了让"选错通道"能被单测覆盖 —— 界面项目进不了测试工程。
/// 失败的通道由调用方直接不传进来；这里再挡一次无效样本，免得 0 秒除出无穷大。
/// </summary>
public static class DownloadChannelPicker
{
    /// <summary>
    /// 速度差在 20% 以内算相近，按 Priority 排（GitHub 优先）：只有 Gitee 明显更快，
    /// 或 GitHub 测速失败 / 建连超时时，才把 Gitee 换到前面。
    /// </summary>
    private const double TieRatio = 0.20;

    public static IReadOnlyList<DownloadChannel> Rank(IEnumerable<ChannelProbe> probes)
    {
        var usable = probes.Where(p => p.IsUsable)
                           .OrderByDescending(p => p.BytesPerSecond)
                           .ThenBy(p => p.Channel.Priority)
                           .ToList();
        if (usable.Count == 0) return [];

        var best = usable[0].BytesPerSecond;
        var close = usable.Where(p => p.BytesPerSecond >= best * (1 - TieRatio))
                          .OrderBy(p => p.Channel.Priority)
                          .ToList();
        if (close.Count == usable.Count) return close.Select(p => p.Channel).ToList();

        // 有明确赢家时仍保留其余通道作为回退：下载中途断了能自动换一条，不用用户重试。
        close.AddRange(usable.Where(p => p.BytesPerSecond < best * (1 - TieRatio)));
        return close.Select(p => p.Channel).ToList();
    }
}
