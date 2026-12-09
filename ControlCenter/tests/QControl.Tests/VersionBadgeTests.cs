using System.Text.RegularExpressions;

namespace QControl.Tests;

/// <summary>
/// 发版时最容易忘的一件事：版本号只改了一处。
///
/// <para>
/// <c>ControlCenter/VERSION</c> 是版本号的唯一真源（<c>src/Directory.Build.props</c> 读它，
/// 打包脚本也读它），而 README 顶上的发布徽章是**手写**的 —— 忘了改它，
/// 仓库首页就一直挂着上一版的版本号，直到有人发现。
/// </para>
/// </summary>
public sealed class VersionBadgeTests
{
    [Fact]
    public void README的发布徽章与VERSION一致()
    {
        var version = File.ReadAllText(RepoPaths.In("ControlCenter", "VERSION")).Trim();
        Assert.Matches(@"^\d+\.\d+\.\d+$", version);

        var readme = File.ReadAllText(RepoPaths.In("README.md"));
        Assert.Contains($"release-v{version}-", readme);
    }

    [Fact]
    public void 徽章里只有这一个版本号()
    {
        var readme = File.ReadAllText(RepoPaths.In("README.md"));
        var badges = Regex.Matches(readme, @"img\.shields\.io/badge/release-v(\d+\.\d+\.\d+)-");

        var hit = Assert.Single(badges);
        var version = File.ReadAllText(RepoPaths.In("ControlCenter", "VERSION")).Trim();
        Assert.Equal(version, hit.Groups[1].Value);
    }
}
