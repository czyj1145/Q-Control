using QControl.Core.Localization;

namespace QControl.Tests;

/// <summary>
/// 侧栏宽度按语言分开：中文恢复窄栏，英文保留长标签需要的宽栏。
/// </summary>
public class UiLayoutMetricsTests
{
    [Theory]
    [InlineData(UiLanguage.Zh, 84)]
    [InlineData(UiLanguage.En, 100)]
    public void 侧栏宽度按语言取不同值(UiLanguage language, double want)
        => Assert.Equal(want, UiLayoutMetrics.RailWidth(language));

    [Theory]
    [InlineData(UiLanguage.Zh, 10)]
    [InlineData(UiLanguage.En, 8)]
    public void 侧栏内边距按语言取不同值(UiLanguage language, double want)
        => Assert.Equal(want, UiLayoutMetrics.RailMargin(language));
}
