using System.Text.RegularExpressions;

namespace QControl.Core.Devices;

/// <summary>
/// 从显卡的 PCI 硬件 ID 里读出**整机模具厂**（ODM），供硬件页展示与关于页提示用。
///
/// 依据：Windows 设备管理器 / WMI 的 <c>PNPDeviceID</c> 形如
/// <c>PCI\VEN_10DE&amp;DEV_28A0&amp;SUBSYS_28A11558&amp;REV_A1</c>。
/// <c>SUBSYS</c> 的**后四位**是子系统厂商（subvendor）ID，前四位是子系统设备 ID —— 字节序按
/// Windows 的显示顺序（低半字在前）。AMD 官方 GPU-55 与 pci.ids 均按此解释：
/// <c>SUBSYS_E3661DA2</c> 的 1DA2 是蓝宝石（Sapphire）。
///
/// 笔记本的独显 SUBSYS 厂商通常就是整机 ODM：广达板卡为 <c>152D</c>（QUANTA Computer），
/// 蓝天为 <c>1558</c>（CLEVO / KAPOK）。图吧工具箱显卡栏括号里的「广达 / 蓝天」即出自这里。
///
/// ⚠️ 只列**已核实**的子厂商号。没收录的一律返回 <see cref="Unknown"/>，不按型号猜 ——
///    "宁可不显示，也不显示错的"。
/// ⚠️ 这里只做**展示与提示**，不参与任何适配判定：能不能读写 EC 只认 <c>RW_GMWMI</c> 接口与
///    机型档案，显卡 ODM 只是"这是谁的模具"的旁证，不能反过来授予写入权限。
/// </summary>
public static partial class GpuOdm
{
    /// <summary>未收录 / 读不到时显示的文字。</summary>
    public const string Unknown = "未识别";

    /// <summary>广达的子系统厂商号（QUANTA Computer Inc，pci.ids 152d）。</summary>
    public const string QuantaSubVendor = "152D";

    /// <summary>蓝天的子系统厂商号（CLEVO / KAPOK Computer，pci.ids 1558）。</summary>
    public const string ClevoSubVendor = "1558";

    /// <summary>仁宝的子系统厂商号（COMPAL Electronics，pci.ids 14c0）。</summary>
    public const string CompalSubVendor = "14C0";

    /// <summary>纬创的子系统厂商号（Wistron Corp，pci.ids 17c0）。</summary>
    public const string WistronSubVendor = "17C0";

    /// <summary>和硕的子系统厂商号（Pegatron，pci.ids 1b0a）。</summary>
    public const string PegatronSubVendor = "1B0A";

    /// <summary>英业达的子系统厂商号（Inventec，pci.ids 1170）。</summary>
    public const string InventecSubVendor = "1170";

    [GeneratedRegex(@"SUBSYS_([0-9A-F]{8})", RegexOptions.IgnoreCase)]
    private static partial Regex SubsysRegex();

    /// <summary>
    /// 从 PNPDeviceID 里解析模具厂名。找不到 SUBSYS / 厂商号未收录 ⇒ <see cref="Unknown"/>。
    /// </summary>
    public static string NameOf(string? pnpDeviceId)
    {
        if (string.IsNullOrEmpty(pnpDeviceId)) return Unknown;
        var m = SubsysRegex().Match(pnpDeviceId);
        if (!m.Success) return Unknown;
        var subsys = m.Groups[1].Value.ToUpperInvariant();
        if (subsys.Length != 8) return Unknown;
        // 后四位 = 子系统厂商 ID（Windows 显示顺序：低半字在前）
        var subVendor = subsys.Substring(4, 4);
        return NameOfSubVendor(subVendor);
    }

    /// <summary>已知子系统厂商号 → 模具厂名；未收录给 <see cref="Unknown"/>。</summary>
    public static string NameOfSubVendor(string? subVendor)
    {
        var id = (subVendor ?? "").Trim().ToUpperInvariant();
        return id switch
        {
            QuantaSubVendor => "广达",
            ClevoSubVendor => "蓝天",
            CompalSubVendor => "仁宝",
            WistronSubVendor => "纬创",
            PegatronSubVendor => "和硕",
            InventecSubVendor => "英业达",
            _ => Unknown,
        };
    }

    /// <summary>这台是不是广达模具（只按已知子厂商号判；未收录一律 false）。</summary>
    public static bool IsQuanta(string? pnpDeviceId)
        => NameOf(pnpDeviceId) == "广达";
}
