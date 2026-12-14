using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 睡醒 / 开机之后"要不要按档案点亮键盘"的判据。
///
/// 现场：睡一夜醒来键盘是黑的，点一下亮度就恢复 —— 旧判据把 EC 复位后的 0 读成了
/// "用户关机前关着灯"，于是永远不点亮。这几条把新判据钉死。
/// </summary>
public sealed class BacklightBootPolicyTests
{
    [Fact]
    public void 上次灯是亮着的_睡醒后要按档案补()
    {
        var (light, why) = BacklightBootPolicy.ShouldLight(2);
        Assert.True(light);
        Assert.Contains("EC", why);
    }

    [Fact]
    public void 上次只亮一半也算亮着()
    {
        Assert.True(BacklightBootPolicy.ShouldLight(1).Light);
    }

    [Fact]
    public void 上次本来就关着灯_不点亮()
    {
        var (light, why) = BacklightBootPolicy.ShouldLight(0);
        Assert.False(light);
        Assert.Contains("关", why);
    }

    [Fact]
    public void 没有记录时按补处理()
    {
        // 老版本 / 第一次运行：宁可亮着让他自己关，也不要醒来一盏没人解释得清的黑键盘
        Assert.True(BacklightBootPolicy.ShouldLight(null).Light);
    }
}
