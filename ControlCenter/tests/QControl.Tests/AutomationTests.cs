using System.Text.Json.Nodes;
using QControl.Core.Automation;

namespace QControl.Tests;

public class AutomationTests
{
    private static AutomationConfig Cfg(string json) => AutomationConfig.Parse(JsonNode.Parse(json));

    [Fact]
    public void 配置往返保留规则与字段()
    {
        var cfg = Cfg("""
            {"enabled":true,"rules":[
              {"id":"game","name":"Gaming","enabled":true,
               "when":{"ac":"plugged","processes":["Game.exe","launcher"]},
               "then":{"mode":"game","brightness":80},"restore":true}
            ]}
            """);
        Assert.True(cfg.Enabled);
        var r = Assert.Single(cfg.Rules);
        Assert.Equal("game", r.Id);
        Assert.Equal("plugged", r.Ac);
        Assert.Equal(["Game.exe", "launcher"], r.Processes);
        Assert.Equal("game", r.Mode);
        Assert.Equal(80, r.Brightness);
        Assert.True(r.Restore);

        var again = AutomationConfig.Parse(JsonNode.Parse(cfg.ToJson().ToJsonString()));
        Assert.Equal(cfg.ToJson().ToJsonString(), again.ToJson().ToJsonString());
    }

    [Fact]
    public void 内存JsonObject里的整数亮度不丢()
    {
        // SetAutomationConfig 把 cfg.ToJson()（brightness 是 CLR int）直接放进 ModelStore，
        // ReadAutomationConfig 不经过文本往返直接 Parse —— TryGetValue<double> 会静默失败。
        var memory = Cfg("""{"enabled":true,"rules":[{"id":"r1","then":{"brightness":70}}]}""").ToJson();
        Assert.Equal(70, AutomationConfig.Parse(memory).Rules[0].Brightness);
        var strict = AutomationConfig.ParseStrict(memory, out var error);
        Assert.Null(error);
        Assert.Equal(70, strict!.Rules[0].Brightness);
    }

    [Theory]
    [InlineData("""{"enabled":"yes"}""", "enabled")]
    [InlineData("""{"rules":[{"when":{"ac":"ac"},"then":{"mode":"game"}}]}""", "when.ac")]
    [InlineData("""{"rules":[{"then":{"mode":"turbo"}}]}""", "then.mode")]
    [InlineData("""{"rules":[{"then":{"brightness":101}}]}""", "brightness")]
    [InlineData("""{"rules":[{"then":{"cpu_config":"c4"}}]}""", "cpu_config")]
    [InlineData("""{"rules":[{"then":{"power_plan":"not-a-guid"}}]}""", "power_plan")]
    [InlineData("""{"rules":[{"then":{}}]}""", "至少要有一个动作")]
    [InlineData("""{"rules":[{"id":"a","then":{"mode":"game"}},{"id":"a","then":{"mode":"office"}}]}""", "重复")]
    public void 严格校验拒绝非法配置(string json, string expected)
    {
        var cfg = AutomationConfig.ParseStrict(JsonNode.Parse(json), out var error);
        Assert.Null(cfg);
        Assert.Contains(expected, error);
    }

    [Fact]
    public void 配置往返保留CPU配置与电源计划()
    {
        var cfg = AutomationConfig.ParseStrict(JsonNode.Parse("""
            {"enabled":true,"rules":[
              {"id":"render","name":"渲染","when":{"ac":"plugged"},
               "then":{"mode":"beast","cpu_config":"c3",
                       "power_plan":"8C5E7FDA-E8BF-4A96-9A85-A6E23A8C635C"},"restore":true}
            ]}
            """), out var error);
        Assert.Null(error);
        var r = Assert.Single(cfg!.Rules);
        Assert.Equal("c3", r.CpuConfig);
        Assert.Equal("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", r.PowerPlan);

        var round = AutomationConfig.ParseStrict(JsonNode.Parse(cfg.ToJson().ToJsonString()), out var err2);
        Assert.Null(err2);
        var r2 = Assert.Single(round!.Rules);
        Assert.Equal(r.CpuConfig, r2.CpuConfig);
        Assert.Equal(r.PowerPlan, r2.PowerPlan);
    }

    [Theory]
    [InlineData("""{"rules":[{"then":{"cpu_config":"c2"}}]}""")]
    [InlineData("""{"rules":[{"then":{"power_plan":"381b4222-f694-41f0-9685-ff5bb260df2e"}}]}""")]
    public void 新增动作可以单独作为唯一动作(string json)
    {
        var cfg = AutomationConfig.ParseStrict(JsonNode.Parse(json), out var error);
        Assert.Null(error);
        Assert.Single(cfg!.Rules);
    }

    [Fact]
    public void 宽容读取丢弃非法的新增动作字段()
    {
        var cfg = Cfg("""
            {"rules":[{"id":"x","then":{"mode":"game","cpu_config":"c9",
                      "power_plan":"oops"},"restore":true}]}
            """);
        var r = Assert.Single(cfg.Rules);
        Assert.Equal("game", r.Mode);
        Assert.Null(r.CpuConfig);
        Assert.Null(r.PowerPlan);
    }

    [Fact]
    public void 关闭时所有规则都不生效()
    {
        var cfg = Cfg("""{"enabled":false,"rules":[{"then":{"mode":"game"}}]}""");
        var engine = new AutomationEngine();
        Assert.Equal(AutomationDecisionKind.None, engine.Tick(cfg, true, []).Kind);
        Assert.Null(engine.ActiveRuleId);
    }

    [Fact]
    public void 连续两拍命中才生效()
    {
        var cfg = Cfg("""{"enabled":true,"rules":[{"id":"r1","when":{"ac":"plugged"},"then":{"mode":"game"}}]}""");
        var engine = new AutomationEngine();

        Assert.Equal(AutomationDecisionKind.None, engine.Tick(cfg, true, []).Kind);
        Assert.Null(engine.ActiveRuleId);

        var decision = engine.Tick(cfg, true, []);
        Assert.Equal(AutomationDecisionKind.Apply, decision.Kind);
        Assert.Equal("r1", decision.Rule?.Id);
        Assert.Equal("r1", engine.ActiveRuleId);

        Assert.Equal(AutomationDecisionKind.None, engine.Tick(cfg, true, []).Kind);
    }

    [Fact]
    public void 抖动不触发切换()
    {
        var cfg = Cfg("""{"enabled":true,"rules":[{"id":"r1","when":{"ac":"plugged"},"then":{"mode":"game"}}]}""");
        var engine = new AutomationEngine();
        engine.Tick(cfg, true, []);
        engine.Tick(cfg, false, []);
        engine.Tick(cfg, true, []);
        Assert.Null(engine.ActiveRuleId);
        Assert.Equal(AutomationDecisionKind.Apply, engine.Tick(cfg, true, []).Kind);
    }

    [Fact]
    public void 退出后按restore决定还档或仅清除()
    {
        var cfg = Cfg("""
            {"enabled":true,"rules":[
              {"id":"r1","when":{"processes":["game.exe"]},"then":{"mode":"game"},"restore":true},
              {"id":"r2","when":{"processes":["bench.exe"]},"then":{"mode":"beast"},"restore":false}
            ]}
            """);
        var engine = new AutomationEngine();
        engine.Tick(cfg, null, ["GAME"]);
        engine.Tick(cfg, null, ["GAME"]);
        Assert.Equal("r1", engine.ActiveRuleId);

        engine.Tick(cfg, null, []);
        var restore = engine.Tick(cfg, null, []);
        Assert.Equal(AutomationDecisionKind.Restore, restore.Kind);
        Assert.Equal("r1", restore.Rule?.Id);
        Assert.Null(engine.ActiveRuleId);

        engine.Tick(cfg, null, ["bench"]);
        engine.Tick(cfg, null, ["bench"]);
        engine.Tick(cfg, null, []);
        var clear = engine.Tick(cfg, null, []);
        Assert.Equal(AutomationDecisionKind.Clear, clear.Kind);
    }

    [Fact]
    public void 规则按顺序取第一条匹配_AC未知时不命中插电规则()
    {
        var cfg = Cfg("""
            {"enabled":true,"rules":[
              {"id":"plugged","when":{"ac":"plugged"},"then":{"mode":"beast"}},
              {"id":"any","then":{"mode":"office"}}
            ]}
            """);
        var engine = new AutomationEngine();
        engine.Tick(cfg, null, []);
        var d = engine.Tick(cfg, null, []);
        Assert.Equal("any", d.Rule?.Id);
        engine.Reset();
        engine.Tick(cfg, true, []);
        Assert.Equal("plugged", engine.Tick(cfg, true, []).Rule?.Id);
    }

    [Fact]
    public void 关闭配置时按当前规则还档()
    {
        var cfg = Cfg("""{"enabled":true,"rules":[{"id":"r1","then":{"mode":"game"},"restore":true}]}""");
        var engine = new AutomationEngine();
        engine.Tick(cfg, null, []);
        engine.Tick(cfg, null, []);
        var off = new AutomationConfig(false, cfg.Rules);
        var d = engine.Tick(off, null, []);
        Assert.Equal(AutomationDecisionKind.Restore, d.Kind);
        Assert.Null(engine.ActiveRuleId);
    }

    [Fact]
    public void 配置重提时判断生效规则能否原样保持()
    {
        var active = new AutomationRule("r1", "打游戏", true, "any", [], "game", 80, true, "c2", null);

        // 只改名称 / 条件 / 其它规则：动作与 restore 没变 → 保持生效，不丢「进入前的值」
        var renamed = Cfg("""
            {"enabled":true,"rules":[
              {"id":"r1","name":"新名字","when":{"ac":"plugged"},"then":{"mode":"game","brightness":80,"cpu_config":"c2"},"restore":true},
              {"id":"r2","then":{"mode":"office"}}
            ]}
            """);
        Assert.True(renamed.KeepsActive(active));

        // 关闭总开关、禁用规则、删除规则、改动作、改 restore → 都要先还档
        Assert.False(Cfg("""{"enabled":false,"rules":[{"id":"r1","then":{"mode":"game","brightness":80,"cpu_config":"c2"},"restore":true}]}""").KeepsActive(active));
        Assert.False(Cfg("""{"enabled":true,"rules":[{"id":"r1","enabled":false,"then":{"mode":"game","brightness":80,"cpu_config":"c2"},"restore":true}]}""").KeepsActive(active));
        Assert.False(Cfg("""{"enabled":true,"rules":[{"id":"r2","then":{"mode":"game","brightness":80,"cpu_config":"c2"},"restore":true}]}""").KeepsActive(active));
        Assert.False(Cfg("""{"enabled":true,"rules":[{"id":"r1","then":{"mode":"beast","brightness":80,"cpu_config":"c2"},"restore":true}]}""").KeepsActive(active));
        Assert.False(Cfg("""{"enabled":true,"rules":[{"id":"r1","then":{"mode":"game","brightness":80,"cpu_config":"c2"},"restore":false}]}""").KeepsActive(active));
    }

    [Fact]
    public void 动作相同但条件变化不影响保持判定()
    {
        var active = new AutomationRule("r1", "x", true, "any", ["a.exe"], "office", null, true);
        var next = Cfg("""{"enabled":true,"rules":[{"id":"r1","when":{"ac":"unplugged","processes":["b.exe"]},"then":{"mode":"office"},"restore":true}]}""");
        Assert.True(next.KeepsActive(active));
    }

    [Fact]
    public void 规则直接切换时引擎只发新规则的Apply_由应用层逐项结算旧规则()
    {
        var cfg = Cfg("""
            {"enabled":true,"rules":[
              {"id":"a","when":{"processes":["a.exe"]},"then":{"mode":"game","brightness":80},"restore":false},
              {"id":"b","when":{"processes":["b.exe"]},"then":{"mode":"beast"},"restore":true}
            ]}
            """);
        var engine = new AutomationEngine();
        Assert.Equal(AutomationDecisionKind.None, engine.Tick(cfg, null, ["a.exe"]).Kind);
        Assert.Equal(AutomationDecisionKind.Apply, engine.Tick(cfg, null, ["a.exe"]).Kind);
        Assert.Equal("a", engine.ActiveRuleId);

        // 两条规则条件不重叠 ⇒ 中间没有 Restore/Clear，直接 Apply b；
        // 应用层必须先按 a 的 restore=false 逐项结算（认账不还），再让 b 从当前实值进入，
        // 否则 b 退出时会把 a 故意不还的亮度还原。
        Assert.Equal(AutomationDecisionKind.None, engine.Tick(cfg, null, ["b.exe"]).Kind);
        var switched = engine.Tick(cfg, null, ["b.exe"]);
        Assert.Equal(AutomationDecisionKind.Apply, switched.Kind);
        Assert.Equal("b", switched.Rule?.Id);
        Assert.Equal("b", engine.ActiveRuleId);
    }

    [Fact]
    public void 宽容读取时重复id加后缀仍撞名也保持唯一()
    {
        // 第 1、3 条叫 dup，第 2 条叫 dup-3：旧写法给第 3 条加 "-3" 会再撞一次，
        // 而状态机按 id 记生效规则，重复 id 会让两条规则互相串档。
        var cfg = Cfg("""
            {"enabled":true,"rules":[
              {"id":"dup","then":{"mode":"office"}},
              {"id":"dup-3","then":{"mode":"game"}},
              {"id":"dup","then":{"mode":"beast"}}
            ]}
            """);
        Assert.Equal(3, cfg.Rules.Count);
        Assert.Equal(cfg.Rules.Count, cfg.Rules.Select(r => r.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void 公共方法收到null参数时明确拒绝()
    {
        var rule = new AutomationRule("r1", "x", true, "any", [], "game", null, true);
        var cfg = new AutomationConfig(false, [rule]);
        Assert.Throws<ArgumentNullException>(() => rule.SameEffects(null!));
        Assert.Throws<ArgumentNullException>(() => cfg.KeepsActive(null!));
        Assert.Throws<ArgumentNullException>(() => AutomationEngine.Match(null!, true, []));
        Assert.Throws<ArgumentNullException>(() => new AutomationEngine().Tick(null!, true, []));
    }
}
