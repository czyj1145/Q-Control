using System.Text.Json.Nodes;
using QControl.Core.Ec;

namespace QControl.App;

/// <summary>
/// AppState 分片：ACPI EC RAM 直读的**扩展读数**（散热器温度、GPU 侧第二温度、
/// 机内环境温度、风扇实际占空）。
///
/// 数据来源：DSDT <c>ERAM</c> 字段表里 AML 从不引用、但固件持续维护的活字段
/// （docs/PROTOCOL.md §十二，NL5 静置/负载/回落 19 份转储差分确认）。
/// 偏移**只认机型档案** <c>ec.ecram_read</c> —— 偏移由固件决定，别的模具不一样，
/// 没实测过的偏移一个字节都不读（不猜、也不借别的档案的表）。
///
/// 通道纪律：
/// <list type="number">
/// <item>**只读**：全程不写任何字节，走 PawnIO LpcACPIEC 的既有互斥（<c>Global\Access_EC</c>）；</item>
/// <item>**低频**：每 5 拍（约 10 s）读一批 —— 这些都是慢变量，而且直读与 GMWMI 的
///   2 s 轮询同抢 ACPI.sys 通道（整段连读实测约三成失败），频率压到最低、相邻偏移合并成段；</item>
/// <item>**让位**：原厂控制中心在跑、关机途中、采集/观察期一律不读 ——
///   与 debug/ecram 调试口同一套闸门（原厂在跑时直读同样是"抢同一条通道"）；</item>
/// <item>**不冒充实时**：读失败沿用上一次的值最多 30 秒（与 EcStaleFallback 的口径一致），
///   过期就整键缺席，界面按缺席隐藏 —— 宁慢不显示错。</item>
/// </list>
/// </summary>
public sealed partial class AppState
{
    /// <summary>上次成功读到的一批扩展读数（键 = 档案字段名）。空 = 还没读到过。</summary>
    private Dictionary<string, long> _ecramValues = new();

    /// <summary>上次成功整批读取的时刻（TickCount64 ms）；0 = 从未成功。</summary>
    private long _ecramAt;

    /// <summary>读不到时沿用上次值的上限（毫秒）。过期整键缺席，不给旧值冒充实时值。</summary>
    internal const long EcramMaxAgeMs = 30_000;

    /// <summary>
    /// 这一批要不要发直读：低频 + 全套让位闸门，一条不满足就整拍跳过
    /// （与 debug/ecram 的闸门口径一致：原厂在跑时直读 RAM 同样是抢通道）。
    /// </summary>
    private bool ShouldReadEcram => _device.Ec.EcramRead.Count > 0
        && !_shuttingDown
        && _ecBlock is null && !VendorEcAlive
        && !Observing && !Adopting
        && (_ecAvailable ?? false)
        && _tick % 5 == 3;

    /// <summary>
    /// 读一批扩展字段：相邻偏移合并成段（一次事务读整段），把对 ACPI.sys 通道的
    /// 占用压到最小。任何一段失败就整批放弃（沿用旧值）；读数越界的字段丢弃 ——
    /// 越界只可能是偏移不对（别的固件在偏移里放了别的东西）或读数无效，
    /// 档案只保证「作者实测过偏移存在」，不保证传感器永远给出合理值。
    /// </summary>
    private void ReadEcramExtensions()
    {
        if (!ShouldReadEcram) return;

        var offsets = _device.Ec.EcramRead.OrderBy(kv => kv.Value).ToList();
        var fresh = new Dictionary<string, long>();
        var i = 0;
        while (i < offsets.Count)
        {
            // 相邻（间隔 ≤1）的偏移并成一段
            var end = i;
            while (end + 1 < offsets.Count && offsets[end + 1].Value - offsets[end].Value <= 1) end++;
            var startOff = offsets[i].Value;
            var len = offsets[end].Value - startOff + 1;

            var read = QControl.Hal.PawnIo.EcRamPort.ReadDetailed(startOff, len);
            if (!read.Ok || read.Data is null) return;
            for (var j = i; j <= end; j++)
            {
                var (key, off) = offsets[j];
                var raw = (long)read.Data[off - startOff];
                if (EcramPlausible(key, raw)) fresh[key] = raw;
            }
            i = end + 1;
        }

        // 整批成功才替换：某一个字段失效就从这一批起缺席，不拿上一次的值顶着
        _ecramValues = fresh;
        _ecramAt = Environment.TickCount64;
    }

    /// <summary>把新鲜的扩展读数并进快照的 ec 段；没读到 / 超过 30 秒的键不出现。</summary>
    private void MergeEcram(JsonObject ec)
    {
        if (_ecramValues.Count == 0) return;
        if (Environment.TickCount64 - _ecramAt > EcramMaxAgeMs) return;
        foreach (var (key, value) in _ecramValues)
            ec[key] = value;
    }

    /// <summary>
    /// 读数合理性：键名驱动 —— 含 <c>_temp</c> 的按温度判（1–115 ℃，同 <see cref="EcSanity.Temp"/>），
    /// 含 <c>_duty</c> 的按占空判（0–100）。两者都不含的键名一律拒收：档案里出现不认识的
    /// 字段名宁可不显示，也不猜它是什么。
    /// </summary>
    internal static bool EcramPlausible(string key, long value)
    {
        if (key.Contains("_temp", StringComparison.Ordinal))
            return value is > 0 and <= (long)EcSanity.MaxTempC;
        return key.Contains("_duty", StringComparison.Ordinal) && value is >= 0 and <= 100;
    }
}
