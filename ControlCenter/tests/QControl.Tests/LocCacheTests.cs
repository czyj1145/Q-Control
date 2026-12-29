using QControl.Core.Localization;

namespace QControl.Tests;

/// <summary>英文翻译结果缓存：重复渲染同一批文案不应反复走模板/短语扫描。</summary>
public class LocCacheTests
{
    [Fact]
    public void 重复翻译命中缓存且结果一致()
    {
        var zh = "缓存探针·" + Guid.NewGuid().ToString("N");
        var first = Loc.TranslateIn(UiLanguage.En, zh);
        var second = Loc.TranslateIn(UiLanguage.En, zh);

        Assert.Equal(zh, first);
        Assert.Equal(first, second);
        Assert.True(Loc.IsCached(zh));
    }

    [Fact]
    public void 已收录词条重复翻译结果稳定()
    {
        Assert.Equal("Dashboard", Loc.TranslateIn(UiLanguage.En, "总览"));
        Assert.Equal("Dashboard", Loc.TranslateIn(UiLanguage.En, "总览"));
        Assert.False(Loc.IsCached("总览"));
    }

    [Fact]
    public void 缓存条目数不超过上限()
    {
        var prefix = "缓存上限探针·" + Guid.NewGuid().ToString("N") + "·";
        for (var i = 0; i < 2100; i++)
            _ = Loc.TranslateIn(UiLanguage.En, prefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture));

        Assert.True(Loc.CacheCount <= 2048, $"缓存条目数 {Loc.CacheCount} 超过上限");
    }
}
