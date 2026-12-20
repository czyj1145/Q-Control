using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using QControl.Core.Updates;

namespace QControl.App.Ui;

/// <summary>
/// 「更新说明」弹窗 —— 把发布公告（release body）画成一屏可读的正文。
///
/// 为什么要有它：关于页那一行一直只把公告压成**一行省略号**，长内容靠悬停提示看，
/// 而提示框里是原始 Markdown（`## 下载`、`- **安装版** — [文件名](链接)` 原样露出来），
/// 用户等于看不到公告。这里按发布正文的实际版式把它排成标题 / 列表 / 链接。
///
/// 与 <see cref="UiDialog"/> 同一套做法：挂在主窗口 Overlay 上（半透明遮罩 + 卡片），
/// Esc 或点遮罩关闭，**不跑嵌套消息循环**（那种写法会在退出路径上死锁）。
/// 解析在 Core（<see cref="ReleaseNotes"/>），这里只负责画 —— 判定与排版分工别搞反。
///
/// ⚠️ 链接**只认 https**：公告来自网络，`http:` / `javascript:` 一律画成普通文字，
///    点了打不开也不弹浏览器（与关于页 OpenUrl 同一道闸）。
/// ⚠️ 卡片宽度固定在 620：正文是文档，太窄折行难看，太宽一行扫不完；
///    高度封顶半窗，长公告在卡片内部滚动，不许把窗口撑大。
/// </summary>
internal static class ReleaseNotesDialog
{
    /// <summary>代码块 / 行内代码的字体：等宽优先，中文落到雅黑（Consolas 没有汉字）。</summary>
    private static readonly FontFamily MonoFont = new("Consolas, Cascadia Mono, Microsoft YaHei UI");

    /// <summary>
    /// 弹窗里的一节 = 一个版本。<paramref name="Label"/> 是分节标题（`0.2.0 · 11-29 发布`），
    /// 只有**多版**时才会画出来；单版时标题已经在弹窗顶上。
    /// </summary>
    internal sealed record NotesSection(string? Label, string? Notes, string? Url);

    /// <summary>
    /// 显示一版或多版公告。<paramref name="meta"/> 是标题下那行小字（发布时间 / 渠道 / 跨了几版），可空。
    /// 拿不到承载窗口时直接返回（截图 / 自检路径），不抛。
    ///
    /// ⚠️ 正文只画 `## 更新内容` 那一节（见 <see cref="ReleaseNotes.Content"/>）：
    ///    附件列表与「完整变更」属于发布页，塞进这里会把真正的改动挤到滚动条底下。
    /// </summary>
    public static Task ShowAsync(
        FrameworkElement ctx, string title, string? meta, IReadOnlyList<NotesSection> sections)
    {
        if (Window.GetWindow(ctx) is not MainWindow window) return Task.CompletedTask;

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlay = window.Overlay;

        // ---- 遮罩 ----
        var mask = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)),
            Focusable = true,          // 收 Esc
        };

        // ---- 卡片 ----
        var card = new Border
        {
            Style = (Style)window.FindResource("DialogCard"),
            // 公告是文档不是提示：比确认框宽一档（DialogCard 是 440）
            MaxWidth = 620,
            MinWidth = 420,
            Padding = new Thickness(22, 18, 22, 18),
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---- 标题 + 小字 ----
        var head = new StackPanel();
        head.Children.Add(new TextBlock
        {
            Text = title,
            Style = (Style)window.FindResource("DialogTitle"),
            TextWrapping = TextWrapping.Wrap,
        });
        if (!string.IsNullOrWhiteSpace(meta))
        {
            var sub = new TextBlock { Text = meta, Style = (Style)window.FindResource("SetDesc") };
            sub.Margin = new Thickness(0, 6, 0, 0);
            head.Children.Add(sub);
        }
        root.Children.Add(head);

        var rule = new Border { Height = 1, Margin = new Thickness(0, 12, 0, 0) };
        rule.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        head.Children.Add(rule);

        // ---- 正文（卡片内滚动）----
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Margin = new Thickness(0, 12, 0, 0),
            // 半窗封顶：长公告在卡片里滚，卡片本身不跟着长
            MaxHeight = Math.Clamp(
                window.ActualHeight > 0 ? window.ActualHeight * 0.46 : 360, 180, 430),
        };

        var body = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        var blocks = BuildBlocks(sections);
        // 发布正文的固定开头是「## 更新内容」，而弹窗标题已经写着「更新内容 · 0.2.0」——
        // 留着就是同一句话一上一下连着出现两次。只在**第一块**确实是这句时才吃掉它
        // （正文里别处的同名小标题照旧保留，那是结构）。
        if (blocks.Count > 0 && IsRedundantLead(blocks[0]))
            blocks = blocks.Skip(1).ToList();

        if (blocks.Count == 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = Loc.T("这一版没有写更新说明，可以到发布页看完整内容。"),
                Style = (Style)window.FindResource("DialogBody"),
                Margin = new Thickness(0),
            });
        }
        else
        {
            Fill(body, blocks, window);
        }
        scroll.Content = body;
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        // ---- 按钮 ----
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 16, 0, 0),
        };

        void Close()
        {
            overlay.Children.Remove(mask);
            completion.TrySetResult();
        }

        // 发布页只开一处：多版时开最新那版的（用户点的就是"这一版"）
        var releaseUrl = sections.Count > 0 ? sections[0].Url : null;
        if (IsHttps(releaseUrl))
        {
            var open = new Button
            {
                Content = Loc.T("打开发布页"),
                Style = (Style)window.FindResource("DialogGhostButton"),
                Margin = new Thickness(0, 0, 8, 0),
            };
            open.Click += (_, _) => Open(releaseUrl!);
            buttons.Children.Add(open);
        }

        var ok = new Button
        {
            Content = Loc.T("知道了"),
            Style = (Style)window.FindResource("DialogPrimaryButton"),
            IsDefault = true,
            IsCancel = true,
        };
        ok.Click += (_, _) => Close();
        buttons.Children.Add(ok);

        Grid.SetRow(buttons, 2);
        root.Children.Add(buttons);

        card.Child = root;
        mask.Children.Add(card);

        // 点遮罩空白处 = 关；点卡片本体不关（卡片是对话框，不是"点哪都关"的提示条）
        mask.MouseLeftButtonDown += (_, _) => Close();
        card.MouseLeftButtonDown += (_, e) => e.Handled = true;

        mask.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Close();
        };

        // 瞬时出现（与 UiDialog 同一条纪律：不做装饰动效，基础值就是可见）
        card.Opacity = 1;

        overlay.Children.Add(mask);
        mask.Focus();
        card.Loaded += (_, _) => ok.Focus();

        return completion.Task;
    }

    // ================================================================ 排版

    /// <summary>是不是"标题已经说过一遍"的那一行（只对第一块用，见 ShowAsync）。</summary>
    private static bool IsRedundantLead(NotesBlock b)
    {
        if (b.Kind != NotesBlockKind.Heading || b.Level != 2) return false;
        var text = string.Concat(b.Spans.Select(s => s.Text)).Trim();
        return text is "更新内容" or "更新日志" or "更新说明" or "Release Notes";
    }

    /// <summary>
    /// 把一到多节公告拼成一串块：每节只取「更新内容」那一段（见 <see cref="ReleaseNotes.Content"/>），
    /// 多版时在每节前面插一行 `0.2.0 · 11-29 发布` 当分节标题。
    ///
    /// 某版没写正文就整节跳过 —— 只有一行版本号、底下空着，比不显示更让人困惑。
    /// </summary>
    private static IReadOnlyList<NotesBlock> BuildBlocks(IReadOnlyList<NotesSection> sections)
    {
        var all = new List<NotesBlock>();
        var multi = sections.Count > 1;
        foreach (var s in sections)
        {
            var blocks = ReleaseNotes.Content(s.Notes);
            if (blocks.Count == 0) continue;
            if (multi && !string.IsNullOrWhiteSpace(s.Label))
                all.Add(new NotesBlock(NotesBlockKind.Heading, 2,
                    [new NotesSpan(NotesSpanKind.Text, s.Label!)]));
            all.AddRange(blocks);
        }
        return all;
    }

    private static void Fill(StackPanel host, IReadOnlyList<NotesBlock> blocks, MainWindow window)
    {
        var first = true;
        foreach (var b in blocks)
        {
            host.Children.Add(Place(Build(b, window), b, first));
            first = false;
        }
    }

    private static Thickness BlockMargin(NotesBlock b, bool first) => b.Kind switch
    {
        // 标题：二级（## 更新内容 / ## 下载）上边留一档，三级（### 新增…）紧跟其下
        NotesBlockKind.Heading => new Thickness(0, first ? 0 : b.Level <= 2 ? 16 : 10, 0, 6),
        NotesBlockKind.Code => new Thickness(0, first ? 0 : 8, 0, 8),
        _ => new Thickness(0, 0, 0, first ? 0 : 6),
    };

    private static FrameworkElement Place(FrameworkElement el, NotesBlock b, bool first)
    {
        el.Margin = BlockMargin(b, first);
        // 列表缩进按层级整体右移（一级 0 / 二级 14 / 三级 28）
        if (b.Kind == NotesBlockKind.Bullet && b.Level > 1)
            el.Margin = new Thickness(el.Margin.Left + (b.Level - 1) * 14,
                                     el.Margin.Top, el.Margin.Right, el.Margin.Bottom);
        return el;
    }

    private static FrameworkElement Build(NotesBlock b, MainWindow window)
    {
        switch (b.Kind)
        {
            case NotesBlockKind.Heading:
                // 一级几乎见不到（发布正文从 ## 起）；三级用强调色标出"新增 / 改进 / 修复"
                return Text(b, window,
                    size: b.Level switch { 1 => 15.5, 2 => 13.5, _ => 12.5 },
                    weight: FontWeights.SemiBold,
                    brush: b.Level <= 2 ? "TxtBrush" : "AccBrush",
                    lineFactor: 1.45);

            case NotesBlockKind.Bullet:
            {
                var grid = new Grid();
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var dot = new Ellipse
                {
                    Width = 3.5,
                    Height = 3.5,
                    VerticalAlignment = VerticalAlignment.Top,
                    // 3.5 的点对齐第一行字的中线（12.5 号字、行高 20 ⇒ 中线约 10）
                    Margin = new Thickness(0, 8, 0, 0),
                };
                dot.SetResourceReference(Shape.FillProperty, "DimBrush");
                grid.Children.Add(dot);

                var text = Text(b, window, 12.5, FontWeights.Medium, "DimBrush", 1.6);
                text.Margin = new Thickness(9, 0, 0, 0);
                Grid.SetColumn(text, 1);
                grid.Children.Add(text);
                return grid;
            }

            case NotesBlockKind.Code:
            {
                var code = new TextBlock
                {
                    FontFamily = MonoFont,
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap,
                    LineHeight = 18,
                };
                code.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
                foreach (var s in b.Spans) code.Inlines.Add(new Run(s.Text));

                var box = new Border
                {
                    Child = code,
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 8, 10, 8),
                };
                box.SetResourceReference(Border.BackgroundProperty, "Panel2Brush");
                box.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
                return box;
            }

            default:
                return Text(b, window, 12.5, FontWeights.Medium, "DimBrush", 1.6);
        }
    }

    private static TextBlock Text(NotesBlock b, MainWindow window,
                                  double size, FontWeight weight, string brush, double lineFactor)
    {
        var tb = new TextBlock
        {
            FontSize = size,
            FontWeight = weight,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = Math.Round(size * lineFactor, 1),
        };
        tb.SetResourceReference(TextBlock.ForegroundProperty, brush);

        foreach (var s in b.Spans)
        {
            switch (s.Kind)
            {
                case NotesSpanKind.Bold:
                {
                    // 「**短标题.** 一句话」这种版式：引导词提亮一档，正文仍是灰的
                    var run = new Run(s.Text) { FontWeight = FontWeights.SemiBold };
                    run.SetResourceReference(TextElement.ForegroundProperty, "TxtBrush");
                    tb.Inlines.Add(run);
                    break;
                }

                case NotesSpanKind.Code:
                    tb.Inlines.Add(new Run(s.Text) { FontFamily = MonoFont, FontSize = size - 0.5 });
                    break;

                case NotesSpanKind.Link when s.Url is { } url:
                {
                    var link = new Hyperlink(new Run(s.Text)) { Cursor = Cursors.Hand, ToolTip = url };
                    link.SetResourceReference(TextElement.ForegroundProperty, "AccBrush");
                    link.Click += (_, _) => Open(url);
                    tb.Inlines.Add(link);
                    break;
                }

                default:
                    tb.Inlines.Add(new Run(s.Text));
                    break;
            }
        }
        return tb;
    }

    // ================================================================ 外链

    private static bool IsHttps(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps;

    private static void Open(string url)
    {
        if (!IsHttps(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch
        {
            // 没有默认浏览器 / 被策略拦下：静默失败，用户仍能在发布页里自己找
        }
    }
}
