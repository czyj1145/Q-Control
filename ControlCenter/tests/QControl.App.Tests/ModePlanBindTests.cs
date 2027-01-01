using System.IO;
using QControl.Core.Model;

namespace QControl.App.Tests;

/// <summary>档位 ↔ 电源计划绑定：旧配置按名字解析成功后钉成 GUID，之后不再受改名影响。</summary>
public sealed class ModePlanBindTests : IDisposable
{
    private const string GameGuid = "653fbb7f-248b-41d0-aa49-03fabbfd5e8e";
    private const string HighPerfOem = "a9932169-f1fb-4dff-9034-fe1c4ca1886e";

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("qc-plan-bind-");

    public void Dispose()
    {
        try { _dir.Delete(recursive: true); } catch { /* 临时目录清理失败不影响测试结论 */ }
    }

    private string ModelPath => Path.Combine(_dir.FullName, "model.json");

    [Fact]
    public void 名字绑定切成功后钉成GUID并落盘()
    {
        var model = new ModelStore(ModelPath);
        Assert.Equal("游戏", ModePlanBind.BindingOf(model, "game"));

        ModePlanBind.Pin(model, "game", GameGuid.ToUpperInvariant());

        Assert.Equal(GameGuid, ModePlanBind.BindingOf(model, "game"));
        Assert.Equal(GameGuid, ModePlanBind.BindingOf(new ModelStore(ModelPath), "game"));
        // 同一个键里原来的名字被换成 GUID 值，不是多挂一个字段
        Assert.Equal(GameGuid, model.Get("perf", "modes", "game", "plan")?.GetValue<string>());
    }

    [Fact]
    public void 已经钉过GUID的档位不会被后来的解析结果改写()
    {
        var model = new ModelStore(ModelPath);
        ModePlanBind.Pin(model, "beast", HighPerfOem);
        ModePlanBind.Pin(model, "beast", GameGuid);

        Assert.Equal(HighPerfOem, ModePlanBind.BindingOf(model, "beast"));
    }

    [Fact]
    public void 非法档位与非法GUID都不写配置()
    {
        var model = new ModelStore(ModelPath);
        ModePlanBind.Pin(model, "turbo", GameGuid);
        ModePlanBind.Pin(model, "office", "not-a-guid");

        Assert.Equal("办公", ModePlanBind.BindingOf(model, "office"));
        Assert.Null(model.Get("perf", "modes", "turbo"));
    }
}
