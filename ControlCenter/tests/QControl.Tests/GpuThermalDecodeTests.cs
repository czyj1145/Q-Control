using QControl.Hal.PawnIo;

namespace QControl.Tests;

/// <summary>
/// 官方 PawnIO Nvidia.bin 热区 / 显存输出的解码回归。
/// 向量取自 2026-12-24 RTX 5070 Ti Laptop（GB203）真机只读探测。
/// </summary>
public sealed class GpuThermalDecodeTests
{
    [Fact]
    public void Hotspot_DecodesRealChannel0Vector()
    {
        // raw=0x40003F38：bit30 有效，(0x3F38)/256 = 63.21875 ℃
        Assert.Equal(63.2, GpuThermalDecode.Hotspot([0x40003F38UL, 0x40003970UL, 0, 0, 0, 0]));
    }

    [Fact]
    public void Hotspot_RejectsInvalidOrOutOfRange()
    {
        Assert.Null(GpuThermalDecode.Hotspot([]));
        Assert.Null(GpuThermalDecode.Hotspot([0x00003F38UL]));           // bit30 没置
        Assert.Null(GpuThermalDecode.Hotspot([0x40000000UL]));           // 0 ℃
        Assert.Null(GpuThermalDecode.Hotspot([0x40007F00UL]));           // 127 ℃ > 125
        Assert.Null(GpuThermalDecode.Hotspot([0x4000FFFFUL]));           // 255.99 ℃
    }

    [Fact]
    public void MemTemp_TakesHighestValidAndSkipsSentinel()
    {
        var o = new ulong[50];
        o[0] = 0x3E8F0883UL;   // topology
        o[1] = 48;             // sensor count
        ulong[] real = [64, 66, 66, 64, 66, 66];
        for (var i = 0; i < real.Length; i++) o[2 + i] = real[i];
        for (var i = 2 + real.Length; i < o.Length; i++)
            o[i] = 0xFFFFFFFF80000000UL;   // INT32_MIN 哨兵（64 位符号扩展）

        Assert.Equal(66.0, GpuThermalDecode.MemTemp(o));
    }

    [Fact]
    public void MemTemp_AllSentinelOrEmptyReturnsNull()
    {
        var o = new ulong[50];
        for (var i = 2; i < o.Length; i++) o[i] = 0xFFFFFFFF80000000UL;
        Assert.Null(GpuThermalDecode.MemTemp(o));
        Assert.Null(GpuThermalDecode.MemTemp([1, 48]));
        Assert.Null(GpuThermalDecode.MemTemp([]));
    }

    [Fact]
    public void MemTemp_SkipsZeroAndImplausible()
    {
        var o = new ulong[6];
        o[0] = 0x3E8F0883UL;
        o[1] = 48;
        o[2] = 0;              // 无效 0
        o[3] = 126;            // 超量程
        o[4] = 0xFFFFFFFF80000000UL;
        o[5] = 71;             // 唯一有效值
        Assert.Equal(71.0, GpuThermalDecode.MemTemp(o));
    }
}
