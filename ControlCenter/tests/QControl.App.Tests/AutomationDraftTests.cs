using System.Text.Json;
using QControl.App.Http.Contract;
using QControl.App.Ui;

namespace QControl.App.Tests;

/// <summary>自动化规则弹窗的草稿模型：表单 ↔ JSON 转换、校验与摘要文案。</summary>
public class AutomationDraftTests
{
    [Fact]
    public void 条件格式错误定位首项并保留原条件直到全部修正()
    {
        var draft = new AutomationDraft { BatteryMin = 15, TempHoldS = 10 };
        var error = AutomationDialog.ReadConditions(draft, "20", "", "NaN", "82.5", "1.5");
        Assert.Equal(AutomationDialog.NumericField.CpuTemp, error?.Field);
        Assert.Equal(15, draft.BatteryMin);
        Assert.Null(draft.GpuTempOver);
        Assert.Equal(10, draft.TempHoldS);

        error = AutomationDialog.ReadConditions(draft, "20", "", "", "82.5", "1.5");
        Assert.Equal(AutomationDialog.NumericField.Hold, error?.Field);
        Assert.Null(AutomationDialog.ReadConditions(draft, "20", "", "", "82.5", "5"));
        Assert.Equal(20, draft.BatteryMin);
        Assert.Null(draft.BatteryMax);
        Assert.Null(draft.CpuTempOver);
        Assert.Equal(82.5, draft.GpuTempOver);
        Assert.Equal(5, draft.TempHoldS);
    }

    [Fact]
    public void 电量超出整数表示范围不能被转换为合法值()
    {
        var error = AutomationDialog.ReadConditions(new AutomationDraft(), "", "1e50", "", "", "");
        Assert.Equal(AutomationDialog.NumericField.BatteryMax, error?.Field);
    }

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

    [Fact]
    public void 草稿与接口DTO往返保留电量温度与风扇字段()
    {
        var dto = new AutomationRuleDto
        {
            Id = "thermal",
            Name = "高温降档",
            Enabled = true,
            When = new AutomationRuleWhenDto
            {
                Ac = "plugged",
                BatteryMin = 20,
                BatteryMax = 80,
                CpuTempOver = 82.5,
                GpuTempOver = 76,
                TempHoldS = 15,
            },
            Then = new AutomationRuleThenDto { FanProfile = "game", Mode = "game" },
            Restore = true,
        };

        var draft = AutomationDraft.From(dto);
        Assert.Equal(20, draft.BatteryMin);
        Assert.Equal(80, draft.BatteryMax);
        Assert.Equal(82.5, draft.CpuTempOver);
        Assert.Equal(76, draft.GpuTempOver);
        Assert.Equal(15, draft.TempHoldS);
        Assert.Equal("game", draft.FanProfile);

        var back = AutomationDraft.From(draft.ToJson().Deserialize<AutomationRuleDto>(
            QControl.App.Http.ApiResponse.JsonOptions)!);
        Assert.Equal(20, back.BatteryMin);
        Assert.Equal(80, back.BatteryMax);
        Assert.Equal(82.5, back.CpuTempOver);
        Assert.Equal(76, back.GpuTempOver);
        Assert.Equal(15, back.TempHoldS);
        Assert.Equal("game", back.FanProfile);
        Assert.Null(draft.Validate());
    }

    [Theory]
    [InlineData(20, 80, 80.0, 75.0, 10, "ec", true)]
    [InlineData(null, null, null, null, null, "office", true)]
    [InlineData(101, null, null, null, null, "game", false)]
    [InlineData(80, 20, null, null, null, "game", false)]
    [InlineData(null, null, 29.0, null, null, "game", false)]
    [InlineData(null, null, null, 111.0, null, "game", false)]
    [InlineData(null, null, null, null, 61, "game", false)]
    [InlineData(null, null, null, null, 10, "game", false)]
    [InlineData(null, null, null, null, null, "turbo", false)]
    [InlineData(null, null, 80.0, null, 10, null, false)]
    public void 新增条件与风扇动作校验(int? min, int? max, double? cpu, double? gpu, int? hold, string? fan, bool ok)
    {
        var draft = new AutomationDraft
        {
            Name = "规则",
            BatteryMin = min,
            BatteryMax = max,
            CpuTempOver = cpu,
            GpuTempOver = gpu,
            TempHoldS = hold,
            FanProfile = fan,
        };
        Assert.Equal(ok, draft.Validate() is null);
    }

    [Fact]
    public void 摘要包含电量温度区间与风扇动作()
    {
        var draft = new AutomationDraft
        {
            Ac = "unplugged",
            BatteryMin = 20,
            BatteryMax = 80,
            CpuTempOver = 82.5,
            GpuTempOver = 76,
            TempHoldS = 15,
            Mode = "office",
            FanProfile = "ec",
            Restore = true,
        };

        var text = draft.Describe();

        Assert.Contains("使用电池时", text);
        Assert.Contains("电量 20%~80%", text);
        Assert.Contains("CPU 超过 82.5℃ 持续 15 秒", text);
        Assert.Contains("GPU 超过 76℃ 持续 15 秒", text);
        Assert.Contains("办公模式", text);
        Assert.Contains("风扇：交回 EC 自动曲线", text);
    }

    [Fact]
    public void 非法风扇字段在读取时回落为不改变()
    {
        var dto = new AutomationRuleDto
        {
            When = new AutomationRuleWhenDto { CpuTempOver = 80, TempHoldS = 10 },
            Then = new AutomationRuleThenDto { FanProfile = "TURBO" },
        };
        var draft = AutomationDraft.From(dto);
        Assert.Null(draft.FanProfile);
    }

    [Fact]
    public void 非法电量温度与持续秒数在读取时回落()
    {
        var dto = new AutomationRuleDto
        {
            When = new AutomationRuleWhenDto
            {
                BatteryMin = 120,
                BatteryMax = 80,
                CpuTempOver = 150,
                GpuTempOver = 20,
                TempHoldS = 90,
            },
        };
        var draft = AutomationDraft.From(dto);
        Assert.Null(draft.BatteryMin);
        Assert.Equal(80, draft.BatteryMax);
        Assert.Null(draft.CpuTempOver);
        Assert.Null(draft.GpuTempOver);
        Assert.Null(draft.TempHoldS);
    }

    [Fact]
    public void 读取时下限高于上限丢弃上限且没有温度阈值时清空持续秒数()
    {
        var dto = new AutomationRuleDto
        {
            When = new AutomationRuleWhenDto
            {
                BatteryMin = 80,
                BatteryMax = 20,
                TempHoldS = 15,
            },
        };
        var draft = AutomationDraft.From(dto);
        Assert.Equal(80, draft.BatteryMin);
        Assert.Null(draft.BatteryMax);
        Assert.Null(draft.TempHoldS);
    }

    [Fact]
    public void 读取时有限温度值保留一位小数且非有限值回退()
    {
        var valid = AutomationDraft.From(new AutomationRuleDto
        {
            When = new AutomationRuleWhenDto { CpuTempOver = 82.54, TempHoldS = 15 },
        });
        Assert.Equal(82.5, valid.CpuTempOver);
        Assert.Equal(15, valid.TempHoldS);

        var nan = AutomationDraft.From(new AutomationRuleDto
        {
            When = new AutomationRuleWhenDto { CpuTempOver = double.NaN, GpuTempOver = double.PositiveInfinity },
        });
        Assert.Null(nan.CpuTempOver);
        Assert.Null(nan.GpuTempOver);
    }

    [Fact]
    public void 非有限温度阈值校验不通过()
    {
        var draft = new AutomationDraft { Name = "规则", CpuTempOver = double.NaN, FanProfile = "game" };
        Assert.NotNull(draft.Validate());
    }

    [Theory]
    [InlineData("office", "办公模式曲线")]
    [InlineData("game", "游戏模式曲线")]
    [InlineData("beast", "狂暴模式曲线")]
    [InlineData("ec", "交回 EC 自动曲线")]
    public void 风扇动作使用统一的模式名称(string key, string label)
        => Assert.Equal(label, AutomationDraft.FanLabel(key));

    [Fact]
    public void 风扇模式曲线预设摘要使用模式名称()
    {
        var draft = new AutomationDraft { Name = "规则", FanProfile = "game" };
        Assert.Contains("风扇：游戏模式曲线", draft.Describe());
    }

    // ---- 前台窗口条件 ----

    [Fact]
    public void 前台名单读取时清洗并随往返保留()
    {
        var dto = new AutomationRuleDto
        {
            Name = "规则",
            Then = new AutomationRuleThenDto { Mode = "beast" },
            When = new AutomationRuleWhenDto { Foreground = ["Game.exe", " game ", "", "Game.EXE"] },
        };
        var draft = AutomationDraft.From(dto);
        Assert.Equal(["Game.exe", "game"], draft.Foreground);

        var round = AutomationDraft.From(draft.ToDto());
        Assert.Equal(draft.Foreground, round.Foreground);
        Assert.Equal(draft.Foreground,
            ((System.Text.Json.Nodes.JsonArray)draft.ToJson()["when"]!["foreground"]!)
            .Select(n => n!.GetValue<string>()).ToList());
    }

    [Fact]
    public void 前台名单摘要与超限校验()
    {
        var draft = new AutomationDraft { Name = "规则", Mode = "game", Foreground = ["Game.exe"] };
        Assert.Contains("前台 Game.exe", draft.Describe());

        var many = new AutomationDraft
        {
            Name = "规则", Mode = "game",
            Foreground = Enumerable.Range(0, 33).Select(i => $"p{i}.exe").ToList(),
        };
        Assert.NotNull(many.Validate());
    }
}
