using System;
using System.Windows;
using System.Windows.Markup;
using QControl.Core.Localization;

namespace QControl.App.Ui;

/// <summary>
/// XAML 里的随语言布局尺寸：<c>Width="{loc:UiMetric RailWidth}"</c>、
/// <c>Margin="{loc:UiMetric RailMargin}"</c>。窗口换语言时本来就会重建，
/// 所以这里直接读当次构造时的 <see cref="Loc.Current"/>，不做变更通知。
/// </summary>
public sealed class UiMetricExtension : MarkupExtension
{
    public UiMetricExtension()
    {
    }

    public UiMetricExtension(string key) => Key = key;

    public string? Key { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var language = Loc.Current;
        return Key switch
        {
            "RailWidth" => new GridLength(UiLayoutMetrics.RailWidth(language)),
            "RailMargin" => RailMargin(language),
            _ => throw new ArgumentOutOfRangeException(nameof(Key), Key, "未知的界面尺寸"),
        };
    }

    private static Thickness RailMargin(UiLanguage language)
    {
        var m = UiLayoutMetrics.RailMargin(language);
        return new Thickness(m, 12, m, 12);
    }
}
