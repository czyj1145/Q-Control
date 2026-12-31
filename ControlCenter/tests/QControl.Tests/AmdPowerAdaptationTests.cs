using System.Text.Json.Nodes;
using QControl.Core.Power;

namespace QControl.Tests;

/// <summary>
/// AMD 采集包的适配判定卡：只做只读结论，不能把「证据不足」误判成「可复用」，
/// 也不能把「命中白名单」说成已经真机验证。
/// </summary>
public class AmdPowerAdaptationTests
{
    private static AmdAdaptationVerdict Eval(
        bool isAmd = true, bool smuRead = true, long? code = 28, string? pm = "0x540108",
        bool ecRead = true, int? spl = 0, int? sppt = 0, int? fppt = 0, bool whitelisted = false)
        => AmdPowerAdaptation.Evaluate(isAmd, smuRead, code, pm, ecRead, spl, sppt, fppt, whitelisted);

    [Fact]
    public void 非AMD不适用()
    {
        var v = Eval(isAmd: false);
        Assert.Equal("not_applicable", v.Status);
    }

    [Fact]
    public void SMU读不到只能算证据不足()
    {
        var v = Eval(smuRead: false);
        Assert.Equal("insufficient", v.Status);
        Assert.Contains("SMU", v.Reason);
    }

    [Theory]
    [InlineData(23, "0x540108")]
    [InlineData(28, "0x540208")]
    [InlineData(17, "0x540108")]
    [InlineData(28, "0x00621202")]
    [InlineData(28, null)]
    public void SMU平台不匹配要判需新解码(long code, string? pm)
    {
        var v = Eval(code: code, pm: pm);
        Assert.Equal("new_smu", v.Status);
        Assert.False(v.CodeNameMatch && v.PmTableMatch);
    }

    [Fact]
    public void DP113的SMU与EC匹配且白名单命中才算已适配()
    {
        var v = Eval(code: 17, pm: "0x00621202", whitelisted: true);
        Assert.Equal("ready", v.Status);
        Assert.True(v.CodeNameMatch && v.PmTableMatch && v.EcFieldsZero && v.Whitelisted);
    }

    [Fact]
    public void EC读不到也不能判可复用()
    {
        var v = Eval(ecRead: false);
        Assert.Equal("insufficient", v.Status);
        Assert.Contains("EC RAM", v.Reason);
    }

    [Theory]
    [InlineData(1, 0, 0)]
    [InlineData(0, 35, 0)]
    [InlineData(0, 0, 65)]
    public void EC覆盖字段不全为零要判需新映射(int spl, int sppt, int fppt)
    {
        var v = Eval(spl: spl, sppt: sppt, fppt: fppt);
        Assert.Equal("new_ec", v.Status);
    }

    [Fact]
    public void SMU与EC都匹配但白名单未命中算可复用()
    {
        var v = Eval(whitelisted: false);
        Assert.Equal("reusable", v.Status);
        Assert.True(v.CodeNameMatch && v.PmTableMatch && v.EcFieldsZero);
        Assert.False(v.Whitelisted);
    }

    [Fact]
    public void 全匹配且白名单命中才算已适配()
    {
        var v = Eval(whitelisted: true);
        Assert.Equal("ready", v.Status);
        Assert.True(v.Whitelisted);
    }

    [Theory]
    [InlineData("0x540108", true, 0x540108u)]
    [InlineData("540108", true, 0x540108u)]
    [InlineData("0X540108", true, 0x540108u)]
    [InlineData("", false, 0u)]
    [InlineData("xyz", false, 0u)]
    public void 解析PM表版本(string text, bool ok, uint expected)
    {
        Assert.Equal(ok, AmdPowerAdaptation.TryParsePmTableVersion(text, out var v));
        if (ok) Assert.Equal(expected, v);
    }

    [Fact]
    public void 观察证据只附APMD并明确EC逐档值未采样()
    {
        var verdict = new JsonObject { ["status"] = "reusable" };
        var obs = JsonNode.Parse("""
            {"guide_evidence":{"perf":{"office":{"apmd":2},"game":{"apmd":1},"beast":{"apmd":0}}}}
            """)!.AsObject();

        AmdPowerAdaptation.AttachObservation(verdict, obs);

        Assert.Equal(3, verdict["perf_modes_observed"]!.GetValue<int>());
        Assert.Equal(2, verdict["apmd_by_mode"]!["office"]!.GetValue<int>());
        Assert.Equal(0, verdict["apmd_by_mode"]!["beast"]!.GetValue<int>());
        Assert.Contains("未采样", verdict["observation_note"]!.GetValue<string>());
    }

    [Fact]
    public void 没有观察证据时要说清未观察()
    {
        var verdict = new JsonObject { ["status"] = "reusable" };
        AmdPowerAdaptation.AttachObservation(verdict, null);

        Assert.Equal(0, verdict["perf_modes_observed"]!.GetValue<int>());
        Assert.Contains("未观察到", verdict["observation_note"]!.GetValue<string>());
    }

    [Fact]
    public void 可复用时生成档案草稿但不启用写入()
    {
        var verdict = new JsonObject { ["status"] = "reusable" };
        var smu = JsonNode.Parse("""
            {"cpu":"AMD Ryzen 7 8745HX","board_manufacturer":"COLORFIRE","board_product":"R16 Pro","bios_version":"DP118"}
            """)!.AsObject();

        AmdPowerAdaptation.AttachSuggestedProfile(verdict, smu);

        var sug = verdict["suggested_amd_ppt"]!.AsObject();
        Assert.Equal("dp118-ec-v1", sug["protocol"]!.GetValue<string>());
        Assert.Equal("ec", sug["write_path"]!.GetValue<string>());
        Assert.Equal("COLORFIRE", sug["board_manufacturer"]!.GetValue<string>());
        Assert.Equal("DP118", sug["bios_version"]!.GetValue<string>());
        Assert.Contains("不会自动启用", verdict["suggested_amd_ppt_note"]!.GetValue<string>());
    }

    [Fact]
    public void 可复用时按采集到的协议生成档案草稿()
    {
        var verdict = new JsonObject { ["status"] = "reusable" };
        var smu = JsonNode.Parse("""
            {"cpu":"AMD Ryzen 9 9850HX","board_manufacturer":"COLORFIRE","board_product":"R16 Pro","bios_version":"DP113","protocol":"dp113-ec-v1"}
            """)!.AsObject();

        AmdPowerAdaptation.AttachSuggestedProfile(verdict, smu);

        var sug = verdict["suggested_amd_ppt"]!.AsObject();
        Assert.Equal("dp113-ec-v1", sug["protocol"]!.GetValue<string>());
        Assert.Equal("DP113", sug["bios_version"]!.GetValue<string>());
    }

    [Fact]
    public void 缺身份字段不生成档案草稿()
    {
        var verdict = new JsonObject { ["status"] = "reusable" };
        var smu = JsonNode.Parse("""{"cpu":"AMD Ryzen 7 8745HX","board_product":"R16 Pro"}""")!.AsObject();

        AmdPowerAdaptation.AttachSuggestedProfile(verdict, smu);

        Assert.Null(verdict["suggested_amd_ppt"]);
    }
}
