using System.Text.Json.Nodes;

namespace QControl.Core.Devices;

/// <summary>
/// 把 `0x0201` 回包的 `a0`（固件能力等级）翻成三项能力 —— **口径照抄原厂**。
///
/// <para>
/// 来源：反编译原厂 ControlCenter 3.0.0.12（2026-12-02），两处用法拼起来就是这三档：
/// <c>CheckBIOSVersion()</c> 里 <c>a0 &gt;= 260</c> 才认"能显示高刷/显示模式"，
/// <c>GetSupportStatus()</c> 里 <c>a0 &gt;= 262</c> 才算"新性能模式"、<c>a0 &gt;= 512</c> 才给
/// "用户自定义风扇"。原厂用这三个数**决定界面给不给**，不是判断硬件在不在。
/// </para>
///
/// <para>
/// ⚠️ **只当证据**：阈值语义只在本机验过（本机 <c>a0 = 0x0200 = 512</c>，三项全真，与
/// "这台确实支持自定义风扇"一致）。别的固件把 a0 用来表示什么没人保证，
/// 所以 Q-Control 不用它开关界面，只写进 `/api/device` 与采集包，
/// 让"未适配机型"下次自己把话说清楚。
/// </para>
/// </summary>
public readonly record struct FwIfaceCaps(bool DisplayPage, bool NewPowerMode, bool UserFan)
{
    /// <summary>原厂第一个门槛：显示 / 高刷页。</summary>
    public const uint DisplayPageLevel = 260;

    /// <summary>原厂第二个门槛：新性能模式（`0x0300` 那一套）。</summary>
    public const uint NewPowerModeLevel = 262;

    /// <summary>原厂第三个门槛：用户自定义风扇。</summary>
    public const uint UserFanLevel = 512;

    /// <summary>按固件报的等级算三项能力。等级是"至少达到"语义（原厂就是这么比的）。</summary>
    public static FwIfaceCaps From(uint iface) => new(
        iface >= DisplayPageLevel,
        iface >= NewPowerModeLevel,
        iface >= UserFanLevel);

    /// <summary>落进 JSON（键名与采集包 / `/api/device` 一致）。</summary>
    public JsonObject ToJson() => new()
    {
        ["display_page"] = DisplayPage,
        ["new_power_mode"] = NewPowerMode,
        ["user_fan"] = UserFan,
    };
}
