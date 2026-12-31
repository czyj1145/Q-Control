namespace QControl.Core.Power;

/// <summary>
/// 已收录的 AMD SMU PM 表协议：一条协议固定 code name、PM 表版本、读取字数与解码器。
///
/// 2026-12-18 起 <c>AmdDragonRangePower</c> 不再写死 28 / 0x540108，而是按机型档案
/// <c>power.amd_ppt.protocol</c> 查这张表。新增 AMD 平台时在这里加一条协议和解码器，
/// 再在档案里引用；**不要**在没有真机样本时凭型号猜 PM 表布局。
/// </summary>
public sealed record AmdSmuPmProfile(
    string Protocol, long CodeName, ulong PmTableVersion, int WordCount,
    Func<ulong[], DragonRangePpt> DecodeLimits,
    Func<ulong[], DragonRangePowerValues> DecodeMeasured)
{
    /// <summary>PM 表总字节数（0 = 未知，按保守长度读取）。</summary>
    public int TableBytes { get; init; }

    /// <summary>当前唯一实机标定过的协议：COLORFIRE R16 Pro DP118 / Ryzen 7 8745HX。</summary>
    public static readonly AmdSmuPmProfile Dp118Ec = new(
        AmdPowerDeviceProfile.Dp118EcProtocol,
        28,
        DragonRangePpt.Version,
        3,
        words => DragonRangePpt.Decode(DragonRangePpt.Version, words),
        words => DragonRangePowerValues.Decode(DragonRangePpt.Version, words))
    {
        TableBytes = 0x6BC,
    };

    /// <summary>
    /// COLORFIRE R16 Pro DP113 / Ryzen 9 9850HX：采集（adopt-R16-Pro-20261231-181126）
    /// 读到 code 17 / PM 表 0x00621202，zen4 探测布局且 t[2]=108 与 fPPT 对上，
    /// 沿用 Dragon Range 前三个 QWORD（STAPM / Fast / Slow）解码；表长未知按保守长度读。
    /// 仍须该机实机复核限值与写入。
    /// </summary>
    public static readonly AmdSmuPmProfile Dp113Ec = new(
        AmdPowerDeviceProfile.Dp113EcProtocol,
        17,
        0x00621202,
        3,
        words => DragonRangePpt.DecodeWords(words),
        words => DragonRangePowerValues.DecodeWords(words))
    {
        TableBytes = 0,
    };

    public static readonly IReadOnlyList<AmdSmuPmProfile> All = [Dp118Ec, Dp113Ec];

    public static AmdSmuPmProfile? ForProtocol(string? protocol)
        => string.IsNullOrWhiteSpace(protocol)
            ? null
            : All.FirstOrDefault(p => string.Equals(p.Protocol, protocol.Trim(), StringComparison.OrdinalIgnoreCase));

    public static AmdSmuPmProfile? ForCodeName(long? codeName)
        => codeName is { } c ? All.FirstOrDefault(p => p.CodeName == c) : null;
}
