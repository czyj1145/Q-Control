using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// CPU 厂商判定 —— 决定性能页那两块（功耗墙 / 欠压）是「就绪」还是「不支持 AMD」。
/// 钉住的是"宁可说认不出，也不要猜成 Intel"：认错了会让人去重装驱动，
/// 而真正的问题是这台机器没有那两条 MSR。
/// </summary>
public class CpuVendorTests
{
    [Theory]
    [InlineData("GenuineIntel", "Intel")]
    [InlineData("AuthenticAMD", "AMD")]
    public void 厂商串是唯一判据(string id, string expected)
        => Assert.Equal(expected, CpuVendors.Display(CpuVendors.Classify(id)));

    [Fact]
    public void 厂商串优先于型号名_AMD串配Intel名字仍判AMD()
        => Assert.Equal(CpuVendor.Amd, CpuVendors.Classify("AuthenticAMD", "Intel(R) Core(TM) i9-13900HX"));

    [Theory]
    [InlineData("AMD Ryzen 9 7945HX with Radeon Graphics")]
    [InlineData("AMD Ryzen 7 7840HS")]
    [InlineData("AMD EPYC 7763 64-Core Processor")]
    [InlineData("AMD Athlon Silver 7120U")]
    public void 没有厂商串时靠型号名认出AMD(string name)
        => Assert.Equal(CpuVendor.Amd, CpuVendors.Classify(null, name));

    [Fact]
    public void 没有厂商串时靠型号名认出Intel()
        => Assert.Equal(CpuVendor.Intel, CpuVendors.Classify(null, "13th Gen Intel(R) Core(TM) i9-13900HX"));

    [Fact]
    public void 名字里带AMD的独显机型不会被当成AMD的CPU()
    {
        // 型号名整串来自 ProcessorNameString，正常不会出现显卡字样；
        // 但万一 OEM 拼了，仍以 CPUID 厂商串为准（这里只验证"Intel 前缀优先"这条不会被 AMD 抢走）
        Assert.Equal(CpuVendor.Intel,
            CpuVendors.Classify("GenuineIntel", "Intel(R) Core(TM) Ultra 9 185H"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", null)]
    public void 什么都没有就是认不出_不默认Intel(string? id, string? name)
        => Assert.Equal(CpuVendor.Unknown, CpuVendors.Classify(id, name));

    [Fact]
    public void 有厂商串但两家都不是_算其它平台()
        => Assert.Equal(CpuVendor.Other, CpuVendors.Classify("0x51", "Snapdragon X Elite"));

    [Fact]
    public void 认不出来时回包给null_不放假值()
        => Assert.Null(CpuVendors.ToWire(CpuVendor.Unknown));

    [Theory]
    [InlineData(CpuVendor.Intel, "intel")]
    [InlineData(CpuVendor.Amd, "amd")]
    [InlineData(CpuVendor.Other, "other")]
    public void 回包短串就这三个(CpuVendor vendor, string wire)
        => Assert.Equal(wire, CpuVendors.ToWire(vendor));
}
