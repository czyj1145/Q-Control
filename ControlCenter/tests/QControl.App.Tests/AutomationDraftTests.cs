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
    public void 草稿与接口DTO往返保留新增动作字段()
    {
        var dto = new AutomationRuleDto
        {
            Id = "render",
            Name = "渲染",
            Enabled = true,
            When = new AutomationRuleWhenDto { Ac = "plugged", Processes = ["Blender.exe"] },
            Then = new AutomationRuleThenDto
            {
                Mode = "beast",
                Brightness = 100,
                CpuConfig = "c3",
                PowerPlan = "8C5E7FDA-E8BF-4A96-9A85-A6E23A8C635C",
            },
            Restore = true,
        };

        var draft = AutomationDraft.From(dto);
        Assert.Equal("c3", draft.CpuConfig);
        Assert.Equal("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", draft.PowerPlan);

        var back = AutomationDraft.From(draft.ToJson().Deserialize<AutomationRuleDto>(
            QControl.App.Http.ApiResponse.JsonOptions)!);
        Assert.Equal("c3", back.CpuConfig);
        Assert.Equal("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", back.PowerPlan);
        Assert.Equal("beast", back.Mode);
        Assert.Equal(100, back.Brightness);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData("c1", null, true)]
    [InlineData("c4", null, false)]
    [InlineData(null, "381b4222-f694-41f0-9685-ff5bb260df2e", true)]
    [InlineData(null, "not-a-guid", false)]
    public void 新增动作校验(string? cpu, string? plan, bool ok)
    {
        var draft = new AutomationDraft { Name = "规则", CpuConfig = cpu, PowerPlan = plan };
        Assert.Equal(ok, draft.Validate() is null);
    }

    [Fact]
    public void 摘要包含新增动作()
    {
        var draft = new AutomationDraft
        {
            Name = "渲染",
            Ac = "plugged",
            Mode = "beast",
            CpuConfig = "c3",
            PowerPlan = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c",
            Restore = true,
        };

        var text = draft.Describe(
            planName: guid => guid.StartsWith("8c5e") ? "高性能" : null,
            cpuName: key => key == "c3" ? "渲染档" : null);

        Assert.Contains("狂暴模式", text);
        Assert.Contains("CPU：渲染档", text);
        Assert.Contains("电源计划：高性能", text);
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
    public void 上下移动规则改变优先级且不改动原列表()
    {
        var rules = new List<AutomationDraft>
        {
            new() { Id = "a", Name = "通用" },
            new() { Id = "b", Name = "打游戏" },
            new() { Id = "c", Name = "渲染" },
        };

        var up = AutomationDraft.Reorder(rules, 1, -1);
        Assert.Equal(["b", "a", "c"], up.Select(r => r.Id));
        Assert.Equal(["a", "b", "c"], rules.Select(r => r.Id));

        var down = AutomationDraft.Reorder(up, 0, +1);
        Assert.Equal(["a", "b", "c"], down.Select(r => r.Id));
    }

    [Theory]
    [InlineData(0, -1)]
    [InlineData(2, +1)]
    [InlineData(-1, +1)]
    [InlineData(3, -1)]
    public void 边界移动保持原顺序(int index, int delta)
    {
        var rules = new List<AutomationDraft>
        {
            new() { Id = "a" },
            new() { Id = "b" },
            new() { Id = "c" },
        };

        var next = AutomationDraft.Reorder(rules, index, delta);
        Assert.Equal(["a", "b", "c"], next.Select(r => r.Id));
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
