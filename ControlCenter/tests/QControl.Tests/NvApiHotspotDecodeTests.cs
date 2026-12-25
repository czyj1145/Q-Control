using QControl.Hal.Nvml;

namespace QControl.Tests;

/// <summary>
/// NVAPI 私有热通道（0x65FE3AAD）解码回归。
/// 向量取自 LACT / MangoHud 开源实现与 RTX 3050 Laptop（GA107）、RTX 5070 Ti Laptop（GB203）真机只读探测。
/// </summary>
public sealed class NvApiHotspotDecodeTests
{
    [Fact]
    public void Hotspot_DecodesQ88FixedPoint()
    {
        var v = new int[32];
        v[1] = 0x31C8;                 // 12744 / 256 = 49.78125 ℃（GA107 与 BAR0 MMIO 49 ℃ 一致）
        Assert.Equal(49.8, NvApiHotspotDecode.Hotspot(v));
    }

    [Fact]
    public void Hotspot_UsesChannelFromDriverMetadata()
    {
        var v = new int[32];
        v[1] = 0x3820;                 // 56.125 ℃：非热点通道
        v[7] = 0x3F80;                 // 63.5 ℃：primary_channel_idx[hotspot] = 7
        Assert.Equal(63.5, NvApiHotspotDecode.Hotspot(v, 7));
        Assert.Equal(56.1, NvApiHotspotDecode.Hotspot(v));
    }

    [Fact]
    public void Hotspot_RejectsGatedSentinelAndOutOfRange()
    {
        var v = new int[32];
        v[1] = 0xFF00;                 // 255 ℃：无效哨兵
        Assert.Null(NvApiHotspotDecode.Hotspot(v));

        v[1] = 0;
        Assert.Null(NvApiHotspotDecode.Hotspot(v));

        v[1] = -256;
        Assert.Null(NvApiHotspotDecode.Hotspot(v));

        v[1] = 126 * 256;              // 126 ℃ > 125
        Assert.Null(NvApiHotspotDecode.Hotspot(v));

        v[1] = 0x3820;
        Assert.Null(NvApiHotspotDecode.Hotspot(v, -1));
        Assert.Null(NvApiHotspotDecode.Hotspot(v, 32));
    }

    [Fact]
    public void Hotspot_OnlyReadsSelectedChannel()
    {
        var v = new int[32];
        v[0] = 0x3820;                 // 核心温度等其它通道不参与
        v[2] = 0x3E00;                 // 显存温度不参与
        Assert.Null(NvApiHotspotDecode.Hotspot(v));

        v[1] = 0x3820;                 // 56.125 ℃
        Assert.Equal(56.1, NvApiHotspotDecode.Hotspot(v));
    }

    [Fact]
    public void Hotspot_RejectsBlackwellGatedArray()
    {
        // GB203 真机：temps[0]（旧数组 values[8]）为 0xFF00 门控标志，
        // primary_channel_idx[1] = 0，temps[1] 是核心温度、temps[2] 是显存结温，均不是热点。
        var v = new int[32];
        v[0] = 0xFF00;
        v[1] = 0x3820;                 // 56.125 ℃（核心）
        v[2] = 0x3E00;                 // 62 ℃（显存）
        Assert.Null(NvApiHotspotDecode.Hotspot(v));
        Assert.Null(NvApiHotspotDecode.Hotspot(v, 0));
    }

    [Fact]
    public void Hotspot_ShortOrNullArrayReturnsNull()
    {
        Assert.Null(NvApiHotspotDecode.Hotspot(null!));
        Assert.Null(NvApiHotspotDecode.Hotspot([]));
        Assert.Null(NvApiHotspotDecode.Hotspot(new int[1]));
    }
}
