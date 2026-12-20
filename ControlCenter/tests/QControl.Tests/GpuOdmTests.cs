using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 显卡 ODM 解析：SUBSYS 的**后四位**是子系统厂商，图吧工具箱显卡栏的
/// 「广达 / 蓝天」就出自这里。字节序按 Windows 显示顺序（低半字在前），
/// 广达 152D、蓝天 1558。只认已核实的号，其余不猜。
/// </summary>
public class GpuOdmTests
{
    [Fact]
    public void 广达显卡识别为广达()
    {
        // 作者本机 G16 Pro（广达 NL5）实测值
        var pnp = @"PCI\VEN_10DE&DEV_2F18&SUBSYS_1573152D&REV_A1";
        Assert.Equal("广达", GpuOdm.NameOf(pnp));
        Assert.True(GpuOdm.IsQuanta(pnp));
    }

    [Fact]
    public void 蓝天显卡识别为蓝天()
    {
        // issue #14 COLORFIRE MEOW R16 24H 实测值
        var pnp = @"PCI\VEN_10DE&DEV_28A0&SUBSYS_28A11558&REV_A1";
        Assert.Equal("蓝天", GpuOdm.NameOf(pnp));
        Assert.False(GpuOdm.IsQuanta(pnp));
    }

    [Fact]
    public void 前四位不是厂商号_不能拿它判广达()
    {
        // SUBSYS 前四位是子设备号，恰巧是 152D 也不能当广达
        var pnp = @"PCI\VEN_10DE&DEV_28A0&SUBSYS_152D1558&REV_A1";
        Assert.Equal("蓝天", GpuOdm.NameOf(pnp));
    }

    [Fact]
    public void 未收录厂商给未识别()
    {
        var pnp = @"PCI\VEN_10DE&DEV_28A0&SUBSYS_28A110DE&REV_A1"; // 10DE = NVIDIA，非整机 ODM
        Assert.Equal(GpuOdm.Unknown, GpuOdm.NameOf(pnp));
        Assert.False(GpuOdm.IsQuanta(pnp));
    }

    [Fact]
    public void 缺字段或空值给未识别()
    {
        Assert.Equal(GpuOdm.Unknown, GpuOdm.NameOf(null));
        Assert.Equal(GpuOdm.Unknown, GpuOdm.NameOf(""));
        Assert.Equal(GpuOdm.Unknown, GpuOdm.NameOf(@"PCI\VEN_10DE&DEV_28A0&REV_A1"));
        Assert.False(GpuOdm.IsQuanta(null));
    }

    [Fact]
    public void 大小写与空格不敏感()
    {
        Assert.Equal("广达", GpuOdm.NameOf(@"pci\ven_10de&dev_2f18&subsys_1573152d&rev_a1"));
        Assert.Equal("广达", GpuOdm.NameOfSubVendor(" 152d "));
    }

    [Theory]
    [InlineData("14C0", "仁宝")]
    [InlineData("17C0", "纬创")]
    [InlineData("1B0A", "和硕")]
    [InlineData("1170", "英业达")]
    public void 其它已核实ODM号(string subVendor, string expected)
        => Assert.Equal(expected, GpuOdm.NameOfSubVendor(subVendor));
}
