namespace QControl.Core.Display;

/// <summary>
/// 显卡型号的显示名：把 NVML 给的全名裁成型号，省出卡片头部的宽度。
///
/// <para>
/// 「NVIDIA GeForce RTX 5070 Ti Laptop GPU」→「RTX 5070 Ti Laptop」。
/// 只削三处**固定**的厂商 / 机型词：开头的 `NVIDIA `、紧跟的 `GeForce `、结尾的 ` GPU`。
/// 不做任何截断、不按位数砍、不猜厂商 —— 所以换成别的卡不会显示错：
/// </para>
/// <list type="bullet">
/// <item>台式卡本来就没有 ` GPU` 结尾：`NVIDIA GeForce RTX 4070` → `RTX 4070`</item>
/// <item>工作站卡：`NVIDIA RTX A4000 Laptop GPU` → `RTX A4000 Laptop`</item>
/// <item>老卡：`NVIDIA GeForce GTX 1660 Ti` → `GTX 1660 Ti`</item>
/// <item>非 NVIDIA 命名（`AMD Radeon RX 7900 XTX` 等）：**原样返回**</item>
/// </list>
/// <para>
/// ⚠️ ` GPU` 必须带前导空格才削：这样既不会把独立的「GPU」削成空串，
/// 也不会碰到 `GP104` 这类型号片段。削完为空 ⇒ 返回原名（宁可长，不肯空）。
/// </para>
/// <para>
/// 全名始终由调用方挂在悬停提示里，这里削掉的只是显示宽度。
/// </para>
/// </summary>
public static class GpuNaming
{
    /// <summary>把 NVML 的显卡全名裁成型号。空 / 全空白返回空串（不编名字）。</summary>
    public static string Short(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "";

        var s = name.Trim();

        if (s.StartsWith("NVIDIA ", StringComparison.OrdinalIgnoreCase)) s = s[7..].TrimStart();
        if (s.StartsWith("GeForce ", StringComparison.OrdinalIgnoreCase)) s = s[8..].TrimStart();
        if (s.EndsWith(" GPU", StringComparison.OrdinalIgnoreCase)) s = s[..^4].TrimEnd();

        return s.Length > 0 ? s : name;
    }
}
