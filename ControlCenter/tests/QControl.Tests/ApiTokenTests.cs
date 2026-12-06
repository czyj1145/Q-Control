using QControl.Core.Security;

namespace QControl.Tests;

/// <summary>
/// 本地 HTTP 写入口的令牌比对（2026-12-06 审查 S2 的收尾）。
///
/// 只测"能不能对上"这一件事：判错成"全放行"就是把管理员写接口重新敞开；
/// 判错成"全拒绝"则会让用户以为写接口坏了（stop.cmd 以外的脚本全失效）。
/// </summary>
public class ApiTokenTests
{
    private const string Sample = "3f8a1c0d9b7e6f254a1b2c3d4e5f60718293a4b5c6d7e8f90a1b2c3d4e5f6071";

    [Fact]
    public void 新令牌是64位小写十六进制()
    {
        var t = ApiToken.New();

        Assert.Equal(ApiToken.Bytes * 2, t.Length);
        Assert.All(t, c => Assert.True(char.IsAsciiHexDigitLower(c), $"非小写十六进制字符：{c}"));
    }

    [Fact]
    public void 两次生成的令牌不同()
    {
        Assert.NotEqual(ApiToken.New(), ApiToken.New());
    }

    [Fact]
    public void 原样给出的令牌通过()
    {
        Assert.True(ApiToken.Matches(ApiToken.ToBytes(Sample), Sample));
        Assert.True(ApiToken.Matches(ApiToken.ToBytes(Sample), "  " + Sample + "\r\n"));
    }

    [Fact]
    public void 大小写不同也算同一个令牌()
    {
        // 十六进制本身没有大小写语义；用户用工具转成大写再发过来不该被拒
        Assert.True(ApiToken.Matches(ApiToken.ToBytes(Sample), Sample.ToUpperInvariant()));
    }

    [Fact]
    public void 少一位多一位都不通过()
    {
        Assert.False(ApiToken.Matches(ApiToken.ToBytes(Sample), Sample[..^1]));
        Assert.False(ApiToken.Matches(ApiToken.ToBytes(Sample), Sample + "0"));
    }

    [Fact]
    public void 改一个字符就不通过()
    {
        var bad = (Sample[0] == 'a' ? "b" : "a") + Sample[1..];
        Assert.False(ApiToken.Matches(ApiToken.ToBytes(Sample), bad));
    }

    [Fact]
    public void 空值与没有期望值一律拒绝()
    {
        Assert.False(ApiToken.Matches(ApiToken.ToBytes(Sample), null));
        Assert.False(ApiToken.Matches(ApiToken.ToBytes(Sample), ""));
        Assert.False(ApiToken.Matches(ApiToken.ToBytes(Sample), "   "));
        Assert.False(ApiToken.Matches(null, Sample));
        Assert.False(ApiToken.Matches([], Sample));
    }
}
