using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using QControl.App.Http;
using QControl.App.Http.Contract;
using QControl.App.Ui.Controls;
using QControl.App.Ui.Views;
using QControl.Core.Automation;

namespace QControl.App.Ui;

/// <summary>
/// 「自动化规则」弹窗（设置页 › 自动化 › 管理规则…）。
///
/// 沿用 <see cref="UiDialog"/> / <see cref="ReleaseNotesDialog"/> 的叠层做法：挂在主窗口
/// Overlay 上（半透明遮罩 + DialogCard），Esc / 点遮罩关闭，不跑嵌套消息循环。
/// 样式全部取自 Theme.xaml（console 主题下为方角、细线分隔），行布局复用
/// <see cref="UiKit.MakeSetRow"/>，与设置页是同一套观感。
///
/// 两条纪律与设置页一致：
///   · 开关点击不改本地状态，写完以 POST 回包（后端真值）重画 —— 失败时界面不会停在假状态；
///   · 规则在弹窗里只是草稿：点「保存规则」才提交，本地先校验一遍，后端拒绝的原因也显示在表单里。
/// </summary>
internal sealed class AutomationDialog
{
    private readonly LocalApi _api;
    private readonly MainWindow _window;
    private readonly bool _openEditor;
    private readonly Grid _mask;
    private readonly Border _card;
    private readonly StackPanel _root;
    private readonly TaskCompletionSource _done = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private AutomationDto? _state;
    private List<AutomationDraft> _drafts = [];
    /// <summary>可选电源计划（打开弹窗时读一次；powercfg 要起进程，放后台）。</summary>
    private List<(string Guid, string Name)> _plans = [];
    /// <summary>CPU 配置键 → 显示名（用户改过名就用改过的；读不到退回「配置 1/2/3」）。</summary>
    private Dictionary<string, string> _cpuNames = new(StringComparer.Ordinal);
    private bool _loading = true;
    private bool _busy;
    private bool _closed;
    private string? _error;
    private int _loadSeq;

    /// <summary>-1 = 规则列表；否则为正在编辑的下标（等于 _drafts.Count 表示新增）。</summary>
    private int _editing = -1;
    private AutomationDraft? _editingDraft;

    private AutomationDialog(MainWindow window, LocalApi api, bool openEditor)
    {
        _window = window;
        _api = api;
        _openEditor = openEditor;

        _mask = new Grid
        {
            Background = new SolidColorBrush(Color.FromArgb(0x99, 0, 0, 0)),
            Focusable = true,          // 收 Esc
        };
        _card = new Border
        {
            Style = Style("DialogCard"),
            MaxWidth = 640,
            MinWidth = 520,
            Padding = new Thickness(22, 18, 22, 18),
        };
        _root = new StackPanel();
        _card.Child = _root;
        _mask.Children.Add(_card);

        // 点遮罩空白处：列表里 = 关闭；编辑中 = 退回列表（别让一次误点把刚填的表单丢掉）
        _mask.MouseLeftButtonDown += (_, _) =>
        {
            if (_busy) return;
            if (_editing >= 0) BackToList();
            else Close();
        };
        _card.MouseLeftButtonDown += (_, e) => e.Handled = true;
        _mask.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            e.Handled = true;
            if (_busy) return;
            if (_editing >= 0) BackToList();
            else Close();
        };
    }

    /// <summary>打开弹窗。<paramref name="openEditor"/> 只给截图用：直接进第一条规则的编辑表单。</summary>
    public static Task ShowAsync(FrameworkElement ctx, LocalApi api, bool openEditor = false)
        => Window.GetWindow(ctx) is MainWindow window
            ? new AutomationDialog(window, api, openEditor).RunAsync()
            : Task.CompletedTask;

    private async Task RunAsync()
    {
        _window.Overlay.Children.Add(_mask);
        _mask.Focus();
        Render();
        await LoadAsync();
        await _done.Task;
    }

    private async Task LoadAsync()
    {
        var seq = Interlocked.Increment(ref _loadSeq);
        AutomationDto? state = null;
        var plans = new List<(string Guid, string Name)>();
        var cpuNames = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            await Task.Run(() =>
            {
                state = _api.Automation();
                // 电源计划列表（powercfg /list，起进程）与 CPU 配置名：读不到就退回默认，
                // 不影响弹窗打开 —— 下拉里仍能选已有值。
                try
                {
                    if (_api.Plans() is { Plans: { } list })
                        foreach (var p in list)
                        {
                            if (string.IsNullOrWhiteSpace(p.Guid)) continue;
                            var guid = p.Guid!.Trim();
                            plans.Add((guid, string.IsNullOrWhiteSpace(p.Name) ? guid : p.Name!.Trim()));
                        }
                }
                catch { /* 计划列表读不到：下拉里只有「不改变」与规则里已有的值 */ }

                try
                {
                    if (_api.CpuPower() is { Configs: JsonObject cfgs })
                        foreach (var key in AppState.CpuConfigKeys)
                            if (cfgs[key] is JsonObject o && o["name"] is JsonValue nv
                                && nv.TryGetValue<string>(out var n) && !string.IsNullOrWhiteSpace(n))
                                cpuNames[key] = n.Trim();
                }
                catch { /* 读不到就用「配置 1/2/3」默认名 */ }
            });
        }
        catch { /* 读不到就按失败态画，允许重试 */ }

        await OnUiAsync(() =>
        {
            if (_closed || seq != _loadSeq) return;
            _state = state;
            _plans = plans;
            _cpuNames = cpuNames;
            _drafts = state?.Rules?.Select(AutomationDraft.From).ToList() ?? [];
            _loading = false;
            if (_openEditor && _drafts.Count > 0)
            {
                _editing = 0;
                _editingDraft = _drafts[0].Clone();
            }
            Render();
        });
    }

    /// <summary>
    /// 显式回到界面线程：不依赖调用时已装好 <see cref="System.Threading.SynchronizationContext"/>
    /// （截图 / 自检路径在 Dispatcher.Run 之前就打开弹窗，那时捕获不到同步上下文）。
    /// </summary>
    private Task OnUiAsync(Action action)
        => _window.Dispatcher.CheckAccess() ? Run(action) : _window.Dispatcher.InvokeAsync(action).Task;

    private Task<T> OnUiAsync<T>(Func<T> work)
        => _window.Dispatcher.CheckAccess() ? Task.FromResult(work()) : _window.Dispatcher.InvokeAsync(work).Task;

    private static Task Run(Action action)
    {
        action();
        return Task.CompletedTask;
    }

    private void Close()
    {
        if (_closed) return;
        _closed = true;
        _window.Overlay.Children.Remove(_mask);
        _done.TrySetResult();
    }

    private void BackToList()
    {
        _editing = -1;
        _editingDraft = null;
        _error = null;
        Render();
    }

    // ================================================================ 渲染

    private Style Style(string key) => (Style)_window.FindResource(key);

    private TextBlock Note(string text, bool warn = false)
    {
        var block = new TextBlock
        {
            Text = text,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Margin = new Thickness(0, 6, 0, 5),
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, warn ? "WarnBrush" : "DimBrush");
        return block;
    }

    private StackPanel Footer(params FrameworkElement[] buttons)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 14, 0, 0),
        };
        for (var i = 0; i < buttons.Length; i++)
        {
            buttons[i].Margin = new Thickness(i == 0 ? 0 : 8, 0, 0, 0);
            panel.Children.Add(buttons[i]);
        }
        return panel;
    }

    private Button Button(string text, string style, Action click)
    {
        var button = new Button { Content = text, Style = Style(style) };
        button.Click += (_, _) => click();
        return button;
    }

    private void Render()
    {
        if (_closed) return;
        _root.Children.Clear();
        var editing = _editing >= 0 && _editingDraft is not null;

        _root.Children.Add(new TextBlock
        {
            Text = Loc.T(editing ? (_editing < _drafts.Count ? "编辑规则" : "新增规则") : "自动化规则"),
            Style = Style("DialogTitle"),
        });
        _root.Children.Add(new TextBlock
        {
            Text = editing
                ? Loc.T("条件同时满足才会触发；动作至少设置一项。")
                : Loc.T("按电源、电量、温度、进程和前台窗口条件自动切换性能模式、亮度、CPU 配置、电源计划或风扇曲线。"),
            Style = Style("DialogBody"),
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
        });
        var rule = new Border { Height = 1, Margin = new Thickness(0, 12, 0, 0) };
        rule.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        _root.Children.Add(rule);

        if (editing) BuildEditor();
        else BuildList();

        // 列表视图把焦点收回遮罩，Esc / 点遮罩随时可用（删规则确认框关掉后焦点会丢）；
        // 编辑视图里焦点交给名称框（见 BuildEditor），不在这里抢。
        if (!editing) _mask.Focus();
    }

    private void BuildList()
    {
        if (_loading)
        {
            _root.Children.Add(Note(Loc.T("读取中…")));
            _root.Children.Add(Footer(Button(Loc.T("完成"), "DialogPrimaryButton", Close)));
            return;
        }

        if (_state is null)
        {
            _root.Children.Add(Note(Loc.T("读取失败：后端可能还没就绪"), warn: true));
            var retry = Button(Loc.T("重试"), "DialogGhostButton", () =>
            {
                _loading = true;
                _state = null;
                Render();
                _ = LoadAsync();
            });
            var close = Button(Loc.T("关闭窗口"), "DialogPrimaryButton", Close);
            _root.Children.Add(Footer(retry, close));
            return;
        }

        // ---- 总开关 ----
        var master = new SwitchButton { Style = Style("SwitchButton"), IsOn = _state.Enabled == true };
        master.Click += async (_, _) => await ToggleMasterAsync(!master.IsOn);
        _root.Children.Add(UiKit.MakeSetRow(_window, Icons.Auto, Loc.T("启用自动化"),
            Loc.T("关闭后所有规则暂停；已按规则改过的模式、亮度等会按「退出时恢复」还原"), master).Root);

        // ---- 运行态 ----
        var active = _drafts.FirstOrDefault(r => r.Id == _state.ActiveRuleId);
        var bits = new List<string>
        {
            active is not null ? Loc.T($"正在生效：{active.Name}") : Loc.T("当前没有生效的规则"),
        };
        if (!string.IsNullOrWhiteSpace(_state.LastEvent)) bits.Add(Loc.T($"最近事件：{_state.LastEvent}"));
        var status = Note(string.Join(" · ", bits));
        status.FontSize = 12;
        status.Margin = new Thickness(0, 8, 0, 6);
        _root.Children.Add(status);
        if (!string.IsNullOrWhiteSpace(_state.LastError))
            _root.Children.Add(Note(Loc.T($"上次失败：{_state.LastError}"), warn: true));

        // ---- 优先级说明 + 规则列表 ----
        var priority = Note(Loc.T("规则按从上到下顺序匹配，第一条满足条件的生效；越靠上优先级越高，可用 ↑ / ↓ 调整顺序。"));
        priority.FontSize = 12;
        priority.Margin = new Thickness(0, 2, 0, 2);
        _root.Children.Add(priority);

        var list = new StackPanel();
        if (_drafts.Count == 0)
        {
            var head = Note(Loc.T("还没有规则"));
            head.Margin = new Thickness(0, 0, 0, 4);
            head.SetResourceReference(TextBlock.ForegroundProperty, "TxtBrush");
            var hint = new TextBlock
            {
                Text = Loc.T("点击「新增规则」添加一条：满足条件时自动切换性能模式、亮度或其它设置。"),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
            var empty = new Border
            {
                Padding = new Thickness(12, 12, 12, 12),
                Margin = new Thickness(0, 4, 0, 4),
                Child = new StackPanel { Children = { head, hint } },
            };
            empty.SetResourceReference(Border.CornerRadiusProperty, "ControlRadius");
            empty.SetResourceReference(Border.BackgroundProperty, "Panel2Brush");
            list.Children.Add(empty);
        }
        else
        {
            for (var i = 0; i < _drafts.Count; i++)
            {
                var index = i;
                var draft = _drafts[i];
                var toggle = new SwitchButton
                {
                    Style = Style("SwitchButton"),
                    IsOn = draft.Enabled,
                    ToolTip = Loc.T("启用这条规则"),
                };
                toggle.Click += async (_, _) => await ToggleRuleAsync(index, !toggle.IsOn);
                System.Windows.Automation.AutomationProperties.SetName(toggle, Loc.T("启用这条规则") + " · " + draft.Name);
                var up = Button("↑", "MiniButton", () => _ = MoveAsync(index, -1));
                up.IsEnabled = i > 0;
                up.Focusable = true;
                up.ToolTip = Loc.T("上移（提高优先级）");
                var down = Button("↓", "MiniButton", () => _ = MoveAsync(index, +1));
                down.IsEnabled = i < _drafts.Count - 1;
                down.Focusable = true;
                down.ToolTip = Loc.T("下移（降低优先级）");
                System.Windows.Automation.AutomationProperties.SetName(up, Loc.T("上移") + " · " + draft.Name);
                System.Windows.Automation.AutomationProperties.SetName(down, Loc.T("下移") + " · " + draft.Name);
                var edit = Button(Loc.T("编辑"), "MiniButton", () =>
                {
                    _editing = index;
                    _editingDraft = _drafts[index].Clone();
                    _error = null;
                    Render();
                });
                var del = Button(Loc.T("删除"), "MiniButtonDanger", () => _ = DeleteAsync(index));
                var tools = ConsoleLayout.Inline(toggle, up, down, edit, del);

                var summary = (draft.Id == _state.ActiveRuleId ? Loc.T("生效中") + " · " : "")
                              + draft.Describe(PlanName, CpuName);
                var row = UiKit.MakeSetRowFull(_window, null, $"{i + 1}. {draft.Name}", summary, tools);
                System.Windows.Automation.AutomationProperties.SetName(row.Root, Loc.T($"优先级 {i + 1}") + " · " + draft.Name);
                list.Children.Add(row.Root);
            }
        }

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Margin = new Thickness(0, 6, 0, 0),
            MaxHeight = Math.Clamp(_window.ActualHeight > 0 ? _window.ActualHeight * 0.42 : 260, 160, 340),
            Content = list,
        };
        _root.Children.Add(scroll);

        var add = new Button
        {
            Content = Loc.T("新增规则"),
            Style = Style("MiniButton"),
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 0),
        };
        add.Click += (_, _) =>
        {
            _editing = _drafts.Count;
            _editingDraft = AutomationDraft.New(_drafts);
            _error = null;
            Render();
        };
        _root.Children.Add(add);

        if (_error is { Length: > 0 }) _root.Children.Add(Note(_error, warn: true));

        _root.Children.Add(Footer(Button(Loc.T("完成"), "DialogPrimaryButton", Close)));
    }

    private TextBox Input(string text, double width)
    {
        var box = new TextBox
        {
            Text = text,
            Style = Style("PointInput"),
            Width = width,
            Height = 30,
            FontSize = 13,
            Padding = new Thickness(8, 3, 8, 3),
            TextAlignment = TextAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center,
        };
        return box;
    }

    private TextBox NumberInput(string text, double width)
    {
        var box = Input(text, width);
        box.TextAlignment = TextAlignment.Right;
        box.MaxLength = 8;
        return box;
    }

    private TextBlock SectionTitle(string text)
    {
        var block = new TextBlock
        {
            Text = Loc.T(text),
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 12, 0, 4),
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TxtBrush");
        return block;
    }

    private TextBlock Hint(string text)
    {
        var block = new TextBlock
        {
            Text = Loc.T(text),
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 4),
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
        return block;
    }

    private TextBlock Unit(string text)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 13,
            Margin = new Thickness(2, 0, 4, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
        return block;
    }

    private static bool TryNum(string raw, bool integer, out double? value, out string? error)
    {
        var s = raw.Trim();
        if (s.Length == 0) { value = null; error = null; return true; }
        if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d)
            || !double.IsFinite(d) || (integer && (d != Math.Round(d) || d < int.MinValue || d > int.MaxValue)))
        {
            value = null;
            error = Loc.T(integer ? "请输入有效整数" : "请输入有效数字");
            return false;
        }
        value = d;
        error = null;
        return true;
    }

    internal enum NumericField { BatteryMin, BatteryMax, CpuTemp, GpuTemp, Hold }

    // 全部解析成功后才更新草稿。格式错误不能让下一次保存把原条件当作留空。
    internal static (NumericField Field, string Error)? ReadConditions(AutomationDraft draft,
        string min, string max, string cpu, string gpu, string hold)
    {
        if (!TryNum(min, true, out var bmin, out var error)) return (NumericField.BatteryMin, error!);
        if (!TryNum(max, true, out var bmax, out error)) return (NumericField.BatteryMax, error!);
        if (!TryNum(cpu, false, out var cto, out error)) return (NumericField.CpuTemp, error!);
        if (!TryNum(gpu, false, out var gto, out error)) return (NumericField.GpuTemp, error!);
        if (!TryNum(hold, true, out var ths, out error)) return (NumericField.Hold, error!);
        draft.BatteryMin = (int?)bmin;
        draft.BatteryMax = (int?)bmax;
        draft.CpuTempOver = cto is { } ct ? Math.Round(ct, 1) : null;
        draft.GpuTempOver = gto is { } gt ? Math.Round(gt, 1) : null;
        draft.TempHoldS = (int?)ths;
        return null;
    }

    private ComboBox Combo(IReadOnlyList<(string Key, string Label)> items, string selected)
    {
        var combo = new ComboBox { Style = Style("Select"), MinWidth = 132 };
        foreach (var (key, label) in items)
            combo.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        foreach (var item in combo.Items.OfType<ComboBoxItem>())
        {
            if ((string?)item.Tag != selected) continue;
            combo.SelectedItem = item;
            break;
        }
        return combo;
    }

    private string? PlanName(string guid)
        => _plans.FirstOrDefault(p => string.Equals(p.Guid, guid, StringComparison.OrdinalIgnoreCase)).Name;

    private string? CpuName(string key)
        => _cpuNames.TryGetValue(key, out var name) ? name : null;
    private void BuildEditor()
    {
        var draft = _editingDraft!;
        var form = new StackPanel { Margin = new Thickness(0, 4, 6, 0) };
        var ctl = new EditorControls();
        AddNameAndTriggerRows(form, ctl, draft);
        AddActionRows(form, ctl, draft);
        AddExitRows(form, ctl, draft);

        // 表单可滚动：动作多了以后小屏窗口里不能把底部的保存按钮顶出窗口
        var formScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Focusable = false,
            Margin = new Thickness(0, 0, 0, 0),
            MaxHeight = Math.Clamp(_window.ActualHeight > 0 ? _window.ActualHeight - 250 : 480, 200, 640),
            Content = form,
        };
        _root.Children.Add(formScroll);

        var warning = Note("", warn: true);
        warning.Visibility = Visibility.Collapsed;
        _root.Children.Add(warning);
        void ShowError(string message, TextBox? box = null)
        {
            warning.Text = message;
            warning.Visibility = Visibility.Visible;
            if (box is null) return;
            box.Focus();
            box.SelectAll();
            box.BringIntoView();
        }

        var save = new Button { Content = Loc.T("保存规则"), Style = Style("DialogPrimaryButton"), IsDefault = true };
        save.Click += async (_, _) =>
        {
            if (_busy) return;
            draft.Name = ctl.Name.Text.Trim();
            draft.Ac = (ctl.Ac.SelectedItem as ComboBoxItem)?.Tag as string ?? "any";
            draft.Processes = AutomationDraft.SplitProcesses(ctl.Proc.Text);
            draft.Foreground = AutomationDraft.SplitProcesses(ctl.Fg.Text);
            draft.Mode = (ctl.Mode.SelectedItem as ComboBoxItem)?.Tag as string is { Length: > 0 } m ? m : null;
            draft.CpuConfig = (ctl.Cpu.SelectedItem as ComboBoxItem)?.Tag as string is { Length: > 0 } c ? c : null;
            draft.PowerPlan = (ctl.Plan.SelectedItem as ComboBoxItem)?.Tag as string is { Length: > 0 } p
                ? AutomationDraft.NormalizeGuid(p) : null;
            draft.FanProfile = (ctl.Fan.SelectedItem as ComboBoxItem)?.Tag as string is { Length: > 0 } f ? f : null;

            if (ReadConditions(draft, ctl.BatteryMin.Text, ctl.BatteryMax.Text, ctl.CpuTemp.Text,
                    ctl.GpuTemp.Text, ctl.Hold.Text) is { } failure)
            {
                var box = failure.Field switch
                {
                    NumericField.BatteryMin => ctl.BatteryMin,
                    NumericField.BatteryMax => ctl.BatteryMax,
                    NumericField.CpuTemp => ctl.CpuTemp,
                    NumericField.GpuTemp => ctl.GpuTemp,
                    _ => ctl.Hold,
                };
                ShowError(System.Windows.Automation.AutomationProperties.GetName(box) + " · " + failure.Error, box);
                return;
            }
            draft.Restore = ctl.Restore.IsOn;

            if (draft.Validate() is { } invalid)
            {
                ShowError(invalid, draft.Name.Length == 0 ? ctl.Name : null);
                return;
            }

            var next = _drafts.Select(r => r.Clone()).ToList();
            if (_editing < next.Count) next[_editing] = draft.Clone();
            else next.Add(draft.Clone());

            if (!await SaveConfigAsync(_state?.Enabled == true, next))
            {
                ShowError(_error ?? Loc.T("保存失败"));
                return;
            }
            BackToList();
        };
        _root.Children.Add(Footer(Button(Loc.T("返回"), "DialogGhostButton", BackToList), save));
    }

    /// <summary>规则编辑表单里的控件引用，保存时统一回读。</summary>
    private sealed class EditorControls
    {
        public TextBox Name = null!, Proc = null!, Fg = null!;
        public TextBox BatteryMin = null!, BatteryMax = null!, CpuTemp = null!, GpuTemp = null!, Hold = null!;
        public ComboBox Ac = null!, Mode = null!, Cpu = null!, Plan = null!, Fan = null!;
        public SwitchButton Bright = null!, Restore = null!;
        public Slider BrightSlider = null!;
        public TextBlock BrightValue = null!;
    }

    private void AddNameAndTriggerRows(StackPanel form, EditorControls ctl, AutomationDraft draft)
    {
        void Row(FrameworkElement row) => form.Children.Add(row);
        // ---- 名称 ----
        var nameBox = Input(draft.Name, 220);
        nameBox.MaxLength = 80;
        nameBox.Loaded += (_, _) => nameBox.Focus();
        System.Windows.Automation.AutomationProperties.SetName(nameBox, Loc.T("名称"));
        Row(UiKit.MakeSetRow(_window, Icons.Sliders, Loc.T("名称"),
            Loc.T("给这条规则起个名字"), nameBox).Root);

        // ---- 触发条件 ----
        Row(SectionTitle("触发条件"));
        Row(Hint("以下条件同时满足才会触发；留空表示不限"));

        // ---- 电源条件 ----
        var acCombo = Combo(
        [
            ("any", Loc.T("任意电源")),
            ("plugged", Loc.T("仅插电")),
            ("unplugged", Loc.T("仅电池")),
        ], draft.Ac);
        System.Windows.Automation.AutomationProperties.SetName(acCombo, Loc.T("电源条件"));
        Row(UiKit.MakeSetRow(_window, Icons.Power, Loc.T("电源条件"),
            Loc.T("插电 / 电池决定这条规则什么时候适用"), acCombo).Root);

        // ---- 电池电量区间 ----
        var batteryMinBox = NumberInput(draft.BatteryMin?.ToString(CultureInfo.InvariantCulture) ?? "", 56);
        var batteryMaxBox = NumberInput(draft.BatteryMax?.ToString(CultureInfo.InvariantCulture) ?? "", 56);
        System.Windows.Automation.AutomationProperties.SetName(batteryMinBox, Loc.T("电量下限"));
        System.Windows.Automation.AutomationProperties.SetName(batteryMaxBox, Loc.T("电量上限"));
        Row(UiKit.MakeSetRow(_window, Icons.Battery, Loc.T("电池电量区间"),
            Loc.T("例如 20 ~ 80，含端点；留空不限，读不到电量时不触发"),
            ConsoleLayout.Inline(batteryMinBox, Unit(" ~ "), batteryMaxBox, Unit("%"))).Root);

        // ---- 温度持续超阈值 ----
        var cpuTempBox = NumberInput(draft.CpuTempOver?.ToString("0.#", CultureInfo.InvariantCulture) ?? "", 64);
        var gpuTempBox = NumberInput(draft.GpuTempOver?.ToString("0.#", CultureInfo.InvariantCulture) ?? "", 64);
        var holdBox = NumberInput(draft.TempHoldS?.ToString(CultureInfo.InvariantCulture) ?? "", 64);
        System.Windows.Automation.AutomationProperties.SetName(cpuTempBox, Loc.T("CPU 温度超过"));
        System.Windows.Automation.AutomationProperties.SetName(gpuTempBox, Loc.T("GPU 温度超过"));
        System.Windows.Automation.AutomationProperties.SetName(holdBox, Loc.T("温度持续时间"));
        Row(UiKit.MakeSetRow(_window, Icons.Cpu, Loc.T("CPU 温度超过"),
            Loc.T("摄氏度，30~110；留空不限"), ConsoleLayout.Inline(cpuTempBox, Unit("℃"))).Root);
        Row(UiKit.MakeSetRow(_window, Icons.Gpu, Loc.T("GPU 温度超过"),
            Loc.T("摄氏度，30~110；留空不限"), ConsoleLayout.Inline(gpuTempBox, Unit("℃"))).Root);
        Row(UiKit.MakeSetRow(_window, Icons.Refresh, Loc.T("温度持续时间"),
            Loc.T("超过阈值需连续保持这么多秒才触发，缺省 10 秒；退出时低于阈值 3℃ 才恢复"),
            ConsoleLayout.Inline(holdBox, Unit("秒"))).Root);

        // ---- 进程名单 ----
        var procBox = Input(AutomationDraft.JoinProcesses(draft.Processes), 240);
        procBox.AcceptsReturn = true;
        procBox.TextWrapping = TextWrapping.Wrap;
        procBox.VerticalContentAlignment = VerticalAlignment.Top;
        procBox.Height = 68;
        procBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        System.Windows.Automation.AutomationProperties.SetName(procBox, Loc.T("进程"));
        Row(UiKit.MakeSetRow(_window, Icons.Window, Loc.T("进程"),
            Loc.T("每行一个进程名（如 Game.exe），留空表示不限进程"), procBox).Root);

        // ---- 前台窗口 ----
        var fgBox = Input(AutomationDraft.JoinProcesses(draft.Foreground), 240);
        fgBox.AcceptsReturn = true;
        fgBox.TextWrapping = TextWrapping.Wrap;
        fgBox.VerticalContentAlignment = VerticalAlignment.Top;
        fgBox.Height = 68;
        fgBox.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        System.Windows.Automation.AutomationProperties.SetName(fgBox, Loc.T("前台窗口"));
        Row(UiKit.MakeSetRow(_window, Icons.Window, Loc.T("前台窗口"),
            Loc.T("焦点窗口属于这些进程之一才触发（如 Game.exe）；留空不限"), fgBox).Root);
        ctl.Name = nameBox;
        ctl.Ac = acCombo;
        ctl.BatteryMin = batteryMinBox;
        ctl.BatteryMax = batteryMaxBox;
        ctl.CpuTemp = cpuTempBox;
        ctl.GpuTemp = gpuTempBox;
        ctl.Hold = holdBox;
        ctl.Proc = procBox;
        ctl.Fg = fgBox;
    }

    private void AddActionRows(StackPanel form, EditorControls ctl, AutomationDraft draft)
    {
        void Row(FrameworkElement row) => form.Children.Add(row);
        // ---- 执行动作 ----
        Row(SectionTitle("执行动作"));
        Row(Hint("至少设置一项；条件不再满足时按「退出时恢复」还回"));

        // ---- 性能模式 ----
        var modeCombo = Combo(
        [
            ("", Loc.T("不改变")),
            ("office", Loc.T("办公模式")),
            ("game", Loc.T("游戏模式")),
            ("beast", Loc.T("狂暴模式")),
        ], draft.Mode ?? "");
        System.Windows.Automation.AutomationProperties.SetName(modeCombo, Loc.T("性能模式"));
        Row(UiKit.MakeSetRow(_window, Icons.Perf, Loc.T("性能模式"),
            Loc.T("条件满足时切换到这一模式"), modeCombo).Root);

        // ---- CPU 配置 ----
        var cpuItems = new List<(string Key, string Label)> { ("", Loc.T("不改变")) };
        foreach (var key in AppState.CpuConfigKeys)
            cpuItems.Add((key, CpuName(key) ?? Loc.T(AppState.CpuConfigLabel(key))));
        var cpuCombo = Combo(cpuItems, draft.CpuConfig ?? "");
        System.Windows.Automation.AutomationProperties.SetName(cpuCombo, Loc.T("CPU 配置"));
        Row(UiKit.MakeSetRow(_window, Icons.Cpu, Loc.T("CPU 配置"),
            Loc.T("条件满足时切换到这一套 CPU 配置"), cpuCombo).Root);

        // ---- 屏幕亮度 ----
        var brightOn = draft.Brightness is not null;
        var brightSwitch = new SwitchButton { Style = Style("SwitchButton"), IsOn = brightOn };
        var brightSlider = new Slider
        {
            Style = Style("RangeSlider"),
            IsMoveToPointEnabled = true,
            Minimum = 0,
            Maximum = 100,
            SmallChange = 1,
            LargeChange = 10,
            Width = 132,
            Value = draft.Brightness ?? 70,
            IsEnabled = brightOn,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };
        var brightValue = new TextBlock
        {
            FontSize = 12,
            MinWidth = 34,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        brightValue.SetResourceReference(TextBlock.ForegroundProperty, "TxtBrush");
        void SyncBright()
        {
            brightSlider.IsEnabled = brightSwitch.IsOn;
            var value = (int)Math.Round(brightSlider.Value);
            brightValue.Text = $"{value}%";
            // 草稿与开关状态同步落在交互时：保存只读 draft，避免控件状态在提交前被重置后静默丢掉亮度。
            draft.Brightness = brightSwitch.IsOn ? value : null;
        }
        brightSlider.ValueChanged += (_, _) => SyncBright();
        brightSwitch.Click += (_, _) =>
        {
            brightSwitch.IsOn = !brightSwitch.IsOn;
            SyncBright();
        };
        System.Windows.Automation.AutomationProperties.SetName(brightSwitch, Loc.T("屏幕亮度"));
        SyncBright();
        Row(UiKit.MakeSetRow(_window, Icons.Sun, Loc.T("屏幕亮度"),
            Loc.T("条件满足时把屏幕亮度调到指定值"),
            ConsoleLayout.Inline(brightSwitch, brightSlider, brightValue)).Root);

        // ---- Windows 电源计划 ----
        var planItems = new List<(string Key, string Label)> { ("", Loc.T("不改变")) };
        foreach (var (guid, name) in _plans) planItems.Add((guid, name));
        if (draft.PowerPlan is { Length: > 0 } currentPlan && PlanName(currentPlan) is null)
            planItems.Add((currentPlan, Loc.T("当前不可用") + " · " + currentPlan));
        var planCombo = Combo(planItems, draft.PowerPlan ?? "");
        System.Windows.Automation.AutomationProperties.SetName(planCombo, Loc.T("电源计划"));
        Row(UiKit.MakeSetRow(_window, Icons.Power, Loc.T("电源计划"),
            Loc.T("条件满足时切换的电源计划（跟随模式时以规则为准）"), planCombo).Root);

        // ---- 风扇曲线 ----
        var fanItems = new List<(string Key, string Label)> { ("", Loc.T("不改变")) };
        foreach (var key in AutomationConfig.FanProfileNames)
            fanItems.Add((key, AutomationDraft.FanLabel(key)));
        var fanCombo = Combo(fanItems, draft.FanProfile ?? "");
        System.Windows.Automation.AutomationProperties.SetName(fanCombo, Loc.T("风扇曲线"));
        Row(UiKit.MakeSetRow(_window, Icons.Fan, Loc.T("风扇曲线"),
            Loc.T("套用散热页对应性能模式保存的曲线，或交回 EC 固件自动调速（手动转速下不执行风扇动作）"),
            fanCombo).Root);
        ctl.Mode = modeCombo;
        ctl.Cpu = cpuCombo;
        ctl.Bright = brightSwitch;
        ctl.BrightSlider = brightSlider;
        ctl.BrightValue = brightValue;
        ctl.Plan = planCombo;
        ctl.Fan = fanCombo;
    }

    private void AddExitRows(StackPanel form, EditorControls ctl, AutomationDraft draft)
    {
        void Row(FrameworkElement row) => form.Children.Add(row);
        // ---- 退出行为 ----
        Row(SectionTitle("退出行为"));

        // ---- 退出时恢复 ----
        var restoreSwitch = new SwitchButton { Style = Style("SwitchButton"), IsOn = draft.Restore };
        restoreSwitch.Click += (_, _) => restoreSwitch.IsOn = !restoreSwitch.IsOn;
        System.Windows.Automation.AutomationProperties.SetName(restoreSwitch, Loc.T("退出时恢复"));
        Row(UiKit.MakeSetRow(_window, Icons.Refresh, Loc.T("退出时恢复"),
            Loc.T("条件不再满足时，恢复到切换前的模式、亮度等设置"), restoreSwitch).Root);
        ctl.Restore = restoreSwitch;
    }


    // ================================================================ 写入

    private async Task ToggleMasterAsync(bool want)
    {
        if (_busy) return;
        await SaveConfigAsync(want, _drafts.Select(r => r.Clone()).ToList());
        Render();
    }

    private async Task ToggleRuleAsync(int index, bool want)
    {
        if (_busy || index < 0 || index >= _drafts.Count) return;
        var next = _drafts.Select(r => r.Clone()).ToList();
        next[index].Enabled = want;
        await SaveConfigAsync(_state?.Enabled == true, next);
        Render();
    }

    /// <summary>上下移动规则（列表顺序即优先级）；整份提交，成功后按后端回包重画。</summary>
    private async Task MoveAsync(int index, int delta)
    {
        if (_busy || index < 0 || index >= _drafts.Count) return;
        var next = AutomationDraft.Reorder(_drafts, index, delta);
        // 边界（第一条上移 / 最后一条下移）：顺序没变就不必白提交一次
        if (_drafts.Select(r => r.Id).SequenceEqual(next.Select(r => r.Id), StringComparer.Ordinal)) return;
        await SaveConfigAsync(_state?.Enabled == true, next);
        Render();
    }

    private async Task DeleteAsync(int index)
    {
        if (_busy || index < 0 || index >= _drafts.Count) return;
        var name = _drafts[index].Name;
        var go = await UiDialog.ConfirmAsync(_window, Loc.T("删除自动化规则"),
            Loc.T($"确定删除规则「{name}」吗？") + "\n"
            + Loc.T("删除后这条规则不再触发；如果它正在生效且开启了「退出时恢复」，会先把改过的模式、亮度等还原。"),
            Loc.T("删除"), Loc.T("取消"), danger: true);
        if (!go || _closed || index >= _drafts.Count) return;

        var next = _drafts.Where((_, i) => i != index).Select(r => r.Clone()).ToList();
        await SaveConfigAsync(_state?.Enabled == true, next);
        Render();
    }

    /// <summary>
    /// 整份提交（POST /api/automation 语义就是整份替换）。成功后用回包刷新本地真值，
    /// 失败时把后端原因放进 <see cref="_error"/> 由下一次 Render 显示。
    /// </summary>
    private async Task<bool> SaveConfigAsync(bool enabled, IReadOnlyList<AutomationDraft> rules)
    {
        if (_busy) return false;
        _busy = true;
        _root.IsEnabled = false;
        _error = null;
        try
        {
            var body = new JsonObject
            {
                ["enabled"] = enabled,
                ["rules"] = new JsonArray(rules.Select(r => (JsonNode?)r.ToJson()).ToArray()),
            };
            var result = await Task.Run(() => _api.Post("/api/automation", body));
            return await OnUiAsync(() =>
            {
                if (!result.Ok)
                {
                    _error = result.Why(Loc.T("保存失败"));
                    return false;
                }

                if (result.Raw is { } raw)
                {
                    try
                    {
                        _state = raw.Deserialize<AutomationDto>(ApiResponse.JsonOptions) ?? _state;
                        _drafts = _state?.Rules?.Select(AutomationDraft.From).ToList() ?? [];
                    }
                    catch
                    {
                        // 回包形状不对：保留旧状态，下次打开弹窗再与后端对齐
                    }
                }
                return true;
            });
        }
        finally
        {
            _root.IsEnabled = true;
            _busy = false;
        }
    }
}
