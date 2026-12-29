using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using QControl.App.Ui.Controls;
using ShapePath = System.Windows.Shapes.Path;

namespace QControl.App.Ui;

/// <summary>一行「标签 + 数值」。数值读不到时整行收起来 —— 项目铁律：不留 "--" 占位。</summary>
internal sealed class KvRow
{
    public required Border Root { get; init; }
    public required TextBlock Value { get; init; }

    /// <summary>null = 这门数据没有 ⇒ 整行隐藏。</summary>
    public void Set(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            Root.Visibility = Visibility.Collapsed;
            return;
        }
        Value.Text = Loc.T(text);
        Root.Visibility = Visibility.Visible;
    }

}

/// <summary>
/// 纯代码造控件的几个小工厂。
/// 为什么这些不写进 XAML：键值行、状态胶囊都是"同一形状 × 若干行"，用 XAML 抄 4 遍
/// 既容易抄漏，又没法在 code-behind 里一句 Set() 控制显隐。样式仍然全部来自 Theme.xaml，
/// 这里只负责拼装（FindResource 沿父链找，所以样式只维护一份）。
/// </summary>
internal static class UiKit
{
    /// <summary>线性图标：描边跟随最近一层 Control 的 Foreground（悬停/选中/换主题自动跟）。</summary>
    public static ShapePath Icon(Geometry data, double size = 20, double thickness = 1.6)
    {
        var path = new ShapePath
        {
            Data = data,
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            Fill = null,
            StrokeThickness = thickness,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        path.SetBinding(ShapePath.StrokeProperty, new Binding("Foreground")
        {
            RelativeSource = new RelativeSource(RelativeSourceMode.FindAncestor, typeof(Control), 1),
        });
        return path;
    }

    /// <summary>
    /// 一行设置：左边「图标 + 标题 / 说明」，右边控件（钉在右）。
    /// 返回说明文字块 —— EC 控制与原厂软件这两行的说明是**动态**的（机型名、进程现状），
    /// 调用方要留着以后每秒/每次加载改写。
    ///
    /// ⚠️ 图标在这里**显式**设 AccBrush，不能用 <see cref="Icon"/> 默认那条
    ///    "跟随祖先 Control 的 Foreground"绑定：这一行外层是 Border（不是 Control），
    ///    绑定找不到祖先，图标会一根线都不画。
    /// </summary>
    public static (Border Root, TextBlock Desc) MakeSetRow(
        FrameworkElement ctx, Geometry? icon, string title, string desc, FrameworkElement control)
    {
        var (root, descBlock, _) = MakeSetRowFull(ctx, icon, title, desc, control);
        return (root, descBlock);
    }

    /// <summary>
    /// 与 <see cref="MakeSetRow"/> 相同，但**连标题块一起返回**。
    ///
    /// 为什么要这个重载：设置页有一行会换标题（「未找到」↔「在运行，但没有数据」）。
    /// 原签名只回 Root / Desc，调用方要么去 `Children[^1]` 里翻控件，要么再建一行把高度叠出去。
    /// ⚠️ 别把三元组直接塞进 <see cref="MakeSetRow"/>：全仓有几十处 `var (a, b) = ...`
    ///    式的二元解构，多一项就会编译不过。
    /// </summary>
    public static (Border Root, TextBlock Desc, TextBlock Title) MakeSetRowFull(
        FrameworkElement ctx, Geometry? icon, string title, string desc, FrameworkElement control)
    {
        title = Loc.T(title);
        desc = Loc.T(desc);
        control.VerticalAlignment = VerticalAlignment.Center;
        control.Margin = new Thickness(14, 0, 0, 0);

        var titleLine = new StackPanel { Orientation = Orientation.Horizontal };
        if (icon is not null)
        {
            var glyph = Icon(icon, 15, 1.7);
            glyph.SetResourceReference(ShapePath.StrokeProperty, "AccBrush");
            glyph.Opacity = 0.9;
            glyph.Margin = new Thickness(0, 0, 6, 0);
            titleLine.Children.Add(glyph);
        }
        var titleBlock = new TextBlock
        {
            Text = title,
            Style = (Style)ctx.FindResource("SetTitle"),
        };
        titleLine.Children.Add(titleBlock);

        var descBlock = new TextBlock
        {
            Text = desc,
            Style = (Style)ctx.FindResource("SetDesc"),
        };

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(titleLine);
        text.Children.Add(descBlock);

        var line = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(control, Dock.Right);
        line.Children.Add(control);
        line.Children.Add(text);

        var root = new Border
        {
            Child = line,
            Style = (Style)ctx.FindResource("SetRow"),
        };
        return (root, descBlock, titleBlock);
    }

    /// <summary>分段选择里的一个按钮。选中态靠 CardButton.IsOn。</summary>
    public static CardButton SegButton(FrameworkElement ctx, string text)
        => new()
        {
            Content = Loc.T(text),
            Style = (Style)ctx.FindResource("SegButton"),
        };
}
