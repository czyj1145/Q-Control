namespace QControl.Core.Devices;

/// <summary>本机模具厂的判定结论。</summary>
public enum OdmVerdict
{
    /// <summary>没有证据，不下结论（界面不提示）。</summary>
    Unknown,
    /// <summary>确认是广达模具。</summary>
    Quanta,
    /// <summary>确认不是广达模具（同方 / 比亚迪 / 蓝天 / 仁宝 …）。</summary>
    NonQuanta,
}

/// <summary>综合模具厂信息：<see cref="Name"/> 用于展示，<see cref="Verdict"/> 用于判定。</summary>
public sealed record MachineOdmInfo(string? Name, OdmVerdict Verdict)
{
    public bool IsNonQuanta => Verdict == OdmVerdict.NonQuanta;
}

/// <summary>
/// 综合两条证据判定本机模具厂，**只做展示与提示，不参与适配判定**。
///
/// 两条证据：
/// <list type="number">
/// <item>SMBIOS 整机厂 —— <c>system_vendor</c> / <c>board_vendor</c> 里若直接写着 TongFang / BYD /
///        Quanta / Clevo 等 ODM 名，就是整机模具厂。图吧、鲁大师主板栏显示的「同方 / 比亚迪」出自这里
///        （同方机 SMBIOS 直接写 TongFang，见 Linux 硬件库 TongFang GX4MRXL 的 dmidecode）。</item>
/// <item>显卡 ODM —— 独显 SUBSYS 后四位（<see cref="GpuOdm"/>）。广达机 SMBIOS 是贴牌名（COLORFUL），
///       靠这里的 152D 判广达；同方机显卡 ODM 常是蓝天的 1558（整机厂用蓝天公模板卡）。</item>
/// </list>
///
/// 优先级：**SMBIOS 整机厂优先**。整机模具由整机厂决定，不是显卡板卡厂 —— 一台同方机用广达板卡，
/// 整机仍是同方模具；反之广达机贴牌名不含 Quanta，靠显卡 ODM 兜底才认得出广达。
///
/// ⚠️ 只认明确的 ODM 名，贴牌品牌名（COLORFUL / Hasee / COLORFIRE）不算证据。
/// ⚠️ 没有任何证据就给 <see cref="OdmVerdict.Unknown"/>，界面不提示 —— 宁可不显示，也不显示错的。
/// ⚠️ 不授予写入权限：能不能读写 EC 只认 RW_GMWMI 接口与机型档案。
/// </summary>
public static class MachineOdm
{
    /// <summary>
    /// 综合判定。参数都是原始字段（可为 null）：SMBIOS 两个厂商串 + 已解析的显卡 ODM 名
    /// （<see cref="GpuOdm.NameOf"/> 的结果，"广达" / "蓝天" / <see cref="GpuOdm.Unknown"/>）。
    /// </summary>
    public static MachineOdmInfo Resolve(string? systemVendor, string? boardVendor, string? gpuOdmName)
    {
        var smbios = FromSmbios(systemVendor, boardVendor);
        string? name;
        if (smbios is not null)
        {
            // SMBIOS 整机厂优先
            name = smbios;
        }
        else if (!string.IsNullOrEmpty(gpuOdmName) && gpuOdmName != GpuOdm.Unknown)
        {
            name = gpuOdmName;
        }
        else
        {
            return new MachineOdmInfo(null, OdmVerdict.Unknown);
        }

        var verdict = name == "广达" ? OdmVerdict.Quanta : OdmVerdict.NonQuanta;
        return new MachineOdmInfo(name, verdict);
    }

    /// <summary>
    /// 从 SMBIOS 的 system_vendor / board_vendor 里认整机厂。命中返回中文厂名，否则 null。
    /// 只认明确的 ODM 名；贴牌品牌名不算。
    /// </summary>
    public static string? FromSmbios(string? systemVendor, string? boardVendor)
    {
        var text = (systemVendor ?? "") + " " + (boardVendor ?? "");
        if (text.Length == 0) return null;

        // 顺序：长名在前，避免 "byd" 之类短串误命中（虽然 vendor 字段里概率极低）。
        foreach (var (needle, label) in Known)
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return label;
        return null;
    }

    /// <summary>已知 ODM 的 SMBIOS 名片段 → 中文厂名。</summary>
    private static readonly (string Needle, string Label)[] Known =
    [
        ("tongfang", "清华同方"),
        ("同方", "清华同方"),
        ("byd", "比亚迪"),
        ("比亚迪", "比亚迪"),
        ("quanta", "广达"),
        ("广达", "广达"),
        ("clevo", "蓝天"),
        ("kapok", "蓝天"),
        ("蓝天", "蓝天"),
        ("compal", "仁宝"),
        ("仁宝", "仁宝"),
        ("wistron", "纬创"),
        ("纬创", "纬创"),
        ("pegatron", "和硕"),
        ("和硕", "和硕"),
        ("inventec", "英业达"),
        ("英业达", "英业达"),
    ];
}
