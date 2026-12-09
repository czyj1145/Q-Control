namespace QControl.Core.Devices;

/// <summary>
/// 原厂 OSD 没了的时候，提示条该不该自动改由我们画 —— 纯判定，不碰服务、不碰配置，可单测。
///
/// <para>
/// 原厂的提示条是 `hkosdservice` 服务拉起的 `HkeyOSDSvis.exe`。原厂被卸载（或只卸载一半：
/// 入口还在、exe 没了）时，这个服务**不存在或永远起不来** —— 而 `vendor` /
/// `vendor_backlight` 两种模式的意思是"交给原厂画"，于是用户看到的是"按 Fn 没反应"。
/// 默认模式恰好就是 `vendor_backlight`，所以这不是边角情况。
/// </para>
///
/// <para>
/// ⚠️ 只在"对象不存在"（<see cref="VendorPresence.Absent"/> / <see cref="VendorPresence.Stale"/>）
/// 时降级。服务**存在但起不来**（权限不足、被策略禁、临时故障）不算 —— 那可能是能修好的，
/// 擅自把用户选的"交给原厂"改成"我们画"等于替他做决定，而且下次修好了也不会自己改回去。
/// </para>
/// </summary>
public static class OsdVendorFallback
{
    /// <summary>
    /// 这一轮要不要把模式落到 <see cref="OsdModes.Ours"/>。
    /// </summary>
    /// <param name="mode">配置里的 `ui.osd_mode`（已解析过默认值）。</param>
    /// <param name="presence">原厂在这台机器上的存在形态。</param>
    public static bool ShouldFallback(string? mode, VendorPresence presence)
        => mode is OsdModes.Vendor or OsdModes.VendorBacklight
           && presence is VendorPresence.Absent or VendorPresence.Stale;

    /// <summary>
    /// 降级时给用户看的那句话。要同时说清"发生了什么"和"现在由谁画"，
    /// 否则用户会以为自己选的模式丢了。
    /// </summary>
    public static string Note(VendorPresence presence) => presence == VendorPresence.Stale
        ? "原厂控制中心只剩残留入口（程序文件已不在），它的提示条起不来了 —— "
          + "提示条已改为由控制中心提供。"
        : "这台机器没有原厂控制中心，它的提示条本来就不存在 —— 提示条已改为由控制中心提供。";
}
