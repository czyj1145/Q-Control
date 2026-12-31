using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 自动化规则用的进程名匹配与自动切档还档判定。
///
/// 钉死三件事（每条都对应一个真会踩到的场景）：
///   · 名单里写 `Game.exe` 也能命中进程名 `Game`（用户在配置里两种写法都有）；
///   · 名单写全路径 / 带引号也要能归一化，否则"照抄任务管理器路径"就永远匹配不上；
///   · 用户中途自己换过档就不恢复 —— 自动行为不能覆盖人的选择。
/// </summary>
public class ProcessLinkPolicyTests
{
    [Fact]
    public void Matches_ToolhelpNames()
    {
        string[] running = ["explorer.exe", "Game.Client.EXE"];
        Assert.True(ProcessLinkPolicy.Matches(running, ["missing", @"C:\Games\game.client"]));
        Assert.False(ProcessLinkPolicy.Matches(running, ["Game", "Client.exe"]));
    }

    [Theory]
    [InlineData("Game", "Game")]
    [InlineData("Game.exe", "Game")]
    [InlineData(@"C:\Games\Game.exe", "Game")]
    [InlineData("  \"Game.EXE\"  ", "Game")]
    public void Normalize_吃掉路径后缀引号与空白(string raw, string expect)
        => Assert.Equal(expect, ProcessLinkPolicy.Normalize(raw));

    [Fact]
    public void Matches_忽略大小写与exe后缀()
    {
        string[] running = ["explorer", "Steam", "Cyberpunk2077"];
        Assert.True(ProcessLinkPolicy.Matches(running, ["cyberpunk2077.exe"]));
        Assert.False(ProcessLinkPolicy.Matches(running, ["notrunning.exe"]));
    }

    [Fact]
    public void Matches_空名单永远不命中()
        => Assert.False(ProcessLinkPolicy.Matches(["Game"], []));

    [Fact]
    public void Matches_名单里的空项被跳过()
        => Assert.False(ProcessLinkPolicy.Matches(["Game"], ["", "   ", null!]));

    [Theory]
    [InlineData("beast", "beast", "office", "office")]   // 还在我们切的档上 ⇒ 还回去
    [InlineData("game", "beast", "office", null)]        // 用户自己换过 ⇒ 不动
    [InlineData(null, "beast", "office", "office")]      // 读不到当前档 ⇒ 按记录的还
    [InlineData("beast", "beast", null, null)]           // 没记过原档 ⇒ 没什么可还
    public void RestoreTarget_只在当前档还是我们切的时才还(
        string? current, string? expected, string? previous, string? want)
        => Assert.Equal(want, ProcessLinkPolicy.RestoreTarget(current, expected, previous));

    [Fact]
    public void MatchesForeground_与Matches同一归一口径()
    {
        Assert.True(ProcessLinkPolicy.MatchesForeground("Game.Client.EXE", [@"C:\Games\game.client"]));
        Assert.False(ProcessLinkPolicy.MatchesForeground("explorer.exe", ["Game"]));
        // 名单空项被跳过
        Assert.False(ProcessLinkPolicy.MatchesForeground("Game", ["", "   "]));
        // 名单为空 = 条件没设置，不能靠这个方法判定
        Assert.False(ProcessLinkPolicy.MatchesForeground("Game", []));
    }

    [Fact]
    public void MatchesForeground_拿不到前台进程一律不命中()
    {
        Assert.False(ProcessLinkPolicy.MatchesForeground(null, ["Game"]));
        Assert.False(ProcessLinkPolicy.MatchesForeground("", ["Game"]));
    }
}
