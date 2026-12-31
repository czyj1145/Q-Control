using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using ShapePath = System.Windows.Shapes.Path;

namespace QControl.App.Ui;

/// <summary>
/// 自绘的模态确认框 / 多选一。
///
/// 为什么不用 <c>MessageBox</c>：系统对话框是白底方角、还带自己的图标与任务栏项，
/// 跟这套无边框深色窗口放一起像两个程序；更重要的是它没法表达多选一
/// （显卡模式写完要问"立即重启 / 稍后重启"），也没法把警告段落排好。
///
/// 实现要点：
///   · 挂在窗口 <see cref="MainWindow.Overlay"/> 上（半透明遮罩 + 卡片），
///     遮罩吃点击 ⇒ 客观上就是模态；Esc = 取消。
///   · 返回 <see cref="Task"/>，调用方 <c>await</c> 即可 —— 绝不在这里跑嵌套消息循环
///     （那种写法会让"关窗口时对话框还挂着"变成退出路径上的死锁）。
///   · 拿不到承载窗口时**按取消处理**（宁可不动硬件，也不静默执行）。
/// </summary>
internal static class UiDialog
{
    /// <summary>
    /// 正文下面的一段醒目警告。排版见 <see cref="AppendWarning"/>：
    /// 淡底 + 左侧 3px 竖条 + 加粗标题，跟正文的灰字明确分开 ——
    /// 一段长警告混在正文里只会糊成一坨，谁也不会读（2026-11-07 的老排版就是这样）。
    /// </summary>
    /// <param name="Title">标题（一句话，别再带 ⚠ 前缀，竖条已经是信号了）。</param>
    /// <param name="Text">正文，可以用 \n 分行；一行说一件事。</param>
    public sealed record Warning(string Title, string Text);

    /// <summary>二选一确认。返回 false = 用户取消 / 没窗口可挂。</summary>
    /// <param name="warnings">正文之后逐段渲染的警告块（null / 空 = 不画）。</param>
    /// <param name="disclaimer">最后一段免责声明（11px 灰字，前面隔一条细线）。</param>
    /// <param name="requireCheck">
    /// 勾选门：给了文字就在免责声明下面摆一个勾选框，**没勾上主按钮是灰的**。
    /// 刻意不用"再弹一次确认"那种套路 —— 这道门的用途是让用户动手承认一件事
    /// （比如"我确认原厂控制台里有这一档"），文字警告点两下就过去了，勾选要真的读一遍。
    /// </param>
    public static async Task<bool> ConfirmAsync(
        FrameworkElement ctx,
        string title,
        string message,
        string okText = "继续",
        string cancelText = "取消",
        bool danger = false,
        IReadOnlyList<Warning>? warnings = null,
        string? disclaimer = null,
        string? requireCheck = null)
    {
        var picked = await ChooseAsync(ctx, title, message,
        [
            ("ok", okText, true, danger),
            ("cancel", cancelText, false, false),
        ], warnings, disclaimer, requireCheck);
        return picked == "ok";
    }

    /// <summary>
    /// 多选一。返回选中的 key，取消 / 无法显示返回 null。
    /// <paramref name="choices"/> 每项 = (key, 按钮文字, 是否主按钮, 是否危险色)。
    /// </summary>
    public static Task<string?> ChooseAsync(
        FrameworkElement ctx,
        string title,
        string message,
        IReadOnlyList<(string Key, string Label, bool Primary, bool Danger)> choices,
        IReadOnlyList<Warning>? warnings = null,
        string? disclaimer = null,
        string? requireCheck = null)
    {
        if (Window.GetWindow(ctx) is not MainWindow window)
        {
            // 没有可挂的窗口（例如 --ui-shot 截图路径）：一律当"用户取消"
            return Task.FromResult<string?>(null);
        }

        // 文案统一在入口翻：调用方传来的可能是后端拼好的整句，也可能是默认参数。
        title = Loc.T(title);
        message = Loc.T(message);
        choices = choices.Select(c => (c.Key, Loc.T(c.Label), c.Primary, c.Danger)).ToList();
        if (warnings is not null)
            warnings = warnings.Select(w => new Warning(Loc.T(w.Title), Loc.T(w.Text))).ToList();
        if (disclaimer is not null) disclaimer = Loc.T(disclaimer);
        if (requireCheck is not null) requireCheck = Loc.T(requireCheck);

        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        // ---- 卡片 ----
        var card = new Border { Style = (Style)window.FindResource("DialogCard") };

        var stack = new StackPanel();
        stack.Children.Add(new TextBlock
        {
            Text = title,
            Style = (Style)window.FindResource("DialogTitle"),
        });

        var gate = AppendBody(window, stack, message, warnings, disclaimer, requireCheck);

        // 长英文标签的三按钮会超过卡片内宽，StackPanel 只会被裁掉左边那颗；
        // WrapPanel 在放不下时自动换行，保证每颗按钮都完整可见。
        var buttons = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        // Finish 由下面的 Present 装好；按钮只可能在卡片上屏之后被点到，
        // 所以这里先占个位、不必担心点击时它还是 null。
        Action<string?>? finish = null;

        for (var i = 0; i < choices.Count; i++)
        {
            var choice = choices[i];
            var styleKey = choice.Primary ? "DialogPrimaryButton"
                : choice.Danger ? "MiniButtonDanger"
                : "DialogGhostButton";
            var button = new Button
            {
                Content = choice.Label,
                Style = (Style)window.FindResource(styleKey),
                Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0),
                IsDefault = choice.Primary,
                IsCancel = choice.Key == "cancel",
            };
            button.Click += (_, _) => finish?.Invoke(choice.Key);
            buttons.Children.Add(button);

            // 勾选门：没勾上主按钮就是灰的；勾/取消勾实时跟着开合
            if (choice.Primary && gate is not null)
            {
                button.IsEnabled = gate.IsChecked == true;
                gate.Checked += (_, _) => button.IsEnabled = true;
                gate.Unchecked += (_, _) => button.IsEnabled = false;
            }

            // 默认焦点：有勾选门就先给勾选框（要用户真的读一遍），否则给主按钮
            if (choice.Primary)
            {
                var first = gate ?? (UIElement)button;
                card.Loaded += (_, _) => first.Focus();
            }
        }

        stack.Children.Add(buttons);
        card.Child = stack;

        finish = Present(window, card, completion);
        return completion.Task;
    }

    /// <summary>
    /// 铺遮罩、挂卡片、收 Esc，返回"结束这次询问"的委托。
    /// 所有叠层对话框共用这一条路：遮罩吃点击 ⇒ 客观上就是模态；Esc = 取消。
    /// </summary>
    private static Action<string?> Present(
        MainWindow window, Border card, TaskCompletionSource<string?> completion)
    {
        var overlay = window.Overlay;
        var mask = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)),
            Focusable = true,       // 收 Esc
        };

        void Finish(string? key)
        {
            overlay.Children.Remove(mask);
            completion.TrySetResult(key);
        }

        mask.Children.Add(card);
        mask.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            Finish(null);
        };

        // 对话框**瞬时出现**：2026-10-28 删掉全部装饰动效，原来那条 120ms 卡片淡入
        // 一并去掉（遮罩本来就没动画 —— 铺满整窗做透明度动画等于每帧重画整窗）。
        // ⚠️ 卡片基础值必须是 1：以后谁要加动画，也别再回到"基础值 0 + 动画淡入"，
        //    动画一旦被 BeginAnimation(null) 撤掉，留下的就是一张看不见的对话框。
        card.Opacity = 1;

        overlay.Children.Add(mask);
        mask.Focus();
        return Finish;
    }

    /// <summary>
    /// 安装器写回的结果卡（软件内静默更新 / 手动安装包覆盖安装共用）。
    /// 不是"又一颗确定框"：这一条是"刚才那次安装到底成没成"的唯一答复，
    /// 所以做成状态卡 —— 徽章给结论、版本号给证据、正文只留一句要紧的话。
    /// </summary>
    /// <param name="ok">版本对上了才算成功，不能拿交接标记里的目标版本当既成事实。</param>
    /// <param name="current">当前实际版本：成功时就是新版本，失败时如实报出旧版本。</param>
    /// <param name="askStar">只在装成功时请求 Star；失败时别趁机要赞。</param>
    public static Task<string?> UpdateResultAsync(
        FrameworkElement ctx, bool ok, string current, string? error, bool askStar = false)
    {
        if (Window.GetWindow(ctx) is not MainWindow window)
            return Task.FromResult<string?>(null);

        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var card = new Border
        {
            Style = (Style)window.FindResource("DialogCard"),
            Padding = new Thickness(22, 20, 22, 18),
        };
        var stack = new StackPanel();

        // ---- 头：状态徽章 + 结论 + 版本号 ----
        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var badge = new Border
        {
            Width = 42,
            Height = 42,
            CornerRadius = new CornerRadius(UiTheme.Rounded ? 10 : 0),
            Background = (Brush)window.FindResource(ok ? "OkSoftBrush" : "HotSoftBrush"),
            Child = new ShapePath
            {
                Data = ok ? Icons.Check : Icons.Alert,
                Width = 20,
                Height = 20,
                Stretch = Stretch.Uniform,
                Stroke = (Brush)window.FindResource(ok ? "OkBrush" : "HotBrush"),
                StrokeThickness = 2.1,
                StrokeLineJoin = PenLineJoin.Round,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 14, 0),
        };
        Grid.SetColumn(badge, 0);
        head.Children.Add(badge);

        var headline = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 1, 0, 0),
        };
        headline.Children.Add(new TextBlock
        {
            Text = ok ? Loc.T("更新完成") : Loc.T("这次没装上"),
            Style = (Style)window.FindResource("DialogTitle"),
            FontSize = 16,
        });
        headline.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 8, 0, 0),
            Children =
            {
                new Border
                {
                    Background = (Brush)window.FindResource("Panel2Brush"),
                    BorderBrush = (Brush)window.FindResource(ok ? "OkBrush" : "HotBrush"),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(UiTheme.Rounded ? 10 : 0),
                    Padding = new Thickness(7, 2, 7, 3),
                    Child = new TextBlock
                    {
                        Text = "v" + current.TrimStart('v', 'V'),
                        FontSize = 11.5,
                        FontWeight = FontWeights.SemiBold,
                        Foreground = (Brush)window.FindResource(ok ? "OkBrush" : "HotBrush"),
                    },
                },
                new TextBlock
                {
                    Text = ok ? Loc.T("已是最新版本") : Loc.T("当前版本仍在运行"),
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(10, 0, 0, 0),
                    Foreground = (Brush)window.FindResource("DimBrush"),
                },
            },
        });
        Grid.SetColumn(headline, 1);
        head.Children.Add(headline);
        stack.Children.Add(head);

        // ---- 分隔 + 一句话正文 ----
        stack.Children.Add(new Border
        {
            Height = 1,
            Background = (Brush)window.FindResource("LineBrush"),
            Margin = new Thickness(0, 18, 0, 0),
        });
        var wantStar = ok && askStar;
        var body = wantStar
            ? Loc.T("给个Star吧！你的支持是我坚持下去的动力。")
            : ok
              ? Loc.T("控制中心已载入新版本，设置和配置都保持原样。")
              : (string.IsNullOrWhiteSpace(error) ? "" : error.Trim() + "\n")
                + Loc.T("可以稍后在「关于 › 检查更新」里重试。");
        stack.Children.Add(new TextBlock
        {
            Text = body,
            Style = (Style)window.FindResource("DialogBody"),
            Margin = new Thickness(0, 13, 0, 0),
        });

        // ---- 按钮：成功时多一颗 ghost 的「给个 Star」，「知道了」仍是默认 ----
        // Finish 由下面的 Present 装好；按钮只可能在卡片上屏之后被点到。
        Action<string?>? finish = null;
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 20, 0, 0),
        };
        if (wantStar)
        {
            var star = new Button
            {
                Style = (Style)window.FindResource("DialogGhostButton"),
                Margin = new Thickness(0, 0, 8, 0),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        UiKit.Icon(Icons.Star, 13, 1.7),
                        new TextBlock
                        {
                            Text = Loc.T("给个 Star"),
                            Margin = new Thickness(6, 0, 0, 0),
                            Foreground = (Brush)window.FindResource("TxtBrush"),
                        },
                    },
                },
            };
            buttons.Children.Add(star);
            star.Click += (_, _) => finish?.Invoke("star");
        }

        var button = new Button
        {
            Content = Loc.T("知道了"),
            Style = (Style)window.FindResource("DialogPrimaryButton"),
            IsDefault = true,
        };
        buttons.Children.Add(button);
        card.Loaded += (_, _) => button.Focus();
        stack.Children.Add(buttons);

        card.Child = stack;
        finish = Present(window, card, completion);
        button.Click += (_, _) => finish?.Invoke("ok");
        return completion.Task;
    }

    // ---------------------------------------------------------------- 正文排版

    /// <summary>
    /// 正文 = 灰字段落 → 若干警告块 → 免责声明 → 勾选门（可选）。
    /// ⚠️ 卡片正文只有 440 − 20×2 = 400px（一行 ~30 个汉字），所以每段都得"一行说一件事"；
    ///    这里只负责段间距与视觉层级，救不了一段糊在一起的文字。
    /// </summary>
    /// <returns>勾选门那颗勾选框（没有就 null），调用方用它控制主按钮开合。</returns>
    private static CheckBox? AppendBody(
        MainWindow window, StackPanel stack, string message,
        IReadOnlyList<Warning>? warnings, string? disclaimer, string? requireCheck)
    {
        var gate = string.IsNullOrWhiteSpace(requireCheck) ? null : requireCheck;
        var hasExtra = warnings is { Count: > 0 }
                       || !string.IsNullOrWhiteSpace(disclaimer)
                       || gate is not null;

        var body = new TextBlock
        {
            Text = message,
            Style = (Style)window.FindResource("DialogBody"),
        };
        // 后面还有块时收掉 DialogBody 自带的 18px 下边距：间距交给各块自己定，
        // 否则警告块头顶会多出一段空白，看着像漏画了一段。
        if (hasExtra) body.Margin = new Thickness(0, 10, 0, 0);
        stack.Children.Add(body);

        if (warnings is { Count: > 0 })
        {
            for (var i = 0; i < warnings.Count; i++)
            {
                // 最后一块后面还有东西（免责声明 / 勾选门）就贴 0，否则留 18 再接按钮 ——
                // 跟 DialogBody 原本的下边距一致，别让按钮贴着警告块。
                var last = i == warnings.Count - 1;
                var more = !string.IsNullOrWhiteSpace(disclaimer) || gate is not null;
                AppendWarning(window, stack, warnings[i], last && !more ? 18 : 0);
            }
        }

        if (!string.IsNullOrWhiteSpace(disclaimer))
            AppendDisclaimer(window, stack, disclaimer!, bottomMargin: gate is null ? 18 : 0);

        if (gate is null) return null;

        // 勾选门：字号跟正文一致、行高放宽一点（这一段是要被读的），勾选框在左边
        var check = new CheckBox
        {
            Style = (Style)window.FindResource("DialogCheck"),
            Content = new TextBlock
            {
                Text = gate,
                FontSize = 12.5,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)window.FindResource("TxtBrush"),
            },
            Margin = new Thickness(0, 14, 0, 18),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        stack.Children.Add(check);
        return check;
    }

    /// <summary>
    /// 一块警告：淡底圆角 + 左侧 3px 竖条 + 加粗标题 + 正文。
    /// 底色用 WarnSoftBrush（8% 填充），**不**给整圈描边 —— 圆角描边在深色底上会画出
    /// 一张"红框表格"，比警告本身还抢眼。
    /// </summary>
    private static void AppendWarning(MainWindow window, StackPanel stack, Warning warning, double bottomMargin = 0)
    {
        var content = new StackPanel();

        if (!string.IsNullOrWhiteSpace(warning.Title))
        {
            content.Children.Add(new TextBlock
            {
                Text = warning.Title,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                LineHeight = 19,
                TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)window.FindResource("WarnBrush"),
            });
        }

        content.Children.Add(new TextBlock
        {
            Text = warning.Text,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            LineHeight = 20,
            TextWrapping = TextWrapping.Wrap,
            // 正文用主字色而不是警告色：整段橙字读完眼睛疼，橙只用来标记"这整块是警告"
            Foreground = (Brush)window.FindResource("TxtBrush"),
            Margin = string.IsNullOrWhiteSpace(warning.Title) ? new Thickness(0) : new Thickness(0, 3, 0, 0),
        });

        var bar = new Border
        {
            Width = 3,
            CornerRadius = new CornerRadius(UiTheme.Rounded ? 10 : 0),
            Background = (Brush)window.FindResource("WarnBrush"),
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(bar, 0);
        Grid.SetColumn(content, 1);
        content.Margin = new Thickness(11, 0, 0, 0);
        if (UiTheme.Rounded) bar.Visibility = Visibility.Hidden;
        grid.Children.Add(bar);
        grid.Children.Add(content);

        stack.Children.Add(new Border
        {
            Background = (Brush)window.FindResource("WarnSoftBrush"),
            CornerRadius = new CornerRadius(UiTheme.Rounded ? 10 : 0),
            Padding = new Thickness(12, 10, 13, 11),
            Margin = new Thickness(0, 12, 0, bottomMargin),
            Child = grid,
        });
    }

    /// <summary>
    /// 免责声明：一条细线隔开 + 11px 灰字。刻意比正文小一号、且只有"免责声明"四个字加重 ——
    /// 它是"看过了就好"的那一段，不能跟警告抢注意力。
    /// </summary>
    private static void AppendDisclaimer(MainWindow window, StackPanel stack, string text,
                                         double bottomMargin = 18)
    {
        stack.Children.Add(new Border
        {
            Height = 1,
            Background = (Brush)window.FindResource("LineBrush"),
            Margin = new Thickness(0, 14, 0, 0),
        });

        var block = new TextBlock
        {
            FontSize = 11,
            LineHeight = 17,
            TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)window.FindResource("DimBrush"),
            Margin = new Thickness(0, 10, 0, bottomMargin),
        };
        block.Inlines.Add(new Run(Loc.T("免责声明  "))
        {
            FontWeight = FontWeights.SemiBold,
            Foreground = (Brush)window.FindResource("TxtBrush"),
        });
        block.Inlines.Add(new Run(text));
        stack.Children.Add(block);
    }
}
