using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 原厂 OSD 没了的时候要不要自动降级（见 <see cref="OsdVendorFallback"/>）。
///
/// 现场：原厂提示条是 `hkosdservice` 拉起的 `HkeyOSDSvis.exe`，卸载原厂后它不存在；
/// 而默认模式是 `vendor_backlight`（"交给原厂画，我们只补背光"）⇒ 用户按 Fn 没反应。
/// </summary>
public class OsdVendorFallbackTests
{
    [Theory]
    [InlineData(OsdModes.Vendor, VendorPresence.Absent)]
    [InlineData(OsdModes.Vendor, VendorPresence.Stale)]
    [InlineData(OsdModes.VendorBacklight, VendorPresence.Absent)]
    [InlineData(OsdModes.VendorBacklight, VendorPresence.Stale)]
    public void 交给原厂的两种模式在原厂不存在时降级(string mode, VendorPresence presence)
        => Assert.True(OsdVendorFallback.ShouldFallback(mode, presence));

    [Theory]
    [InlineData(OsdModes.Ours)]
    [InlineData(OsdModes.Both)]
    [InlineData(OsdModes.Off)]
    public void 我们自己画或关闭的模式不需要降级(string mode)
    {
        Assert.False(OsdVendorFallback.ShouldFallback(mode, VendorPresence.Absent));
        Assert.False(OsdVendorFallback.ShouldFallback(mode, VendorPresence.Stale));
    }

    [Theory]
    [InlineData(OsdModes.Vendor)]
    [InlineData(OsdModes.VendorBacklight)]
    public void 原厂装着就不降级(string mode)
    {
        // 服务存在但起不来（权限 / 临时故障）不是降级的理由：那可能是能修好的，
        // 替用户改掉"交给原厂"等于替他做决定，修好了也不会自己改回去。
        Assert.False(OsdVendorFallback.ShouldFallback(mode, VendorPresence.Installed));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("nonsense")]
    public void 脏值不降级(string? mode)
        => Assert.False(OsdVendorFallback.ShouldFallback(mode, VendorPresence.Absent));

    [Fact]
    public void 两种形态的说法要分开()
    {
        // "没装过"与"卸载没删干净"对用户是两件事：后者他会去设置页找那个"还在"的原厂。
        var absent = OsdVendorFallback.Note(VendorPresence.Absent);
        var stale = OsdVendorFallback.Note(VendorPresence.Stale);

        Assert.NotEqual(absent, stale);
        Assert.Contains("没有原厂", absent);
        Assert.Contains("残留", stale);
        // 两句话都要说清"现在由谁画"，否则用户以为自己选的模式丢了。
        Assert.Contains("由控制中心提供", absent);
        Assert.Contains("由控制中心提供", stale);
    }

    [Fact]
    public void 五个模式取值与OsdWindow保持同一份()
    {
        // App 里的 OsdWindow.ModeXxx 直接引用这几个常量 —— 抄错一个，
        // "读配置"与"判降级"就会对不上（vendor_backlight 拼错就永远不降级）。
        Assert.Equal("vendor", OsdModes.Vendor);
        Assert.Equal("vendor_backlight", OsdModes.VendorBacklight);
        Assert.Equal("ours", OsdModes.Ours);
        Assert.Equal("both", OsdModes.Both);
        Assert.Equal("off", OsdModes.Off);
        Assert.True(OsdModes.IsValid(OsdModes.VendorBacklight));
        Assert.True(OsdModes.IsValid(OsdModes.Off));
        Assert.False(OsdModes.IsValid("vendor-backlight"));
    }
}
