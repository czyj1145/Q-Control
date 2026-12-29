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

    [Theory]
    [InlineData("""{"enabled":"yes"}""", "enabled")]
    [InlineData("""{"rules":[{"when":{"ac":"ac"},"then":{"mode":"game"}}]}""", "when.ac")]
    [InlineData("""{"rules":[{"then":{"mode":"turbo"}}]}""", "then.mode")]
    [InlineData("""{"rules":[{"then":{"brightness":101}}]}""", "brightness")]
    [InlineData("""{"rules":[{"then":{}}]}""", "至少要有一个动作")]
    [InlineData("""{"rules":[{"id":"a","then":{"mode":"game"}},{"id":"a","then":{"mode":"office"}}]}""", "重复")]
    public void 严格校验拒绝非法配置(string json, string expected)
    {
        var cfg = AutomationConfig.ParseStrict(JsonNode.Parse(json), out var error);
        Assert.Null(cfg);
        Assert.Contains(expected, error);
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
}
