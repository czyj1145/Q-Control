using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// SMU PM 表只读布局探测：靠表头镜像（Zen4）或 TEL×电流≈功耗（Zen3）定位字段，
/// 不匹配 / 数据太短 / 量程外都如实返回 null 或空字段，不猜。
/// </summary>
public class AmdPmTableProbeTests
{
    private static float[] Zen4Table()
    {
        var t = new float[64];
        t[2] = 75f;        // PPT 限值
        t[3] = 21.25f;     // PPT 当前
        t[8] = 95f;        // TDC 限值
        t[9] = 40.5f;      // TDC 当前
        t[10] = 105f;      // 热限值
        t[19] = 1.25f;     // 表头 VID
        t[20] = 55f;       // 表头封装功耗
        t[30] = 1.25f;     // 遥测组：VID 镜像
        t[31] = 1.18f;     // 遥测组：TEL
        t[32] = 46.6f;     // 遥测组：电流
        t[33] = 55f;       // 遥测组：功耗镜像
        t[45] = 140f;      // EDC 限值 = base + 15
        t[46] = 55.5f;     // EDC 当前 = base + 16
        return t;
    }

    private static float[] Zen3Table()
    {
        var t = new float[48];
        t[0] = 65f;        // PPT 限值
        t[1] = 15f;        // PPT 当前
        t[2] = 80f;        // TDC 限值
        t[3] = 20f;        // TDC 当前
        t[4] = 95f;        // 热限值
        t[5] = 60f;        // 热读数
        t[8] = 110f;       // EDC 限值
        t[9] = 25f;        // EDC 当前
        t[10] = 1.35f;     // VID 限值
        t[11] = 1.28f;     // VID 值
        t[24] = 1.28f;     // 遥测组：VID 镜像
        t[25] = 1.20f;     // TEL
        t[26] = 50f;       // 电流
        t[27] = 60f;       // 功耗 = 1.20 × 50
        return t;
    }

    [Fact]
    public void Zen4按表头镜像识别功耗与电流字段()
    {
        var r = AmdPmTableProbe.Probe(Zen4Table());
        Assert.NotNull(r);
        var v = r!.Value;
        Assert.Equal("zen4", v.Family);
        Assert.Equal(75, v.PptLimitW);
        Assert.Equal(21.25, v.PptPowerW);
        Assert.Equal(95, v.TdcLimitA);
        Assert.Equal(40.5, v.TdcCurrentA);
        Assert.Equal(140, v.EdcLimitA);
        Assert.Equal(55.5, v.EdcCurrentA);
        Assert.Equal(105, v.ThermalLimitC);
        Assert.Equal(1.25, v.CpuVidV);
        Assert.Equal(1.18, v.CpuTelV);
    }

    [Fact]
    public void Zen3遥测组要满足电压乘电流等于功耗()
    {
        var ok = AmdPmTableProbe.Probe(Zen3Table());
        Assert.NotNull(ok);
        Assert.Equal("zen3", ok!.Value.Family);
        Assert.Equal(65, ok.Value.PptLimitW);
        Assert.Equal(110, ok.Value.EdcLimitA);
        Assert.Equal(1.20, ok.Value.CpuTelV);

        var bad = Zen3Table();
        bad[27] = 70f;     // 1.20 × 50 ≠ 70
        Assert.Null(AmdPmTableProbe.Probe(bad));
    }

    [Fact]
    public void 字段超量程时留空而不是猜()
    {
        var t = Zen4Table();
        t[10] = 200f;      // 热限值显然不合理
        var r = AmdPmTableProbe.Probe(t);
        Assert.NotNull(r);
        Assert.Null(r!.Value.ThermalLimitC);
        Assert.Equal(75, r.Value.PptLimitW);
        Assert.False(r.Value.ToJson().ContainsKey("thermal_limit_c"));
    }

    [Fact]
    public void PPT限值不合理时不认布局()
    {
        var t = Zen4Table();
        t[2] = 0f;
        Assert.Null(AmdPmTableProbe.Probe(t));
    }

    [Fact]
    public void 数据太短或全零不认布局()
    {
        Assert.Null(AmdPmTableProbe.Probe(new float[10]));
        Assert.Null(AmdPmTableProbe.Probe(new float[260]));
    }

    [Fact]
    public void 字数组按小端拆成两个float()
    {
        ulong[] words =
        [
            Pack(55f, 29.8f),
            Pack(102f, 30.9f),
        ];
        var f = AmdPmTableProbe.WordsToFloats(words);
        Assert.Equal(4, f.Length);
        Assert.Equal(55f, f[0]);
        Assert.Equal(29.8f, f[1]);
        Assert.Equal(102f, f[2]);
        Assert.Equal(30.9f, f[3]);
    }

    [Theory]
    [InlineData(0u, 0x100000ul, false)]
    [InlineData(0x540108u, 0ul, false)]
    [InlineData(0x540108u, 0xFFFFFul, false)]
    [InlineData(0x540108u, 0x100002ul, false)]
    [InlineData(0x540108u, 0x100000ul, true)]
    public void PM表版本与地址要可用(uint version, ulong address, bool usable)
        => Assert.Equal(usable, AmdPmTableProbe.IsUsableLocation(version, address));

    private static ulong Pack(float first, float second)
        => BitConverter.SingleToUInt32Bits(first)
           | ((ulong)BitConverter.SingleToUInt32Bits(second) << 32);
}
