using System;
using System.Windows.Markup;

namespace QControl.Shared;

/// <summary>XAML 文案：<c>Text="{loc:T X0001}"</c>（Setup / Boot 共用）。</summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TExtension : MarkupExtension
{
    public TExtension()
    {
    }

    public TExtension(string text) => Text = text;

    public string? Text { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var t = Text ?? "";
        if (t.Length > 1 && t[0] == 'X' && IsDigits(t)) return UiLoc.TKey(t);
        return UiLoc.T(t);
    }

    private static bool IsDigits(string s)
    {
        for (var i = 1; i < s.Length; i++)
            if (s[i] < '0' || s[i] > '9') return false;
        return true;
    }
}
