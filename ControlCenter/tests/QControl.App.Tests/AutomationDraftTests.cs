using System.Text.Json;
using QControl.App.Http.Contract;

namespace QControl.App.Tests;

/// <summary>自动化规则弹窗的草稿模型：表单 ↔ JSON 转换、校验与摘要文案。</summary>
public class AutomationDraftTests
{
    [Fact]
    public void 草稿与接口DTO往返保留全部字段()
    {
        var dto = new AutomationRuleDto
        {
            Id = "game",
            Name = "打游戏",
            Enabled = true,
            When = new AutomationRuleWhenDto { Ac = "plugged", Processes = ["Game.exe", "Launcher.exe"] },
            Then = new AutomationRuleThenDto { Mode = "game", Brightness = 80 },
            Restore = true,
        };

        var draft = AutomationDraft.From(dto);
        var json = draft.ToJson();
        var back = AutomationDraft.From(json.Deserialize<AutomationRuleDto>(
            QControl.App.Http.ApiResponse.JsonOptions)!);

        Assert.Equal("game", back.Id);
        Assert.Equal("打游戏", back.Name);
        Assert.Equal("plugged", back.Ac);
        Assert.Equal(["Game.exe", "Launcher.exe"], back.Processes);
        Assert.Equal("game", back.Mode);
        Assert.Equal(80, back.Brightness);
        Assert.True(back.Restore);
    }

    [Fact]
    public void 非法字段在读取时回落到安全默认()
    {
        var dto = new AutomationRuleDto
        {
            Id = "x",
            When = new AutomationRuleWhenDto { Ac = "weird", Processes = ["  ", "a.exe", "A.EXE"] },
            Then = new AutomationRuleThenDto { Mode = "turbo", Brightness = 150 },
        };

        var draft = AutomationDraft.From(dto);

        Assert.Equal("any", draft.Ac);
        Assert.Equal(["a.exe"], draft.Processes);
        Assert.Null(draft.Mode);
        Assert.Null(draft.Brightness);
        Assert.True(draft.Restore);
        Assert.True(draft.Enabled);
    }

    [Fact]
    public void 进程名单按行和逗号拆分并去重()
    {
        var list = AutomationDraft.SplitProcesses("Game.exe\r\n  Launcher.exe , game.exe;  vlc.exe、");

        Assert.Equal(["Game.exe", "Launcher.exe", "vlc.exe"], list);
        Assert.Empty(AutomationDraft.SplitProcesses("   "));
        Assert.Equal("a.exe\nb.exe", AutomationDraft.JoinProcesses(["a.exe", "b.exe"]));
    }

    [Theory]
    [InlineData("", "game", 80, false)]
    [InlineData("   ", "game", 80, false)]
    [InlineData("规则", null, null, false)]
    [InlineData("规则", "game", 101, false)]
    [InlineData("规则", "game", -1, false)]
    [InlineData("规则", "turbo", 80, false)]
    [InlineData("规则", "game", null, true)]
    [InlineData("规则", null, 0, true)]
    [InlineData("规则", "beast", 100, true)]
    public void 保存前校验动作与范围(string name, string? mode, int? brightness, bool ok)
    {
        var draft = new AutomationDraft { Name = name, Mode = mode, Brightness = brightness };

        Assert.Equal(ok, draft.Validate() is null);
    }

    [Fact]
    public void 新建规则自动避开已有id()
    {
        var existing = new List<AutomationDraft>
        {
            new() { Id = "rule-1" },
            new() { Id = "rule-2" },
        };

        var draft = AutomationDraft.New(existing);

        Assert.Equal("rule-3", draft.Id);
        Assert.Equal("规则 3", draft.Name);
        Assert.Equal("any", draft.Ac);
        Assert.True(draft.Enabled);
        Assert.True(draft.Restore);
    }

    [Fact]
    public void 摘要包含条件动作与恢复标记()
    {
        var draft = new AutomationDraft
        {
            Name = "打游戏",
            Ac = "plugged",
            Processes = ["Game.exe"],
            Mode = "game",
            Brightness = 80,
            Restore = true,
        };

        var text = draft.Describe();

        Assert.Contains("插电时", text);
        Assert.Contains("Game.exe", text);
        Assert.Contains("游戏模式", text);
        Assert.Contains("亮度 80%", text);
        Assert.Contains("退出时恢复", text);
        Assert.DoesNotContain("退出时恢复", new AutomationDraft
        {
            Mode = "office",
            Restore = false,
        }.Describe());
    }
}
