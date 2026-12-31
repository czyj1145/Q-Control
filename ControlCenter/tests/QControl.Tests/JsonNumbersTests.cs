using System.Text.Json.Nodes;
using QControl.Core.Model;

namespace QControl.Tests;

/// <summary>
/// EC 命令号 / 组号必须是整数：小数静默截断会让 arm 与实际下发的不是同一条命令。
/// </summary>
public class JsonNumbersTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(256, 256)]
    [InlineData(65535, 65535)]
    [InlineData(768.0, 768)]
    public void 整数在范围内原样读出(double input, int want)
    {
        Assert.True(JsonNumbers.TryUInt16(JsonValue.Create(input), out var got));
        Assert.Equal((ushort)want, got);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(768.9)]
    [InlineData(0.5)]
    public void 越界或小数一律拒绝(double input)
        => Assert.False(JsonNumbers.TryUInt16(JsonValue.Create(input), out _));

    [Fact]
    public void 非数字节点拒绝()
    {
        Assert.False(JsonNumbers.TryUInt16(null, out _));
        Assert.False(JsonNumbers.TryUInt16(JsonValue.Create("768"), out _));
        Assert.False(JsonNumbers.TryUInt16(JsonValue.Create(true), out _));
        Assert.False(JsonNumbers.TryUInt16(JsonValue.Create(double.NaN), out _));
        Assert.False(JsonNumbers.TryUInt16(JsonValue.Create(double.PositiveInfinity), out _));
    }

    [Fact]
    public void 整型与整数值的小数装箱都能读成整数()
    {
        Assert.Equal(7L, JsonNumbers.Int64Of(JsonValue.Create(7)));
        Assert.Equal(7L, JsonNumbers.Int64Of(JsonValue.Create(7L)));
        Assert.Equal(7L, JsonNumbers.Int64Of(JsonValue.Create(7.0)));
        Assert.Equal(-7L, JsonNumbers.Int64Of(JsonValue.Create(-7.0)));
    }

    [Theory]
    [InlineData(7.5)]
    [InlineData(1e19)]
    [InlineData(-1e19)]
    public void Int64小数与越界一律拒绝(double input)
        => Assert.Null(JsonNumbers.Int64Of(JsonValue.Create(input)));

    [Fact]
    public void 非数字节点与非有限数当取不到()
    {
        Assert.Null(JsonNumbers.Int64Of(null));
        Assert.Null(JsonNumbers.Int64Of(JsonValue.Create("7")));
        Assert.Null(JsonNumbers.Int64Of(JsonValue.Create(double.NaN)));
        Assert.Null(JsonNumbers.Int64Of(JsonValue.Create(double.PositiveInfinity)));
        // Of 同口径：内存写进去的 NaN / Infinity 不是数（文本 JSON 里不存在这种值）。
        Assert.Null(JsonNumbers.Of(JsonValue.Create(double.NaN)));
        Assert.Null(JsonNumbers.Of(JsonValue.Create(double.NegativeInfinity)));
    }
}
