namespace QControl.Core.Localization;

/// <summary>
/// 随界面语言变化的纯布局尺寸。只放数字、不引 WPF 类型，
/// 好让单测直接覆盖；XAML 侧由 UiMetricExtension 取用。
/// </summary>
public static class UiLayoutMetrics
{
    /// <summary>中文：两字标签，沿用原来的窄侧栏。</summary>
    public const double RailWidthZh = 84;

    /// <summary>英文：Performance / Dashboard 这类长标签需要的宽度。</summary>
    public const double RailWidthEn = 100;

    /// <summary>中文侧栏内边距（84px 时留 64px 内容宽）。</summary>
    public const double RailMarginZh = 10;

    /// <summary>英文侧栏内边距（100px 时留 84px 内容宽）。</summary>
    public const double RailMarginEn = 8;

    public static double RailWidth(UiLanguage language)
        => language == UiLanguage.En ? RailWidthEn : RailWidthZh;

    public static double RailMargin(UiLanguage language)
        => language == UiLanguage.En ? RailMarginEn : RailMarginZh;
}
