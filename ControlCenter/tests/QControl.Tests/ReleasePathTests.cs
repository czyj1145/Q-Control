using QControl.Core.Updates;

namespace QControl.Tests;

public class ReleasePathTests
{
    [Theory]
    [InlineData("v0.2.10", "v0_2_10")]
    [InlineData("0.2.9", "0_2_9")]
    [InlineData("release/v1.0", "release_v1_0")]
    [InlineData("..", "latest")]
    [InlineData("../..", "latest")]
    [InlineData("v1.0-<script>", "v1_0-_script")]
    [InlineData("", "latest")]
    [InlineData("   ", "latest")]
    public void tag_被压成单级安全目录段(string tag, string expected)
        => Assert.Equal(expected, ReleasePath.SafeVersionSegment(tag));

    [Fact]
    public void 安全目录段里没有路径分隔符或父目录跳转()
    {
        var safe = ReleasePath.SafeVersionSegment("../../evil\\v1.0");

        Assert.DoesNotContain('/', safe);
        Assert.DoesNotContain('\\', safe);
        Assert.NotEqual(".", safe);
        Assert.NotEqual("..", safe);
    }
}
