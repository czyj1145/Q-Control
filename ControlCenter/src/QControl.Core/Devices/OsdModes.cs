namespace QControl.Core.Devices;

/// <summary>
/// 提示条（OSD）归属模式的取值。`ui.osd_mode` 就是这五个之一。
///
/// <para>
/// 定义在 Core 是因为它同时被 <c>QControl.App.Osd.OsdWindow</c>（画不画）与
/// <see cref="OsdVendorFallback"/>（原厂没了要不要降级）读 —— 两处各写一份字符串，
/// 迟早出现"一边改了另一边没改"。
/// </para>
/// </summary>
public static class OsdModes
{
    /// <summary>全交给原厂：我们一条都不画。</summary>
    public const string Vendor = "vendor";

    /// <summary>只补原厂没有的背光提示，其余归原厂。</summary>
    public const string VendorBacklight = "vendor_backlight";

    /// <summary>全归我们（原厂 OSD 服务会被停掉）。</summary>
    public const string Ours = "ours";

    /// <summary>两边都画（媒体键钩子也挂）。</summary>
    public const string Both = "both";

    /// <summary>
    /// 关闭：谁都不画。我们一条都不弹，原厂 OSD 服务也停掉 —— 与
    /// <see cref="Vendor"/>（原厂画、我们不画）和 <see cref="Ours"/>（我们画、原厂不画）
    /// 都不同。媒体键钩子不挂。
    /// </summary>
    public const string Off = "off";

    public static bool IsValid(string? mode)
        => mode is Vendor or VendorBacklight or Ours or Both or Off;
}
