using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace QControl.App.Ui.Views;

/// <summary>Native console UI. Each page owns its tree for its entire lifetime.</summary>
internal sealed class ConsoleLayout
{
    internal const double ActionHeight = 32;
    internal const double ActionFontSize = 13;
    internal const double ActionGap = 7;
    internal static readonly Thickness CardMargin = new(3);
    internal static readonly Thickness CardPadding = new(10,8,10,8);
    private readonly UserControl _view;
    internal ScrollViewer Scroll { get; }

    // 页面会缓存并多次挂载。仅在可见期间保留窗口事件和动画时钟。
    internal static void ObserveVisibility(FrameworkElement element,Action<bool> changed)
    {
        Window? window = null;
        bool active = false;
        void Update()
        {
            bool next = element.IsVisible && window is { WindowState: not WindowState.Minimized };
            if (next == active) return;
            active = next;
            changed(active);
        }
        void StateChanged(object? sender,EventArgs e) => Update();
        element.Loaded += (_,_) =>
        {
            window = Window.GetWindow(element);
            if (window != null) window.StateChanged += StateChanged;
            Update();
        };
        element.IsVisibleChanged += (_,_) => Update();
        element.Unloaded += (_,_) =>
        {
            if (window != null) window.StateChanged -= StateChanged;
            window = null;
            Update();
        };
    }

    internal ConsoleLayout(UserControl view)
    {
        _view = view;
        view.FontFamily = new FontFamily("Bahnschrift, Segoe UI, Microsoft YaHei UI");
        view.FontSize = 14;
        view.Resources.MergedDictionaries.Add(UiTheme.Styles);
        UiTheme.AttachPalette(view);
        view.SetResourceReference(Control.ForegroundProperty,"TxtBrush");
        Scroll = new ScrollViewer
        {
            Style = Style("PageScroll"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Focusable = false
        };
        view.Content = Scroll;
    }

    internal Style Style(string key) => (Style)_view.FindResource(key);

    internal void Mount(FrameworkElement content)
    {
        content.Margin = new Thickness(5,3,5,5);
        Scroll.Content = content;
    }

    internal static void SetStatus(Border box,TextBlock label,bool ok)
    {
        var tone = ok ? "Ok" : "Hot";
        if (box.Tag as string == tone) return;
        box.Tag = tone;
        box.SetResourceReference(Border.BorderBrushProperty,tone+"Brush");
        box.SetResourceReference(Border.BackgroundProperty,tone+"SoftBrush");
        label.SetResourceReference(TextBlock.ForegroundProperty,tone+"Brush");
    }

    /// <summary>胶囊当前是否挂着专属说明（与兜底的 Text 绑定分开记，避免绑定值被当成"已有说明"）。</summary>
    private static readonly DependencyProperty BadgeExplicitTipProperty =
        DependencyProperty.RegisterAttached("BadgeExplicitTip", typeof(string), typeof(ConsoleLayout),
            new PropertyMetadata(null));

    /// <summary>
    /// 更新状态胶囊的悬停说明：<paramref name="tip"/> 非空时挂专属说明，null 时恢复
    /// <see cref="AlignBadge"/> 设的兜底绑定（显示胶囊自己的文字）。
    /// 直接给 <c>box.ToolTip = null</c> 会清掉那条绑定，而读 <c>(string?)box.ToolTip</c>
    /// 又会把绑定值当当前提示 ⇒ 每秒刷一次的状态行会把兜底绑定抹掉。
    /// </summary>
    internal static void SetBadgeTip(Border box, string? tip)
    {
        var current = (string?)box.GetValue(BadgeExplicitTipProperty);
        if (current == tip) return;
        box.SetValue(BadgeExplicitTipProperty, tip);
        if (tip is null)
        {
            if (box.Child is TextBlock badge)
                box.SetBinding(FrameworkElement.ToolTipProperty,
                    new System.Windows.Data.Binding("Text") { Source = badge });
            else
                box.ClearValue(FrameworkElement.ToolTipProperty);
        }
        else box.ToolTip = tip;
    }

    internal static StackPanel Inline(params FrameworkElement[] children)
    {
        var line = Column(children);
        for (int i = 1; i < children.Length; i++)
        {
            var previous = children[i - 1];
            var current = children[i];
            if (previous is System.Windows.Controls.Primitives.ButtonBase ||
                current is System.Windows.Controls.Primitives.ButtonBase)
                EnsureGap(previous,current);
        }
        line.Orientation = Orientation.Horizontal;
        // 同一行的文本和图标按各自的实际高度居中，避免短标签贴在行顶。
        foreach (var child in children)
            if (child.VerticalAlignment == VerticalAlignment.Stretch)
                child.VerticalAlignment = VerticalAlignment.Center;
        line.VerticalAlignment = VerticalAlignment.Center;
        return line;
    }

    // 只补足现有间隔，保留各页面刻意设置的较大留白。
    private static void EnsureGap(FrameworkElement left, FrameworkElement right)
    {
        var margin = right.Margin;
        var gap = ActionGap - left.Margin.Right;
        if (margin.Left < gap)
            right.Margin = new Thickness(gap,margin.Top,margin.Right,margin.Bottom);
    }

    internal static DockPanel Pair(FrameworkElement label, FrameworkElement value)
    {
        var pair = new DockPanel { LastChildFill = true, MinHeight = 31 };
        EnsureGap(label,value);
        DockPanel.SetDock(value,Dock.Right);
        value.VerticalAlignment = VerticalAlignment.Center;
        label.VerticalAlignment = VerticalAlignment.Center;
        pair.Children.Add(value);
        pair.Children.Add(label);
        return pair;
    }

    internal static TextBlock Value(string message = "")
    {
        var block = Note(message);
        block.Margin = new Thickness(4,2,4,2);
        block.FontWeight = FontWeights.SemiBold;
        block.SetResourceReference(TextBlock.ForegroundProperty,"TxtBrush");
        return block;
    }

    internal static Border Well(FrameworkElement child)
    {
        var box = new Border { Child = child, Padding = new Thickness(10,6,10,6), Margin = new Thickness(2) };
        box.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
        box.SetResourceReference(Border.BackgroundProperty,"Panel2Brush");
        return box;
    }

    private DockPanel Heading(string title, Geometry icon)
    {
        var stripe = new Border { Width = 4, Height = 15, Margin = new Thickness(3,0,6,0),
            RenderTransform = new SkewTransform(-13,0) };
        var accent = icon == Icons.Gpu || icon == Icons.Sliders || icon == Icons.Ram ||
            icon == Icons.EffWave || icon == Icons.Gear ? "ConsoleViolet"
            : icon == Icons.Fan || icon == Icons.Shield || icon == Icons.Battery || icon == Icons.Net ? "Ok2Brush"
            : icon == Icons.Power || icon == Icons.Sun || icon == Icons.Disk ? "WarnBrush"
            : icon == Icons.Alert || icon == Icons.Oc ? "ConsoleRose" : "AccBrush";
        stripe.SetResourceReference(Border.BackgroundProperty, accent);
        var heading = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        stripe.SetResourceReference(UIElement.VisibilityProperty,"Decoration");
        heading.Children.Add(stripe);
        var glyph = UiKit.Icon(icon, 18);
        glyph.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,accent);
        heading.Children.Add(glyph);
        heading.Children.Add(new TextBlock
        {
            Text = title, TextWrapping = TextWrapping.Wrap, Style = (Style)_view.FindResource("ConsoleHeading"),
            Margin = new Thickness(7,0,0,0), VerticalAlignment = VerticalAlignment.Center
        });
        return heading;
    }

    internal static TextBlock Note(string message)
    {
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13, Margin = new Thickness(0,6,0,5) };
        text.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
        return text;
    }

    internal static StackPanel Column(params FrameworkElement[] elements)
    {
        var stack = new StackPanel();
        foreach (var child in elements) stack.Children.Add(child);
        return stack;
    }

    internal static Grid Row(params (double Weight, FrameworkElement Item)[] cells)
    {
        var grid = new Grid();
        foreach (var (weight, item) in cells)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
            var wrapper = new Grid();
            wrapper.Children.Add(item);
            Grid.SetColumn(wrapper, grid.Children.Count);
            grid.Children.Add(wrapper);
        }
        return grid;
    }

    internal Border Section(string title,Geometry icon,FrameworkElement? tools,params FrameworkElement[] children)
        => SectionWithHint(title,icon,tools,null,children);

    // 设置页右栏各组连续排列，用整条底色区分标题。
    internal Border FlowSection(string title,Geometry icon,FrameworkElement? tools,FrameworkElement content)
        => SectionWithHint(title,icon,tools,null,[content],true);

    internal Border SectionWithHint(string title,Geometry icon,FrameworkElement? tools,FrameworkElement? hint,
        FrameworkElement[] children,bool flow = false)
    {
        var heading = Heading(title,icon);
        if (hint != null) heading.Children.Add(hint);
        var overview = _view is ConsoleOverview;
        var header = new DockPanel { MinHeight = flow ? 26 : 28 };
        if (tools is TextBlock tag)
        {
            tag.Margin = new Thickness(4,0,0,0);
            tag.FontSize = 12;
            tag.VerticalAlignment = VerticalAlignment.Center;
        }
        // 同时覆盖直接放入卡头的状态框和 CPU/GPU 等并排的多个状态框。
        void AlignBadge(Border box)
        {
            if (box.Child is not TextBlock badge) return;
            if (box.Style == null) box.Style = Style("CardTag");
            box.MinHeight = 24;
            box.SetResourceReference(Border.BorderThicknessProperty,"BadgeEdge");
            box.SetResourceReference(Border.CornerRadiusProperty,"BadgeRadius");
            badge.FontWeight = FontWeights.SemiBold;
            box.VerticalAlignment = VerticalAlignment.Center;
            box.SetResourceReference(Border.PaddingProperty,"BadgeInset");
            badge.FontSize = 12;
            badge.Margin = new Thickness(0);
            badge.HorizontalAlignment = HorizontalAlignment.Center;
            badge.VerticalAlignment = VerticalAlignment.Center;
            badge.TextWrapping = TextWrapping.NoWrap;
            badge.TextAlignment = TextAlignment.Center;
            badge.TextTrimming = TextTrimming.CharacterEllipsis;
            // 提示挂**整颗胶囊**（Border）而不是里面的文字：悬停胶囊任何位置都出提示，
            // 别只在文字那一小块才给（2027-01-01 用户）。胶囊没有专属说明时，兜底显示自己的文字。
            if (box.ToolTip == null && badge.ToolTip == null)
                box.SetBinding(FrameworkElement.ToolTipProperty,new System.Windows.Data.Binding("Text") { Source=badge });
        }
        if (tools is Border single) AlignBadge(single);
        if (tools is StackPanel group)
        {
            foreach (var box in group.Children.OfType<Border>()) AlignBadge(box);
        }
        if (tools == null)
        {
            var hatch = new System.Windows.Shapes.Path { Opacity=.55, StrokeThickness=1.6,
                Data = Geometry.Parse("M0,8 L4,0 M5,8 L9,0 M10,8 L14,0 M15,8 L19,0 M20,8 L24,0") };
            hatch.SetResourceReference(UIElement.VisibilityProperty,"Decoration");
            hatch.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty,"DimBrush");
            tools = _view is ConsoleOverview ? new Border() : hatch;
        }
        tools.VerticalAlignment = VerticalAlignment.Center;
        if (_view is not ConsoleSystem && (tools is Border { Child: not null } ||
            tools is StackPanel badges && badges.Children.OfType<Border>().Any()))
        {
            var items = tools is StackPanel row ? row.Children.OfType<FrameworkElement>().ToArray() : [tools];
            void FitBadges()
            {
                if (header.ActualWidth <= 0) return;
                double available = header.ActualWidth - heading.DesiredSize.Width - 8;
                int count = 0;
                FrameworkElement? last = null;
                foreach (var item in items)
                {
                    if (item.Visibility != Visibility.Visible) continue;
                    last = item;
                    if (item is Border) count++;
                    else available -= item.DesiredSize.Width;
                }
                if (count == 0) return;
                foreach (var item in items)
                {
                    if (item is not Border box || !box.IsVisible) continue;
                    if (tools is StackPanel) box.Margin = new Thickness(0,0,box == last ? 0 : 6,0);
                    box.MaxWidth = Math.Clamp(available / count - box.Margin.Right,48,320);
                }
            }
            header.SizeChanged += (_,e) => { if (e.WidthChanged) FitBadges(); };
            foreach (var item in items) item.IsVisibleChanged += (_,_) => FitBadges();
        }
        if (tools is not Border { Child: null }) EnsureGap(heading,tools);
        DockPanel.SetDock(tools,Dock.Right);
        header.Children.Add(tools);
        header.Children.Add(heading);
        if (_view is ConsoleSystem or ConsoleOverview)
        {
            var name = (TextBlock)heading.Children[2];
            header.SizeChanged += (_,e) =>
            {
                if (e.WidthChanged) name.FontSize = e.NewSize.Width < 270 ? 13 : 15;
            };
        }
        var rule = new Border { Child = header,
            BorderThickness = new Thickness(0,0,0,overview || flow ? 0 : 1),
            Padding = flow ? CardPadding : new Thickness(0,0,0,overview ? 0 : 5),
            Margin = flow ? new Thickness(-CardPadding.Left,0,-CardPadding.Right,4) : new Thickness(0,0,0,5) };
        rule.SetResourceReference(Border.BorderBrushProperty,"LineBrush");
        if (flow)
        {
            rule.SetResourceReference(Border.BackgroundProperty,"Panel2Brush");
            rule.SetResourceReference(Border.CornerRadiusProperty,"ControlRadius");
        }
        var body = Column(children);
        body.Children.Insert(0,rule);
        var surface = new Border { Child = body, Padding = flow ? new Thickness(CardPadding.Left,0,CardPadding.Right,CardPadding.Bottom) : CardPadding };
        if (!flow) surface.SetResourceReference(Border.BorderThicknessProperty,"HeaderEdge");
        surface.SetResourceReference(Border.BorderBrushProperty,"LineHoverBrush");
        var section = new SectionBorder { Child = surface, Style = Style("ConsolePanel"), Margin = CardMargin };
        if (flow) section.Margin = default;
        else section.SetResourceReference(Border.PaddingProperty,"HeaderInset");
        return section;
    }

    // 只在卡片轮廓下画阴影，避免对实时图表和文字应用位图特效。
    private sealed class SectionBorder : Border
    {
        private static readonly SolidColorBrush Shadow = CreateShadow();

        private static SolidColorBrush CreateShadow()
        {
            var brush = new SolidColorBrush(Color.FromArgb(7,22,40,64));
            brush.Freeze();
            return brush;
        }

        protected override void OnRender(DrawingContext dc)
        {
            if (CornerRadius.TopLeft > 0 && !SystemParameters.HighContrast)
            {
                var bounds = new Rect(RenderSize);
                bounds.Offset(0,1);
                for (int i = 1; i <= 3; i++)
                {
                    bounds.Inflate(1,0.7);
                    var radius = CornerRadius.TopLeft + i;
                    dc.DrawRoundedRectangle(Shadow,null,bounds,radius,radius);
                }
            }
            base.OnRender(dc);
        }
    }

    internal static FrameworkElement Ec(FrameworkElement element, bool trusted)
    {
        if (trusted) return element;
        var blocked = new Grid { IsEnabled = false, Children = { element } };
        return EcBlockUi.Shade(blocked,blocked);
    }
}

/// <summary>HTML 电池的外框、端子和填充。总览与系统页使用不同的外框尺寸。</summary>
internal sealed class BatteryGauge : FrameworkElement
{
    private double _percent;
    internal BatteryGauge(bool large)
    {
        Width = (large ? 76 : 54) + 5;
        Height = large ? 30 : 23;
        VerticalAlignment = VerticalAlignment.Center;
    }

    internal void Display(long? percent)
    {
        Visibility = percent is >= 0 and <= 100 ? Visibility.Visible : Visibility.Collapsed;
        var next = Math.Clamp(percent ?? 0,0,100);
        if (_percent == next) return;
        _percent = next;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        var edge = (Brush)FindResource("DimBrush");
        var w = Width - 5;
        dc.DrawRoundedRectangle(null,new Pen(edge,2),new Rect(1,1,w-2,Height-2),4,4);
        dc.DrawRoundedRectangle(edge,null,new Rect(w+1,(Height-9)/2,3,9),1.5,1.5);
        dc.DrawRoundedRectangle((Brush)FindResource("OkBrush"),null,
            new Rect(5,5,(w-10)*_percent/100,Height-10),2,2);
    }
}
