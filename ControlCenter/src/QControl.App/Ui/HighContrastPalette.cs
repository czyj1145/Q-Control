using System.Windows;
using System.Windows.Media;

namespace QControl.App.Ui;

/// <summary>
/// 高对比度主题：系统开启「高对比度」时替代深/浅两套配色，直接取 Windows 系统色
/// （窗口背景 / 文字 / 高亮 / 高亮文字 / 灰色文字），保证可读性由系统设置决定。
/// </summary>
internal static class HighContrastPalette
{
    private static UiPalette? _cached;
    public static UiPalette Current => _cached ??= Create();

    public static void Reset() => _cached = null;

    private static UiPalette Create()
    {
        var window = SystemColors.WindowColor;
        var text = SystemColors.WindowTextColor;
        var control = SystemColors.ControlColor;
        var gray = SystemColors.GrayTextColor;
        var hi = SystemColors.HighlightColor;
        var hiText = SystemColors.HighlightTextColor;
        return new UiPalette
        {
            Bg = window,
            BgBottom = window,
            Panel = window,
            Panel2 = control,
            CardBottom = window,
            Line = text,
            Txt = text,
            Dim = gray,
            Acc = hi,
            Acc2 = hi,
            Ok = hi,
            Ok2 = hi,
            Warn = hi,
            Hot = hi,
            Rail = control,
            Topbar = control,
            RingTrack = control,
            LineHover = hi,
            SliderTrack = gray,
            NavOnFill = hi,
            NavOnBorder = hi,
            AccGradStart = hi,
            AccGradEnd = hi,
            OnAccText = hiText,
        };
    }
}
