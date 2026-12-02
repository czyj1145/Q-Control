using QControl.Core.Devices;
using QControl.Core.Ec;

namespace QControl.Tests;

/// <summary>
/// `0x0201` 回包 `a0` 的解析与三项能力判据。
///
/// 2026-12-03 真机实测（隐星 G16 Pro / DP241）：`00 02 00 00 38 …` ⇒ a0 = 0x0200 = 512、
/// SKU = 0x38 = 56。a0 **不是**命令回显（回显应该是 0xFA00 = 64000），而是固件报的
/// 能力等级；原厂拿 260 / 262 / 512 三个门槛决定界面给不给（反编译 3.0.0.12）。
/// 这组用例钉的是"解析取对字节 + 门槛是 >="，以及**不要**把它当 SKU 用。
/// </summary>
public class FwIfaceCapsTests
{
    /// <summary>真机回包原样（0x0201 读，前 8 字节）。</summary>
    private static EcFrame RealFrame()
    {
        var b = new byte[EcFrame.Size];
        b[0] = 0x00; b[1] = 0x02;          // a0 = 0x0200 = 512
        b[4] = 0x38;                       // DAT2 = SKU 56
        return new EcFrame(b);
    }

    [Fact]
    public void 能力等级在_0_字节而不是_DAT2()
    {
        var f = RealFrame();
        Assert.Equal(0x0200, f.U16(0));      // a0 —— 能力等级
        Assert.Equal(56u, f.U32(EcFrame.Dat2)); // SKU
    }

    [Fact]
    public void U16_越界与半截位置返回_0()
    {
        var f = RealFrame();
        Assert.Equal(0, f.U16(-1));
        Assert.Equal(0, f.U16(EcFrame.Size - 1));   // 只剩 1 字节，读不成 16 位
    }

    [Fact]
    public void 三个门槛都是大于等于_原厂口径()
    {
        Assert.Equal(new FwIfaceCaps(false, false, false), FwIfaceCaps.From(0));
        Assert.Equal(new FwIfaceCaps(false, false, false), FwIfaceCaps.From(259));
        Assert.Equal(new FwIfaceCaps(true, false, false), FwIfaceCaps.From(260));
        Assert.Equal(new FwIfaceCaps(true, false, false), FwIfaceCaps.From(261));
        Assert.Equal(new FwIfaceCaps(true, true, false), FwIfaceCaps.From(262));
        Assert.Equal(new FwIfaceCaps(true, true, false), FwIfaceCaps.From(511));
        Assert.Equal(new FwIfaceCaps(true, true, true), FwIfaceCaps.From(512));
        Assert.Equal(new FwIfaceCaps(true, true, true), FwIfaceCaps.From(9999));
    }

    [Fact]
    public void 本机_512_三项全真_与真机一致()
    {
        var caps = FwIfaceCaps.From(RealFrame().U16(0));
        Assert.True(caps.UserFan);          // 本机确实支持自定义风扇
        var json = caps.ToJson();
        Assert.True(json["display_page"]!.GetValue<bool>());
        Assert.True(json["new_power_mode"]!.GetValue<bool>());
        Assert.True(json["user_fan"]!.GetValue<bool>());
    }
}
