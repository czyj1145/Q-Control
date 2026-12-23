using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// 进程联动的判定规则（`presets.perf.link`）。
///
/// 钉死四件事（每条都对应一个真会踩到的场景）：
///   · 名单里写 `Game.exe` 也能命中进程名 `Game`（用户在配置里两种写法都有）；
///   · 名单写全路径 / 带引号也要能归一化，否则"照抄任务管理器路径"就永远匹配不上；
///   · 进入要快、退出要慢（拍数门槛分开），否则启动器反复开关子进程会让档位来回跳；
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

    [Fact]
    public void ShouldActivate_按拍数门槛()
    {
        Assert.False(ProcessLinkPolicy.ShouldActivate(4, 5));
        Assert.True(ProcessLinkPolicy.ShouldActivate(5, 5));
    }

    [Fact]
    public void ShouldRestore_按拍数门槛()
    {
        Assert.False(ProcessLinkPolicy.ShouldRestore(14, 15));
        Assert.True(ProcessLinkPolicy.ShouldRestore(15, 15));
    }

    [Fact]
    public void 门槛为0时也至少要求一拍()
    {
        Assert.False(ProcessLinkPolicy.ShouldActivate(0, 0));
        Assert.True(ProcessLinkPolicy.ShouldActivate(1, 0));
    }

    [Theory]
    [InlineData("beast", "beast", "office", "office")]   // 还在我们切的档上 ⇒ 还回去
    [InlineData("game", "beast", "office", null)]        // 用户自己换过 ⇒ 不动
    [InlineData(null, "beast", "office", "office")]      // 读不到当前档 ⇒ 按记录的还
    [InlineData("beast", "beast", null, null)]           // 没记过原档 ⇒ 没什么可还
    public void RestoreTarget_只在当前档还是我们切的时才还(
        string? current, string? expected, string? previous, string? want)
        => Assert.Equal(want, ProcessLinkPolicy.RestoreTarget(current, expected, previous));
}
