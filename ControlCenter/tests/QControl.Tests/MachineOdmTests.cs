using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 综合模具判定：SMBIOS 整机厂优先（同方 / 比亚迪在此识别），显卡 ODM 兜底（广达机 SMBIOS 是贴牌名）。
/// 只做展示与提示，不授予写入权限。
/// </summary>
public class MachineOdmTests
{
    [Fact]
    public void 同方机SMBIOS识别为清华同方_非广达()
    {
        // 同方机 SMBIOS 直接写 TongFang；显卡 ODM 常见蓝天公模，但整机模具是同方
        var r = MachineOdm.Resolve("TongFang", "TongFang", "蓝天");
        Assert.Equal("清华同方", r.Name);
        Assert.Equal(OdmVerdict.NonQuanta, r.Verdict);
        Assert.True(r.IsNonQuanta);
    }

    [Fact]
    public void 比亚迪机SMBIOS识别为比亚迪()
    {
        var r = MachineOdm.Resolve("BYD", "BYD Precision Manufacture", GpuOdm.Unknown);
        Assert.Equal("比亚迪", r.Name);
        Assert.True(r.IsNonQuanta);
    }

    [Fact]
    public void 广达机SMBIOS是贴牌名_靠显卡ODM认出广达()
    {
        // 作者本机 G16 Pro：SMBIOS 是 COLORFUL 贴牌，显卡 SUBSYS 152D 才说明广达
        var r = MachineOdm.Resolve("COLORFUL", "COLORFUL", "广达");
        Assert.Equal("广达", r.Name);
        Assert.Equal(OdmVerdict.Quanta, r.Verdict);
        Assert.False(r.IsNonQuanta);
    }

    [Fact]
    public void SMBIOS整机厂优先于显卡ODM()
    {
        // 同方机用广达板卡（假想）：整机仍是同方模具，不能因显卡是广达就判广达
        var r = MachineOdm.Resolve("TongFang", "TongFang", "广达");
        Assert.Equal("清华同方", r.Name);
        Assert.True(r.IsNonQuanta);
    }

    [Theory]
    [InlineData("COLORFIRE", "MEOW R16 24H", "蓝天")]
    [InlineData("Hasee", "QNLYS Series", null)]
    [InlineData(null, null, "仁宝")]
    public void 贴牌名不算证据_靠其它项(string? sys, string? board, string? gpu)
    {
        var r = MachineOdm.Resolve(sys, board, gpu);
        if (gpu is null)
        {
            Assert.Null(r.Name);
            Assert.Equal(OdmVerdict.Unknown, r.Verdict);
        }
        else
        {
            Assert.Equal(gpu, r.Name);
            Assert.True(r.IsNonQuanta);
        }
    }

    [Fact]
    public void 全无证据给未知_不提示()
    {
        var r = MachineOdm.Resolve("COLORFUL", "COLORFUL", GpuOdm.Unknown);
        Assert.Null(r.Name);
        Assert.Equal(OdmVerdict.Unknown, r.Verdict);
        Assert.False(r.IsNonQuanta);
    }

    [Theory]
    [InlineData("Clevo", "蓝天")]
    [InlineData("Compal", "仁宝")]
    [InlineData("Wistron", "纬创")]
    [InlineData("Pegatron", "和硕")]
    [InlineData("Inventec", "英业达")]
    public void SMBIOS其它ODM(string vendor, string expected)
    {
        var r = MachineOdm.Resolve(vendor, vendor, GpuOdm.Unknown);
        Assert.Equal(expected, r.Name);
        Assert.True(r.IsNonQuanta);
    }
}
