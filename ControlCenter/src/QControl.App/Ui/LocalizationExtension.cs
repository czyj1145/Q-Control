using System.Windows.Markup;

namespace QControl.App.Ui;

/// <summary>
/// XAML 里的文案本地化：<c>Text="{loc:T 总览}"</c>。
/// 类名 <c>TExtension</c> 对应 markup extension 的 <c>T</c>（XAML 会去掉 Extension 后缀）。
/// 难转义的文案可以走 key：<c>{loc:T Key=K0001}</c>（词条在 en.json 的 keys 段）。
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension()
    {
    }

    public TExtension(string text) => Text = text;

    public string? Text { get; set; }

    public string? Key { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        if (Key is { Length: > 0 } k) return Loc.TKey(k);
        // XAML 重写器把难转义的属性值统一换成稳定 key：{loc:T X0001}
        if (Text is { Length: > 1 } t && t[0] == 'X' && t.Skip(1).All(char.IsDigit)) return Loc.TKey(t);
        return Loc.T(Text ?? "");
    }
}
