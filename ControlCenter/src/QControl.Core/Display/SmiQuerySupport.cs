namespace QControl.Core.Display;

/// <summary>
/// 识别 `nvidia-smi --query-gpu=...` 的「字段不被这个驱动支持」回执。
///
/// <para>
/// 2026-11-29：总览页要显示 PCIe 当前链路，查询串里加了
/// `pcie.link.gen.current` / `pcie.link.width.current`。实测老驱动不认这两个字段时，
/// nvidia-smi **整条查询都会失败**，错误写在 stdout（退出码 2）：
/// <c>Field "pcie.link.gen.current" is not a valid field to query.</c>
/// 若不识别，调用方会把它当成「没有可用显卡」——那是错的：温度 / 功耗 / 频率都还读得到。
/// </para>
/// <para>
/// 这里只做字符串判定（纯逻辑放 Core，测试项目 net10.0 引不了 Hal），
/// 由 Hal 的 `GpuSensors` 据此退回不带 PCIe 的基础查询。
/// </para>
/// </summary>
public static class SmiQuerySupport
{
    /// <summary>true = 这次失败是「不认识查询字段」，不是「显卡不在」。</summary>
    public static bool IsUnsupportedField(string text)
        => text.Contains("is not a valid field to query", StringComparison.OrdinalIgnoreCase)
           || text.Contains("Unknown query field", StringComparison.OrdinalIgnoreCase);
}
