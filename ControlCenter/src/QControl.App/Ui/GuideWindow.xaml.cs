using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QControl.Core.Devices;

namespace QControl.App.Ui;

/// <summary>
/// 「引导适配」的置顶小窗。**只管显示与转发点击**：步骤定义、时间窗切分、能力认定
/// 全在 <see cref="AdoptGuide"/> 和 <see cref="GuideSession"/> 里，这里一行推断都不做。
///
/// 数据靠 300ms 轮询 <c>LocalApi.GuideView</c> 拿，不做回调、不让观察线程碰 UI ——
/// 与 <c>AboutView</c> 的阶段进度同一条规矩（宁可只报真事，也不编百分比）。
/// </summary>
internal sealed partial class GuideWindow : Window
{
    private readonly LocalApi? _api;
    private readonly Func<JsonObject?> _view;
    private readonly DispatcherTimer _poll;

    private int _index = -1;
    /// <summary>当前步骤 0 帧时已经点过一次「完成这步」：再点一次才真的提交。</summary>
    /// <summary>刚点过「再等 60 秒」：在那之后的几秒里把这句留在提示行上，别让用户以为没点着。</summary>
    private DateTimeOffset _extendedUntil = DateTimeOffset.MinValue;

    /// <summary>
    /// 步骤走完后是否已经让用户填过硬件问卷。问卷只在观察阶段收答案，
    /// 提交后立刻结束观察 —— 不提交就一直摆着，用户点「结束」也能收尾（答案留空）。
    /// </summary>
    private bool _hardwareShown;

    /// <summary>warmup 段只清一次问卷控件（Refresh 每 300ms 跑，反复清会把用户已选的清掉）。</summary>
    private bool _hardwareReset;

    /// <summary>步骤条的格子（构造时按 XAML 顺序填；步骤比格子少时多出来的会藏掉）。</summary>
    private Border[] _segs = [];

    /// <summary>已经启动脉动动画的那一格（-1 = 没有）。见 <see cref="PaintStepBar"/>。</summary>
    private int _pulseIndex = -1;

    public GuideWindow(LocalApi api) : this(() => api.GuideView)
    {
        _api = api;
    }

    private GuideWindow(Func<JsonObject?> view)
    {
        InitializeComponent();
        UiTheme.AttachPalette(this);
        UiTheme.FrameWindow(this, GuideFrame);
        _view = view;
        _segs = [StepSeg1, StepSeg2, StepSeg3, StepSeg4, StepSeg5];
        FillHardwareChoices();

        // 默认落在工作区右上角：原厂控制中心一般居中，这样不挡它。
        var area = SystemParameters.WorkArea;
        MaxHeight = Math.Max(160,area.Height - 48);
        Left = Math.Max(area.Left + 8, area.Right - Width - 24);
        Top = Math.Max(area.Top + 8, area.Top + 24);

        // 引导步骤自带常驻脉动动画，轮询不能用 Background —— 那会被动画时钟饿死。
        _poll = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(300),
        };
        _poll.Tick += (_, _) => Refresh();
        _poll.Start();
        Refresh();
    }

    /// <summary>截图 / 自检用的固定快照：不接真数据源，按钮点了也没人收事件。</summary>
    internal GuideWindow(JsonObject demoView) : this(() => demoView)
    {
    }

    /// <summary>关窗时把轮询停掉，别让计时器把这个 Window 钉在内存里。</summary>
    protected override void OnClosed(EventArgs e)
    {
        _poll.Stop();
        // ⚠️ 必须把 `RepeatBehavior.Forever` 的脉动动画摘掉：WPF 的动画时钟由静态
        //    计时管理器持有、**不随窗口关闭停止**，留着它就把整棵可视树钉到进程结束
        //    （每秒还在按帧 tick）。AboutView.HideAdoptProgress 也是这么收的。
        foreach (var seg in _segs) seg.BeginAnimation(OpacityProperty, null);
        _pulseIndex = -1;
        base.OnClosed(e);
    }

    private void DragBar_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        try { DragMove(); } catch { /* 窗口正在关闭 / 没前台：拖动失败不影响步骤 */ }
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Mark(skip: false);
    private void Skip_Click(object sender, RoutedEventArgs e) => Mark(skip: true);

    /// <summary>
    /// 记一次标记；步骤走完就**主动结束观察** —— 让用户对着剩下的几十秒干等，
    /// 是这条流程里最容易让人以为程序卡死的地方。
    /// </summary>
    private void Mark(bool skip)
    {
        if (_api is null) return;       // 演示快照：没人收事件

        // ⚠️ 抓没抓到写命令**不再拦人**（2026-12-06）：以前点一次只换按钮文字、
        //    要再点一次才放行，等于"抓不到命令就不能往下走"。而抓不到的原因常常跟
        //    用户无关 —— 原厂那一步本来就不写 EC（例如只有 Fn+1 的机型：固件自己调速，
        //    EC 里一条命令都没有）。现在一次点击就过，包里按"做了但没证据"记
        //    （`skipped=false, frames=0`），不会被写成"这台不支持"。

        try
        {
            DoneButton.Content = Loc.T("完成这步");
            if (_api.GuideMark(skip))
            {
                // 步骤走完 ≠ 采集可以收尾：还有硬件实物问卷要当场问（2026-12-20）。
                // 以前这里直接 RequestObserveStop，用户还没填问卷采集就结束了 ——
                // 答案没处写，作者又得回帖追问一轮。现在切到问卷页等提交。
                _hardwareShown = true;
                StepTitle.Text = Loc.T("步骤做完了 · 还有 6 个硬件问题");
                StepHint.Text = Loc.T("下面几项 EC 查不到，照机身填完点「提交答案」即可");
                HardwarePanel.Visibility = Visibility.Visible;
                DoneButton.IsEnabled = SkipButton.IsEnabled = false;
                BackButton.IsEnabled = ExtendButton.IsEnabled = false;
                StopButton.IsEnabled = true;
                Frames.Text = Loc.T("不填也行：点「提交答案」跳过");
                SetForeground(Frames, "DimBrush");
            }
        }
        catch (Exception ex)
        {
            Frames.Text = Loc.T("记步骤失败：") + ex.Message;
            SetForeground(Frames, "HotBrush");
        }
    }

    /// <summary>
    /// 把六问的文案与选项灌进控件。文案与选项只有一份真源
    /// （<see cref="AdoptGuide.HardwareQuestions"/>），XAML 里只摆控件 ——
    /// 两边各抄一份，改了一边另一边会悄悄过期。
    /// </summary>
    private void FillHardwareChoices()
    {
        Bind(HwFansQ, HwFans, "fans");
        BindMulti(HwLightsQ, HwLightsChecks, "lights");
        Bind(HwKeyboardQ, HwKeyboard, "keyboard");
        Bind(HwKeyboardColorQ, HwKeyboardColor, "keyboard_color");
        Bind(HwVendorFanQ, HwVendorFan, "vendor_fan");
        Bind(HwGfxQ, HwGfx, "gfx");

        void Bind(TextBlock label, ComboBox combo, string id)
        {
            var q = AdoptGuide.HardwareQuestions.First(x => x.Id == id);
            label.Text = Loc.T(q.Question);
            combo.ToolTip = Loc.T(q.Hint);
            // 显示翻成当前语言；提交时按下标映射回原始选项（采集包里的值保持稳定）
            combo.ItemsSource = q.Options.Select(o => Loc.T(o)).ToArray();
            combo.DataContext = q.Options;
        }

        void BindMulti(TextBlock label, StackPanel panel, string id)
        {
            var q = AdoptGuide.HardwareQuestions.First(x => x.Id == id);
            label.Text = Loc.T(q.Question);
            label.ToolTip = Loc.T(q.Hint);
            panel.Children.Clear();
            foreach (var o in q.Options)
            {
                var cb = new CheckBox
                {
                    Content = Loc.T(o),
                    Tag = o,           // 原始选项（采集包里的值不随界面语言变）
                    Style = (Style)FindResource("DialogCheck"),
                    Margin = new Thickness(0, 3, 0, 0),
                    ToolTip = Loc.T(q.Hint),
                };
                cb.Checked += HwLight_Changed;
                cb.Unchecked += HwLight_Changed;
                panel.Children.Add(cb);
            }
        }
        SyncKeyboardColor();
    }

    /// <summary>多选防抖：程序改勾选时会触发事件，别让"全都没有"和单项互相把对方取消成空。</summary>
    private bool _bindingLights;

    /// <summary>
    /// 灯光题多选：专项之间随便叠（有些只有 Logo、有些只有尾灯、有些全无），
    /// 但「全都没有」与其它项互斥；勾到「其他」才展开输入框。
    /// </summary>
    private void HwLight_Changed(object sender, RoutedEventArgs e)
    {
        if (_bindingLights) return;
        if (sender is not CheckBox cb) return;
        _bindingLights = true;
        try
        {
            var checks = HwLightsChecks.Children.OfType<CheckBox>().ToList();
            var original = cb.Tag as string;
            if (cb.IsChecked == true)
            {
                if (original == AdoptGuide.HardwareAllNone)
                {
                    foreach (var c in checks)
                        if (!ReferenceEquals(c, cb)) c.IsChecked = false;
                }
                else
                {
                    foreach (var c in checks)
                        if ((c.Tag as string) == AdoptGuide.HardwareAllNone) c.IsChecked = false;
                }
            }
            var otherCheck = checks.FirstOrDefault(c => (c.Tag as string) == AdoptGuide.HardwareOther);
            HwLightsOther.Visibility = otherCheck?.IsChecked == true
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
        finally
        {
            _bindingLights = false;
        }
    }

    /// <summary>灯光题答案：勾中的原始选项用「、」连成一串（「其他」用输入框内容）；一个没勾 = 空串（跳过）。</summary>
    private string AnswerOfLights()
    {
        var picked = new List<string>();
        foreach (var cb in HwLightsChecks.Children.OfType<CheckBox>())
        {
            if (cb.IsChecked != true) continue;
            var original = cb.Tag as string ?? "";
            var text = original == AdoptGuide.HardwareOther ? HwLightsOther.Text.Trim() : original;
            if (text.Length > 0) picked.Add(text);
        }
        return string.Join("、", picked);
    }

    /// <summary>
    /// 只有键盘选了「没有分区（整块同色）」才问单区能不能调色；有分区 / 没背光都不问（2026-12-20 用户）。
    /// </summary>
    private void SyncKeyboardColor()
    {
        var originals = HwKeyboard.DataContext as IReadOnlyList<string>;
        var idx = HwKeyboard.SelectedIndex;
        var sel = originals is not null && idx >= 0 && idx < originals.Count ? originals[idx] : null;
        var show = sel == AdoptGuide.HardwareNoZones;
        HwKeyboardColorQ.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        HwKeyboardColor.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show)
        {
            HwKeyboardColor.SelectedIndex = -1;
            HwKeyboardColorOther.Text = "";
            HwKeyboardColorOther.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>
    /// 下拉选到「其他（自己填）」才把输入框放出来 —— 选项里都没有的情况才让用户打字。
    /// </summary>
    private void HwChoice_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (sender is not ComboBox cb) return;
        var other = cb.Name switch
        {
            nameof(HwFans) => HwFansOther,
            nameof(HwKeyboard) => HwKeyboardOther,
            nameof(HwKeyboardColor) => HwKeyboardColorOther,
            nameof(HwVendorFan) => HwVendorFanOther,
            nameof(HwGfx) => HwGfxOther,
            _ => null,
        };
        if (cb.Name == nameof(HwKeyboard)) SyncKeyboardColor();
        if (other is null) return;
        var originals = cb.DataContext as IReadOnlyList<string>;
        var idx = cb.SelectedIndex;
        var original = originals is not null && idx >= 0 && idx < originals.Count ? originals[idx] : null;
        other.Visibility = original == AdoptGuide.HardwareOther
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>取一题的答案：选了「其他（自己填）」用输入框内容，其余用选项文本；没选 = 空串。</summary>
    private static string AnswerOf(ComboBox combo, TextBox other)
    {
        if (combo.SelectedItem is not string shown) return "";
        var originals = combo.DataContext as IReadOnlyList<string>;
        var idx = combo.SelectedIndex;
        var sel = originals is not null && idx >= 0 && idx < originals.Count ? originals[idx] : shown;
        return sel == AdoptGuide.HardwareOther ? other.Text : sel;
    }

    /// <summary>把六问的控件恢复成初始（没选、没填）。</summary>
    private void ResetHardware()
    {
        foreach (var (combo, other) in new[]
                 {
                     (HwFans, HwFansOther),
                     (HwKeyboard, HwKeyboardOther), (HwKeyboardColor, HwKeyboardColorOther),
                     (HwVendorFan, HwVendorFanOther), (HwGfx, HwGfxOther),
                 })
        {
            combo.SelectedIndex = -1;
            other.Text = "";
            other.Visibility = Visibility.Collapsed;
        }
        _bindingLights = true;
        try
        {
            foreach (var cb in HwLightsChecks.Children.OfType<CheckBox>())
                cb.IsChecked = false;
        }
        finally { _bindingLights = false; }
        HwLightsOther.Text = "";
        HwLightsOther.Visibility = Visibility.Collapsed;
        SyncKeyboardColor();
        HardwareSubmit.IsEnabled = true;
    }

    /// <summary>
    /// 提交硬件问卷答案。六问都写进采集包（空串 = 跳过，与"没问"分开），
    /// 然后结束观察 —— 用户不用再回去点「结束」。
    /// </summary>
    private void HardwareSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;       // 演示快照：没人收答案

        _api.GuideAnswer("fans", AnswerOf(HwFans, HwFansOther));
        _api.GuideAnswer("lights", AnswerOfLights());
        _api.GuideAnswer("keyboard", AnswerOf(HwKeyboard, HwKeyboardOther));
        _api.GuideAnswer("keyboard_color", AnswerOf(HwKeyboardColor, HwKeyboardColorOther));
        _api.GuideAnswer("vendor_fan", AnswerOf(HwVendorFan, HwVendorFanOther));
        _api.GuideAnswer("gfx", AnswerOf(HwGfx, HwGfxOther));

        HardwareSubmit.IsEnabled = false;
        StepTitle.Text = Loc.T("答案已记下");
        StepHint.Text = Loc.T("正在生成采集包，不用再操作了");
        _api.RequestObserveStop();
    }

    /// <summary>
    /// 「再等 60 秒」：观察是**固定窗口**，到点没标的步骤一律按"没走到"收尾。
    /// 用户正在原厂里翻那个开关时，延长一次远比整轮重采便宜（见 MachineObserve 的延长分支）。
    /// </summary>
    private void Extend_Click(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;
        _api.RequestObserveExtend(60);
        _extendedUntil = DateTimeOffset.Now.AddSeconds(6);
        Refresh();
    }

    private void Back_Click(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;
        // 退回重做时把"没抓到"的二次确认也清掉：新窗口应该从头数。
        DoneButton.Content = Loc.T("完成这步");
        try { _api.GuideBack(); }
        catch (Exception ex) { Frames.Text = Loc.T("退回失败：") + ex.Message; }
    }

    private void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_api is null) return;
        _api.RequestObserveStop();
        // 观察段结束 = 已经抓到的照常出档案；标定期结束 = 本轮作废。
        // 这句两种都成立，别写死"正在生成档案"（前 3 段结束其实不写档案）。
        StepHint.Text = Loc.T("已请求结束，正在收尾…");
    }

    /// <summary>按真实快照渲染。抓到几条是数出来的，一步没抓到就直说。</summary>
    private void Refresh()
    {
        var g = _view();
        if (g is null) return;

        var phase = Text(g["phase"]) ?? "observe";

        // 引导跳过时只问硬件问卷（2026-12-20 用户：跳过引导后提问都没了）：
        // 小窗直接显示问卷页，没有步骤可点，提交或点「结束」即收尾。
        if (Bool(g["hardware_only"]))
        {
            if (!_hardwareShown)
            {
                _hardwareShown = true;
                HardwarePanel.Visibility = Visibility.Visible;
                StepTitle.Text = Loc.T("硬件实物问卷");
                StepHint.Text = Loc.T("引导已跳过：下面几项照机身答完点「提交答案」即可");
            }
            StepNo.Text = Loc.T("问卷");
            Frames.Text = Loc.T("不填也行：点「提交答案」跳过");
            SetForeground(Frames, "DimBrush");
            DoneButton.IsEnabled = SkipButton.IsEnabled = false;
            BackButton.IsEnabled = ExtendButton.IsEnabled = false;
            StopButton.IsEnabled = true;
            // 跳过引导时这扇窗只剩问卷（2026-12-20 用户：「跳过引导怎么还有进度条」）——
            // 步骤条整块藏掉，不留空格子。
            StepBar.Visibility = Visibility.Collapsed;
            return;
        }

        // ---------- 采集前段（Warmup）：小窗已经在，但还没轮到用户操作 ----------
        // ⚠️ 2026-11-17 起主窗口**只在观察真开始时**才把这扇窗叫起来，所以实际不会走到
        //    这一支；留着是因为 --ui-shot --ui-dialog guide-warmup 还拿它当快照样本。
        if (phase == "warmup")
        {
            _hardwareShown = false;
            HardwarePanel.Visibility = Visibility.Collapsed;
            HardwareSubmit.IsEnabled = true;
            if (!_hardwareReset)
            {
                // 每 300ms 的轮询不要反复清 —— 用户已经选过的选项不能被自己清掉。
                ResetHardware();
                _hardwareReset = true;
            }
            StepNo.Text = Loc.T("准备");
            // ⚠️ 2026-12-06：这一段现在原厂是**关着**的（采集要先独占 EC 标定，
            //    标定完才请用户打开原厂做引导），所以不能说"别动原厂"。
            // 标定做完到观察开始之间有一段"等用户打开原厂"的空等：这时标题必须换，
            // 不然界面一边等一边说"暂时不用开原厂"（2026-12-06 报障）。
            var waitingVendor = Bool(g["waiting_vendor"]);
            StepTitle.Text = waitingVendor ? Loc.T("现在请打开原厂控制中心") : Loc.T("正在标定，暂时不用开原厂");
            StepHint.Text = Text(g["stage"]) is { Length: > 0 } s0
                ? Loc.T(s0)
                : waitingVendor
                    ? Loc.T("打开后自动继续（最多等 90 秒）；不想做了就点「结束」")
                    : Loc.T("读机型、采样 EC 帧；标定完会提示你打开原厂做引导");
            Frames.Text = Loc.T("标定完会提示你打开原厂，按钮才会亮");
            SetForeground(Frames, "DimBrush");
            DoneButton.Content = Loc.T("完成这步");
            DoneButton.IsEnabled = SkipButton.IsEnabled = false;
            BackButton.IsEnabled = ExtendButton.IsEnabled = false;
            // ⚠️ 采集**任何阶段**都能停（2026-12-06 用户报障：以前只有"等原厂"那一步
            // 能停，其余阶段按了没反应，只能干等或杀程序）。后端在各阶段边界检查
            // ObserveStopRequested 并作废本轮；这里只负责把按钮摆出来。
            StopButton.IsEnabled = true;
            _index = -1;
            StepBar.Visibility = Visibility.Visible;
            PaintStepBar(0, AdoptGuide.Steps.Count, finished: false, steps: null);
            return;
        }

        var finished = Bool(g["finished"]);
        var index = IntOf(g["index"]);
        var total = IntOf(g["total"]);
        if (total <= 0) total = AdoptGuide.Steps.Count;

        StepNo.Text = finished ? Loc.T("完成") : $"{index + 1}/{total}";
        // 问卷页自己的标题/提示由 Mark/HardwareSubmit 写，轮询不许覆盖（300ms 一次，
        // 覆盖了用户就看不到"提交答案"这颗按钮是干什么的）。
        if (!_hardwareShown)
        {
            StepTitle.Text = finished ? Loc.T("步骤做完了") : Loc.T(Text(g["title"]) ?? "");
            StepHint.Text = finished ? Loc.T("正在生成档案，不用再操作原厂了") : Loc.T(Text(g["hint"]) ?? "");
        }

        var frames = IntOf(g["frames"]);
        // -1 = 还没开始观察（后端没交 deadline）。用 IntOfOr，别把"没有"当成"还剩 0 秒"。
        var remaining = IntOfOr(g["remaining"], -1);
        var extended = DateTimeOffset.Now < _extendedUntil;

        if (index != _index)
        {
            _index = index;
            DoneButton.Content = Loc.T("完成这步");
        }

        // 倒计时是**真事**（后端交过来的 deadline 现算），不是编的进度条。
        // 最后 15 秒必须把"到点怎么处理"说出来 —— 上次就是这么静默走完的。
        var countdown = remaining >= 0 ? Loc.T($" · 还剩 {remaining} 秒") : "";
        var warn = remaining >= 0 && remaining <= 15;

        if (finished)
        {
            if (!_hardwareShown)
            {
                Frames.Text = "";
                SetForeground(Frames, "DimBrush");
            }
        }
        else
        {
            var head = extended ? Loc.T("已延长 60 秒 —— ") : "";
            Frames.Text = head
                + (frames > 0 ? Loc.T($"抓到 {frames} 条写命令{countdown}")
                              : Loc.T($"还没抓到写命令 —— 可以直接点「完成这步」，包里会记成\u201c没证据\u201d{countdown}"))
                + (remaining is >= 0 and <= 15 ? Loc.T("。到点没标的步骤按「没做到」处理，还没做完就点「再等 60 秒」") : "");
            SetForeground(Frames, remaining is >= 0 and <= 5 ? "HotBrush" : warn ? "WarnBrush" : "DimBrush");
        }

        DoneButton.IsEnabled = !finished && !_hardwareShown;
        SkipButton.IsEnabled = !finished && !_hardwareShown;
        BackButton.IsEnabled = !finished && !_hardwareShown && index > 0;
        ExtendButton.IsEnabled = !finished && !_hardwareShown;
        StopButton.IsEnabled = !finished || _hardwareShown;   // 问卷页仍能「结束」（跳过不答）
        // 「再等 60 秒」始终摆着（2026-11-17：藏起来会把第二排挤动），但问卷页不让它再延长 ——
        // 那一步已经走完，再等只会把用户晾在一份已经填完答案的问卷前。

        StepBar.Visibility = Visibility.Visible;
        PaintStepBar(index, total, finished, g["steps"] as JsonArray);
    }

    /// <summary>
    /// 画小窗顶部的步骤条（格子数按实际步骤数取）。已完成段压暗铺实色、当前段脉动、还没到的是灰轨道 ——
    /// 与关于页那条采集进度同一套语言，用户在两处看到的是同一个意思。
    /// <paramref name="index"/> 是**后端报的当前步**（不是我们数的）。
    /// </summary>
    private void PaintStepBar(int index, int total, bool finished, JsonArray? steps)
    {
        if (_segs.Length == 0) return;

        // 该脉动的格子：完成/结束时 -1（全部停掉）
        var pulse = finished ? -1 : index;

        for (var i = 0; i < _segs.Length; i++)
        {
            var seg = _segs[i];
            // ⚠️ 只在"当前格变了"时才清动画。这个方法每 300ms 被轮询调一次，
            //    旧写法每拍 `BeginAnimation(null)` + 新建一条 720ms `Forever` 动画 ⇒
            //    呼吸动画每 300ms 被掐断重来，肉眼看到的是 1↔0.85 的**闪跳**，
            //    每秒还白建 3 条动画时钟。
            var keepPulse = pulse == i && _pulseIndex == i;
            if (!keepPulse)
            {
                seg.BeginAnimation(OpacityProperty, null);   // 清掉上一帧的脉动
                seg.Opacity = 1;
            }

            // 步骤数少于格子数时把多出来的藏掉，别留一截空轨道；total<=0 = 没步骤（只问问卷）时全藏。
            seg.Visibility = total > 0 && i < total ? Visibility.Visible : Visibility.Collapsed;

            var done = finished || i < index;
            if (done)
            {
                seg.SetResourceReference(Border.BackgroundProperty, "AccBrush");
                seg.Opacity = 0.5;
            }
            else if (i == index)
            {
                seg.SetResourceReference(Border.BackgroundProperty, "AccBrush");
                // 脉动只在 0.85~1 之间：当前格必须始终比"已完成"(0.5) 亮一档。
                // 压到 0.35 那种写法在慢一拍的时刻看起来和已完成一模一样，
                // 用户反而分不清自己在哪一步。
                if (!keepPulse)
                    seg.BeginAnimation(OpacityProperty,
                        new DoubleAnimation(0.85, 1, TimeSpan.FromMilliseconds(720))
                        {
                            AutoReverse = true,
                            RepeatBehavior = RepeatBehavior.Forever,
                        });
            }
            else
            {
                seg.SetResourceReference(Border.BackgroundProperty, "LineBrush");
            }

            // 悬停看全名与状态：小窗放不下所有步骤名，但"第几格是哪一步"得能问出来
            var step = steps is not null && i < steps.Count ? steps[i] as JsonObject : null;
            var title = Text(step?["title"]) ?? "";
            var state = Bool(step?["skipped"]) && i < index ? Loc.T("没有这项")
                : done ? Loc.T("已完成")
                : i == index ? Loc.T("正在做")
                : Loc.T("还没到");
            seg.ToolTip = title.Length > 0 ? $"{i + 1} {title} · {state}" : null;
        }

        _pulseIndex = pulse;
    }

    /// <summary>换前景色（走 DynamicResource，换主题跟着变）。</summary>
    private static void SetForeground(System.Windows.Controls.TextBlock block, string key)
        => block.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, key);

    private static bool Bool(JsonNode? n) => n is JsonValue v && v.TryGetValue<bool>(out var b) && b;

    private static int IntOf(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)d;
        }
        return 0;
    }

    /// <summary>缺省值与 <see cref="IntOf"/> 分开：`remaining` 的 -1（还没开始）不能被读成 0。</summary>
    private static int IntOfOr(JsonNode? n, int fallback)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)d;
        }
        return fallback;
    }

    private static string? Text(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
