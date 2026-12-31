using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// AMD SMU PM 表协议表：code name / PM 表版本 / 字数 / 解码器集中在一处，
/// 新增平台时只加表项，不在调用点写死数字。
/// </summary>
public class AmdSmuPmProfileTests
{
    [Fact]
    public void DP118协议元数据齐全()
    {
        var p = AmdSmuPmProfile.Dp118Ec;
        Assert.Equal(AmdPowerDeviceProfile.Dp118EcProtocol, p.Protocol);
        Assert.Equal(28, p.CodeName);
        Assert.Equal(0x540108ul, p.PmTableVersion);
        Assert.Equal(3, p.WordCount);
        Assert.Equal(0x6BC, p.TableBytes);
    }

    [Fact]
    public void DP113协议元数据齐全()
    {
        var p = AmdSmuPmProfile.Dp113Ec;
        Assert.Equal(AmdPowerDeviceProfile.Dp113EcProtocol, p.Protocol);
        Assert.Equal(17, p.CodeName);
        Assert.Equal(0x00621202ul, p.PmTableVersion);
        Assert.Equal(3, p.WordCount);
        Assert.Equal(0, p.TableBytes);
    }

    [Fact]
    public void 按协议查表忽略大小写与空白()
    {
        Assert.Same(AmdSmuPmProfile.Dp118Ec, AmdSmuPmProfile.ForProtocol("dp118-ec-v1"));
        Assert.Same(AmdSmuPmProfile.Dp118Ec, AmdSmuPmProfile.ForProtocol(" DP118-EC-V1 "));
        Assert.Same(AmdSmuPmProfile.Dp113Ec, AmdSmuPmProfile.ForProtocol("dp113-ec-v1"));
        Assert.Null(AmdSmuPmProfile.ForProtocol("dp118-ec-v2"));
        Assert.Null(AmdSmuPmProfile.ForProtocol(null));
    }

    [Fact]
    public void 按codeName查表()
    {
        Assert.Same(AmdSmuPmProfile.Dp118Ec, AmdSmuPmProfile.ForCodeName(28));
        Assert.Same(AmdSmuPmProfile.Dp113Ec, AmdSmuPmProfile.ForCodeName(17));
        Assert.Null(AmdSmuPmProfile.ForCodeName(23));
        Assert.Null(AmdSmuPmProfile.ForCodeName(null));
    }

    [Fact]
    public void 通过协议解码限值与测量值()
    {
        ulong[] words =
        [
            Pack(55f, 29.8f),
            Pack(102f, 30.9f),
            Pack(65f, 30.5f),
        ];

        var limits = AmdSmuPmProfile.Dp118Ec.DecodeLimits(words);
        Assert.True(limits.SameLimits(new DragonRangePpt(55, 102, 65)));

        var measured = AmdSmuPmProfile.Dp118Ec.DecodeMeasured(words);
        Assert.Equal(29.8f, measured.Stapm);
        Assert.Equal(30.9f, measured.Fast);
        Assert.Equal(30.5f, measured.Slow);
    }

    [Fact]
    public void DP113沿用同一套前三个QWORD解码()
    {
        ulong[] words =
        [
            Pack(75f, 28.7f),
            Pack(108f, 30.1f),
            Pack(90f, 29.5f),
        ];

        var limits = AmdSmuPmProfile.Dp113Ec.DecodeLimits(words);
        Assert.True(limits.SameLimits(new DragonRangePpt(75, 108, 90)));

        var measured = AmdSmuPmProfile.Dp113Ec.DecodeMeasured(words);
        Assert.Equal(28.7f, measured.Stapm);
        Assert.Equal(30.1f, measured.Fast);
        Assert.Equal(29.5f, measured.Slow);
    }

    private static ulong Pack(float limit, float measured)
        => BitConverter.SingleToUInt32Bits(limit)
           | ((ulong)BitConverter.SingleToUInt32Bits(measured) << 32);
}
