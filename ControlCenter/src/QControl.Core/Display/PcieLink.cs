using System.Globalization;

namespace QControl.Core.Display;

/// <summary>
/// PCIe 链路 → 界面文案：「Gen5 ×16 · 63.0 GB/s」。
///
/// <para>
/// 只说**当前协商值**（NVML 的 `nvmlDeviceGetCurrPcieLinkGeneration` / `…Width`），
/// 不说上限 —— 上限是静态的，在 `/api/gpu/info` 里。两者经常不一样：笔记本省电时
/// 链路会掉到 Gen1 ×16，一跑起来再爬回 Gen5，这一行要看的正是这件事。
/// </para>
/// <para>
/// 带宽是**理论单向有效值** = 每 lane 速率 × 宽度，不是实测吞吐。
/// Gen1/2 编码 8b/10b（实得 ×0.8），Gen3 起 128b/130b（×128/130），
/// Gen6 换 PAM4 后是 242/256：
/// Gen1 250 / Gen2 500 / Gen3 984.6 / Gen4 1968.5 / Gen5 3938.5 / Gen6 7578.1 MB/s per lane。
/// </para>
/// <para>
/// ⚠️ 认不出的一律给 null（代数 0 或 &gt;6、宽度 0、非整数）⇒ 调用方整行隐藏。
///    不拿「Gen0 ×0」或「--」占位 —— 与本项目「拿不到就不摆」的一贯规矩一致。
/// </para>
/// </summary>
public static class PcieLink
{
    /// <summary>每 lane 单向有效带宽（MB/s）。未收录的代数返回 0。</summary>
    private static double PerLaneMb(int gen) => gen switch
    {
        1 => 250.0,
        2 => 500.0,
        3 => 8000.0 * 128 / 130 / 8,
        4 => 16000.0 * 128 / 130 / 8,
        5 => 32000.0 * 128 / 130 / 8,
        6 => 64000.0 * 242 / 256 / 8,
        _ => 0.0,
    };

    /// <summary>
    /// 链路描述，例：`Gen5 ×16 · 63.0 GB/s`。任一项认不出 ⇒ null。
    /// </summary>
    public static string? Describe(double? gen, double? width)
    {
        if (gen is not double g || width is not double w) return null;

        var gi = (int)Math.Round(g);
        var wi = (int)Math.Round(w);

        // 代数/宽度都是整数量；差超过 0.01 说明拿到的不是我们以为的东西（半个 lane 不存在）
        if (Math.Abs(g - gi) > 0.01 || Math.Abs(w - wi) > 0.01) return null;
        if (gi is < 1 or > 6 || wi < 1) return null;

        var gbs = PerLaneMb(gi) * wi / 1000.0;

        // 统一一位小数：本机 Gen5 ×16 = 63.0，Gen4 ×16 = 31.5 —— 取整会把 31.5 写成 31，
        // 而"带宽"这种标称值差半个 GB/s 会被懂行的人当成算错。
        var bw = gbs.ToString("F1", CultureInfo.InvariantCulture);

        return $"Gen{gi} ×{wi} · {bw} GB/s";
    }
}
