using QControl.Core.Lights;
using QControl.Core.Ec;

namespace QControl.Tests;

public class BacklightEffectSwitchTests
{
    [Fact]
    public void QuickLevelOnlyWhenAlreadyOn()
    {
        Assert.True(BacklightEffectSwitch.IsLevelChange(true, true));
        Assert.False(BacklightEffectSwitch.IsLevelChange(false, true));
        Assert.False(BacklightEffectSwitch.IsLevelChange(true, false));
    }

    [Fact]
    public void LinkedAndIndividualColorFramesDifferOnlyAtAddress()
    {
        var args = new EcArgs { D0 = 6, A = 255, B = 70, C = 0, D = 0x12 };
        var linked = EcFrame.Build(0xFB00, 0x0100, args).ToArray();
        Assert.Equal("00FB000106000000FF460012", Convert.ToHexString(linked.AsSpan(0, 12)));
        foreach (uint addr in new uint[] { 5, 4, 3 })
        {
            var zone = EcFrame.Build(0xFB00, 0x0100, args with { D0 = addr }).ToArray();
            Assert.Equal((byte)addr, zone[4]);
            Assert.Equal(new[] { 4 }, Enumerable.Range(0, linked.Length).Where(i => linked[i] != zone[i]));
        }
    }

    private readonly (int Addr, int[] Rgb)[] _zones = [(5,[1,2,3]), (3,[4,5,6]), (4,[7,8,9])];
    private readonly Dictionary<int, (int Color, int Level, int Effect)> _cache = new()
    {
        [5] = (0x010203,2,1), [3] = (0x040506,2,1), [4] = (0x070809,2,1)
    };

    private bool CanSwitch(int effect = 7, int level = 2, string id = "quanta-nl5", string? product = "G16 Pro") =>
        BacklightEffectSwitch.CanUseRightZone(id, product, level, effect, _zones, _cache);

    [Fact]
    public void BrightnessOnlyRequiresSameColorsAndEffectOnG16Pro()
    {
        var saved = new QControl.Core.Devices.BacklightProfile(2, 1,
            [(4,[7,8,9]), (5,[1,2,3]), (3,[4,5,6])]);
        bool CanDim(int level, string product = "G16 Pro", int effect = 1) =>
            BacklightEffectSwitch.CanUseMiddleZone("quanta-nl5", product, level, effect, _zones, saved);
        Assert.True(CanDim(0));
        Assert.True(CanDim(1));
        Assert.True(CanDim(2));
        Assert.False(CanDim(3));
        Assert.False(CanDim(1, "G16"));
        Assert.False(CanDim(1, effect: 3));
        _zones[0].Rgb[0]++;
        Assert.False(CanDim(1));
        _zones[0] = _zones[1];
        Assert.False(CanDim(1));
    }

    [Fact]
    public void OnlyKnownModeChangesOnG16()
    {
        Assert.True(CanSwitch());
        Assert.True(CanSwitch(3));
        Assert.True(CanSwitch(6));
        Assert.False(CanSwitch(1));
        Assert.False(CanSwitch(0));
        Assert.False(CanSwitch(4));
        Assert.False(CanSwitch(level: 1));
        Assert.False(CanSwitch(id: "generic"));
        Assert.False(CanSwitch(product: "G16"));
        Assert.False(CanSwitch(product: "QNLYS Series"));
        Assert.False(CanSwitch(product: null));
    }

    [Fact]
    public void RequiresConsistentCompleteMirror()
    {
        _cache[4] = (0x070809,2,3);
        Assert.False(CanSwitch());
        _cache[4] = (0x070809,1,1);
        Assert.False(CanSwitch());
        _cache.Remove(4);
        Assert.False(CanSwitch());
    }

    [Fact]
    public void NeverDiscardsColorEditsOrDuplicateAddresses()
    {
        _zones[0].Rgb[1]++;
        Assert.False(CanSwitch());
        _zones[0] = _zones[1];
        Assert.False(CanSwitch());
    }
}
