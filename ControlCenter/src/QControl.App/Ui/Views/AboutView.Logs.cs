using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using QControl.App.Http;
using QControl.App.Http.Contract;
using QControl.Core.Text;
using QControl.Core.Updates;

namespace QControl.App.Ui.Views;

public partial class AboutView
{
    /// <summary>
    /// 记录状态对时（每 2 秒一次，见 <see cref="_pollTimer"/>）：自动档会**自己**开一段、
    /// 自己收一段，界面必须跟上，否则那两格会挂着早就不成立的状态
    /// （"记录中 12:31"，其实早就导出完了）。
    ///
    /// ⚠️ 只重画那两格：日志尾巴 / 占用 / 更新状态不在轮询里刷 —— 它们只在切页与写操作后拉一次，
    ///    每 2 秒读一遍日志文件不是这个页面该付的代价。
    /// </summary>
    private void SyncCapture()
    {
        if (_busy) return;              // 有写操作在飞：别拿（提交前的）旧状态盖掉刚回来的结果
        var cap = _api.Capture();
        if (cap is null) return;        // 纯桩模式（没有 AppState）：保持原样
        RenderCapture(cap);
        RenderAuto(cap);
    }

    /// <summary>
    /// 最近日志：普通行沿用默认色，ERR / FATAL 行标红、WARN 行标橙 —— 翻尾部时不用逐行找。
    /// ⚠️ 用 SetResourceReference 绑动态画刷（TextElement.ForegroundProperty），切主题后颜色跟着走。
    /// </summary>
    private void RenderLogTail(bool logOn, bool active, IReadOnlyList<string>? tail)
    {
        LogTail.Inlines.Clear();
        if (tail is not { Count: > 0 })
        {
            LogTail.Inlines.Add(new Run(active ? Loc.T("（今天的日志文件还没有内容）")
                                         : logOn ? Loc.T("（日志没有在写：目录写不进去）") : Loc.T("（日志已关闭）")));
            return;
        }
        for (var i = 0; i < tail.Count; i++)
        {
            if (i > 0) LogTail.Inlines.Add(new LineBreak());
            var line = tail[i] ?? "";
            var run = new Run(line);
            if (line.Contains("[WARN]", StringComparison.Ordinal) && !line.Contains("[FATAL]", StringComparison.Ordinal))
                run.SetResourceReference(TextElement.ForegroundProperty, "WarnBrush");
            else if (line.Contains(" ERR ", StringComparison.Ordinal) || line.Contains("[FATAL]", StringComparison.Ordinal))
                run.SetResourceReference(TextElement.ForegroundProperty, "HotBrush");
            LogTail.Inlines.Add(run);
        }
    }

    // ---------------------------------------------------------------- 区间记录

    private void RenderCapture(AboutCaptureDto cap)
    {
        _capActive = cap.Active == true;
        _capAuto = cap.AutoRunning == true;

        // ⚠️ 这一格**只说手动那一段**（2026-11-08 用户报：没有温度数据时，自动记录一开，
        //    左边「手动记录」也跟着变"记录中"）。原来两格共用一个"当前这一段"的渲染：
        //    自动档自己开的那段会写进左格（状态字 / 绿点 / 描边 / 按钮变「结束并导出」），
        //    于是看起来就是"手动记录被自动记录打开了"。
        //    现在各说各的：自动段只在右边那格显示（见 RenderAuto）。
        var manualOn = _capActive && !_capAuto;
        var autoOn = _capActive && _capAuto;

        // 状态点/边框也走 DynamicResource：抓 PaletteBrush 实例切主题后会留在旧色上。
        // ⚠️ 与右边「自动记录」用**同一套信号**（活跃 = OkBrush 实心点 + 同色描边，
        //    不活跃 = DimBrush 半透明 + LineBrush）：两块是同一类东西，别一边红一边绿。
        CapBox.SetResourceReference(Border.BorderBrushProperty, manualOn ? "OkBrush" : "LineBrush");
        CapDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            manualOn ? "OkBrush" : "DimBrush");
        CapDot.Opacity = manualOn ? 1 : 0.35;
        // 呼吸脉冲已删（2026-10-28 用户要求删掉全部装饰动效）：「正在录」靠颜色
        // （OkBrush 实心点 + 边框）表达，不再闪。真在录这一点看计时器更准。

        CapButton.Content = manualOn ? Loc.T("结束并导出") : Loc.T("开始记录");
        if (!manualOn) CapState.Text = Loc.T("手动记录 · 未开始");    // 记录中由计时器每秒刷

        // 计时起点：后端给的 since（本机本地时间）；解析不了就按秒数倒推
        _capSince = DateTime.TryParse(Str(cap.Since), CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var since)
            ? since
            : DateTime.Now - TimeSpan.FromSeconds(cap.Seconds ?? 0);

        if (_capActive)
        {
            // Offload 回读可能在页面已经切走之后才回来：卸载态不许把计时器点着
            if (IsLoaded) _capTimer.Start();
            RenderCapStateText();
        }
        else
        {
            _capTimer.Stop();
        }
        UpdateCapEnabled();

        // 两块的说明统一成一句：**怎么开始 → 怎么结束 → 产物**，都用"存成文件"收尾。
        // ⚠️ 每句控制在 ~26 字内（一行放得下）：左盒右侧还有按钮，可用宽度只有 ~330px，
        //    多两个换行出来的字就是"最后一行只剩一个字"那种难看。
        // ⚠️ **不报"已存几段"**（2026-10-29 用户："不用记存了几段"）：段数是开发者视角的记账，
        //    用户只关心"这一段怎么标、存哪去了"。后端 seq 还在（日志标记 #N + 导出文件防撞名），
        //    只是不再往界面上搬。
        CapHint.Text = manualOn
            ? Loc.T("正在写入当前日志；点「结束并导出」单独存成文件")
            : autoOn
                ? Loc.T("自动记录正在录这一段，关掉右边的开关即结束")
                : cap.Auto == true
                    ? Loc.T("点「开始记录」标出这一段，自动档也会自己开一段")
                    : Loc.T("点「开始记录」标出这一段，结束时单独存成文件");

        var last = cap.Last;
        if (last is { File: { } lf })
        {
            CapLast.Visibility = Visibility.Visible;
            CapLastText.Text = Loc.T("最近导出 ") + lf
                + Loc.T($" · {(last.Lines?.ToString(CultureInfo.InvariantCulture)) ?? "--"} 行")
                + $" · {Humanize.TryBytes(last.Bytes) ?? "--"}";
            CapLast.ToolTip = last.Path;
        }
        else
        {
            CapLast.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>「&lt;模式&gt;记录 · 记录中 mm:ss」—— 记录中每秒刷一次。
    /// ⚠️ 自动段**只写右边那格**，左边保持「手动记录 · 未开始」；手动段反之。
    ///    两格各表达自己那种记录，别再把自动段写成"手动记录 · 记录中"。</summary>
    private void RenderCapStateText()
    {
        if (!_capActive) return;
        var sec = Math.Max(0, (DateTime.Now - _capSince).TotalSeconds);
        if (_capAuto)
        {
            AutoState.Text = Loc.T("自动记录 · 记录中 ") + Humanize.Clock((int)sec);
            return;
        }
        CapState.Text = Loc.T("手动记录 · 记录中 ") + Humanize.Clock((int)sec);
    }

    /// <summary>
    /// 日志没在写（总开关关着 / 目录写不进去）时，「开始记录」和「自动记录」都不会有任何产出 ——
    /// 直接禁用并写明原因，比让用户点了再弹一句"没有日志可截"干净（一个控件只表达一件事）。
    ///
    /// ⚠️ 只闸这三件跟"写"有关的控件：清理、打开目录、总开关本身都不受影响 ——
    ///    它们操作的是**磁盘上已经存在的文件**，日志关着也该能用。
    /// ⚠️ **正在记的那一段例外**（2026-10-29 修）：sink 中途写坏（盘满 / 权限变了）时
    ///    `active` 还是 true、`healthy` 已经 false —— 这时若把「结束并导出」也禁用，
    ///    这一段就**永远收不了尾**（按钮灰着，只能重启，而重启等于把这段丢掉）。
    ///    开始要闸、结束不闸：结束只读文件 + 写一个导出文件，不依赖 sink。
    /// ⚠️ 同一条例外也适用于**自动档的开关**（2026-11-08）：自动段在录时，手动那颗按钮
    ///    是灰的（不是它那一段），此时若把开关也禁用，就没有任何入口能结束这一段了 ——
    ///    关掉开关正是「立刻收尾并导出」（见 LogCapture.SetAuto）。反向（打开）不需要例外：
    ///    sink 坏着时 StartLocked 本来就不会开录。
    /// </summary>
    private void ApplyLogGate(bool ready, string? reason)
    {
        _logReady = ready;
        UpdateCapEnabled();
        AutoSwitch.IsEnabled = ready || (_capActive && _capAuto);
        AutoTempSlider.IsEnabled = ready;
        if (ready || _capActive) return;

        var why = string.IsNullOrEmpty(reason) ? Loc.T("日志没在写") : reason;
        CapHint.Text = Loc.T($"{why}；先打开上面的「写日志文件」");
        AutoHint.Text = Loc.T($"{why}；先打开上面的「写日志文件」");
    }

    /// <summary>
    /// 「开始记录」这颗按钮什么时候可点 —— 三条规则的唯一出口。
    ///
    /// ① 日志没在写 ⇒ 不许**开始**（没有任何产出）；
    /// ② 正在记的那一段**永远可以结束**：结束只读文件 + 写一个导出文件，不依赖 sink；
    /// ③ 自动档正在录时不许再手动开一段（后端也会拒："已经在记录了"）——
    ///    按钮灰着、说明由 <see cref="RenderCapture"/> 写在 hint 里，别让用户点了才挨一句错。
    /// </summary>
    private void UpdateCapEnabled()
    {
        var manualOn = _capActive && !_capAuto;
        CapButton.IsEnabled = !_busy && (manualOn || (!_capActive && _logReady));
    }

    // ---------------------------------------------------------------- 自动记录

    private void RenderAuto(AboutCaptureDto cap)
    {
        var on = cap.Auto == true;
        // 自动档**这一刻是不是正在录一段**（与"开关开着"是两件事：开着也可能没触发）
        var running = cap.AutoRunning == true;
        var temp = (int)(cap.AutoTemp ?? 90);

        // ⚠️ 点的颜色只表达一件事：**这一刻有没有在记录**（2026-10-29 用户问「怎么手动是灰点、
        //    自动是绿点」）。原来这里的点跟"开关开着"走，左边跟"正在录"走 —— 同一张卡里
        //    两个点两种语义，看着就是"凭什么它绿我灰"。开关状态由标题文字 + 开关自己表达，
        //    不占这个点；两块统一：绿 = 正在写这一段，灰 = 没在写。
        AutoBox.SetResourceReference(Border.BorderBrushProperty, running ? "OkBrush" : "LineBrush");
        AutoDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty,
            running ? "OkBrush" : "DimBrush");
        AutoDot.Opacity = running ? 1 : 0.35;
        // 同上：呼吸脉冲已删。

        // 「记录中 mm:ss」由计时器每秒刷（RenderCapStateText）：自动段**只在这一格**显示，
        // 不再借左边「手动记录」那格。起点优先用 RenderCapture 记下的 since，没有就退回后端秒数。
        var secs = _capSince == default
            ? (int)(cap.Seconds ?? 0)
            : (int)Math.Max(0, (DateTime.Now - _capSince).TotalSeconds);
        AutoState.Text = running
            ? Loc.T("自动记录 · 记录中 ") + Humanize.Clock(secs)
            : on ? Loc.T($"自动记录 · 开（≥{temp}°C）") : Loc.T("自动记录 · 关");

        // 与左边手动那块同一句式：怎么开始 → 怎么结束 → 产物。
        // ⚠️ 正在录的那几秒换成「这一次是为什么开的」（2026-11-08 用户报「没到温度又开始记录了」：
        //    真正触发的是传感器那条 ERR，而界面只有"记录中"，看着就像阈值算错了）。
        //    这一行只放短句：右侧钉着开关、盒子只有半幅宽，长句会折成两行把整张卡顶高。
        //    完整说法（回落后自动结束并存成文件）放 ToolTip。
        var why = cap.AutoReason;
        if (running)
        {
            AutoHint.Text = Loc.T("本次自动触发：") + (string.IsNullOrEmpty(why) ? Loc.T("已触发") : why);
            AutoHint.ToolTip = Loc.T("达到阈值或出现新的错误即自动开始这一段的记录；回落后自动结束并存成 capture-*.log");
        }
        else
        {
            AutoHint.Text = on
                ? Loc.T($"达到 {temp}°C 或出现新错误即自动记一段，回落后自动结束并存成文件")
                : Loc.T("打开后，达到阈值或出现新错误即自动记一段，回落后自动结束并存成文件");
            AutoHint.ToolTip = null;
        }

        AutoSwitch.IsOn = on;

        // 滑块真值回写：闸住 ValueChanged，否则每次拉数据都会走一遍「防抖 → 提交」。
        // 正在拖的时候不回写（否则拉到一半被刷回旧值，两边打架），与背光档位同一处理。
        if (AutoTempSlider.IsMouseCaptureWithin) return;

        _autoTempSyncing = true;
        try
        {
            AutoTempSlider.Value = Math.Clamp(temp, (int)AutoTempSlider.Minimum, (int)AutoTempSlider.Maximum);
            AutoTempValue.Text = temp.ToString(CultureInfo.InvariantCulture);
        }
        finally
        {
            _autoTempSyncing = false;
        }
    }

    // ---------------------------------------------------------------- 占用

    private void RenderUsage(LogUsageDto? u)
    {
        if (u is null || u.Ok != true)
        {
            LogUsage.Text = Loc.T("读取失败：后端可能未启动，请重启控制中心");
            ClearButton.IsEnabled = false;
            return;
        }

        // 采集包躺在同一个 logs\ 里，但**不是日志**：不单列的话这行会报"共 0 B · 1 个文件"，
        // 而目录里已经堆了几百 KB 的 adopt-*，用户看到的就是"清理清不掉的东西越积越多"。
        var logFiles = u.Files ?? 0;
        var logBytes = u.Bytes ?? 0;
        var packFiles = u.PackFiles ?? 0;
        var packBytes = u.PackBytes ?? 0;

        var parts = new List<string>
        {
            Loc.T($"共 {Humanize.TryBytes(logBytes + packBytes) ?? "0 B"} · {logFiles + packFiles} 个文件"),
        };
        if (u.CcFiles is { } ccf && ccf > 0) parts.Add(Loc.T($"日志 {ccf} 个（{Humanize.TryBytes(u.CcBytes)}）"));
        if (u.OldFiles is { } of && of > 0) parts.Add(Loc.T($"轮转旧档 {of} 个（{Humanize.TryBytes(u.OldBytes)}）"));
        if (u.CapFiles is { } cf && cf > 0) parts.Add(Loc.T($"区间导出 {cf} 个（{Humanize.TryBytes(u.CapBytes)}）"));
        if (u.CrashFiles is { } crf && crf > 0) parts.Add(Loc.T($"崩溃现场 {crf} 个（{Humanize.TryBytes(u.CrashBytes)}）"));
        if (u.DumpFiles is { } df && df > 0) parts.Add(Loc.T($"界面转储 {df} 个（{Humanize.TryBytes(u.DumpBytes)}）"));
        if (packFiles > 0) parts.Add(Loc.T($"采集包 {packFiles} 个（{Humanize.TryBytes(packBytes)}）"));
        // 机型档案**不在**"共 N 个文件"里（那在 devices\，不在这条目录下）：单独说
        if (u.ProfileFiles is { } pf && pf > 0)
            parts.Add(Loc.T($"机型档案 {pf} 个（{Humanize.TryBytes(u.ProfileBytes)}，另存）"));
        LogUsage.Text = string.Join(" · ", parts);
        var tip = u.Dir ?? "";
        if (u.ProfileFiles is { } n && n > 0) tip += Loc.T("\n机型档案：") + u.ProfileDir;
        if (u.DumpFiles is { } dfn && dfn > 0)
            tip += Loc.T("\n界面转储（ui-stall-*.dmp）只保留最近 2 份，更早的自动清理");
        LogUsage.ToolTip = tip;

        // 日志清空了但还留着采集包 / 本机档案时按钮仍要可点 —— 否则"清理它们"没有入口
        ClearButton.IsEnabled = logFiles > 0 || packFiles > 0 || (u.ProfileFiles ?? 0) > 0;

        // 重启后从磁盘找回上一次采集包，恢复「提交 / 定位 / 复制全文」入口
        RestoreAdoptPack(u);
    }

    // ================================================================ 写入

    /// <summary>开始 / 结束（同一颗按钮两态）：状态以**后端返回**为准，不靠界面自己翻。</summary>
    private async void Cap_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var stopping = _capActive;
        _busy = true;
        CapButton.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => _api.Post(
                stopping ? "/api/app/log/capture/stop" : "/api/app/log/capture/start", new JsonObject()));

            if (!result.Ok)
            {
                Toast(result.Why(stopping ? Loc.T("结束记录失败") : Loc.T("开始记录失败")), false);
                // 失败也要把状态对齐：后端说没在记就回到"未在记录"，别卡在"记录中"
                if (result.Raw?["capture"] is JsonObject cap)
                    RenderCapture(cap.Deserialize<AboutCaptureDto>(ApiResponse.JsonOptions) ?? new AboutCaptureDto());
                else LoadAbout();
                return;
            }

            if (stopping)
            {
                var ex = result.Raw?["export"];
                var file = ex?["file"] is JsonValue fv && fv.TryGetValue(out string? f) ? f : Loc.T("日志");
                var lines = ex?["lines"]?.ToString();
                Toast(Loc.T($"已导出 {file}（{(lines ?? "?")} 行）"), true);
            }
            else
            {
                Toast(Loc.T("已开始记录：复现问题后按「结束并导出」"), true);
            }

            if (result.Raw?["capture"] is JsonObject cap2)
                RenderCapture(cap2.Deserialize<AboutCaptureDto>(ApiResponse.JsonOptions) ?? new AboutCaptureDto());
            else LoadAbout();
            LoadUsage();     // 顺手对齐占用（导出会多一个文件）
        }
        finally
        {
            _busy = false;
            UpdateCapEnabled();   // 日志关着时别顺手把它又点亮；自动段在录时也不许手动再开一段
        }
    }

    /// <summary>
    /// 日志总开关：关 = 后端立刻放开文件句柄（此后一行都不落盘），开 = 立刻接着写。
    /// 状态**以返回值为准**（成功后重新拉一次 about），开关不自己翻 —— 与自动记录那颗同一纪律。
    /// 关掉不删任何历史文件，要腾空间请用下面的「清理」。
    /// </summary>
    private async void LogSwitch_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var want = !LogSwitch.IsOn;
        _busy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/settings",
                new JsonObject { ["log_enabled"] = want }));
            var note = result.Raw?["note"] is JsonValue nv && nv.TryGetValue(out string? ns) ? ns : null;
            Toast(result.Ok ? (note ?? (want ? Loc.T("已开始写日志") : Loc.T("已停止写日志")))
                : result.Why(Loc.T("切换日志开关失败")), result.Ok);
        }
        finally
        {
            _busy = false;
            LoadAbout();      // 无论成败都回到真值
        }
    }

    private async void Auto_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var want = !AutoSwitch.IsOn;
        _busy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/settings",
                new JsonObject { ["log_auto"] = want }));
            var note = result.Raw?["note"] is JsonValue nv && nv.TryGetValue(out string? ns) ? ns : null;
            Toast(result.Ok ? (note ?? (want ? Loc.T("已开启自动记录") : Loc.T("已关闭自动记录")))
                : result.Why(Loc.T("自动记录保存失败")), result.Ok);
        }
        finally
        {
            _busy = false;
            LoadAbout();      // 无论成败都回到真值
        }
    }

    /// <summary>
    /// 触发温度滑块：只改读数，停手 350ms 才提交（拖动中每一格都发 POST 会把
    /// presets.log 写爆，而且返回的快照会把滑块拽回去 —— 与背光档位同一个处理）。
    /// </summary>
    private void AutoTemp_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var t = (int)Math.Round(AutoTempSlider.Value);
        AutoTempValue.Text = t.ToString(CultureInfo.InvariantCulture);
        if (_autoTempSyncing) return;

        _autoTempTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _autoTempTimer.Stop();
        _autoTempTimer.Tick -= AutoTempTimer_Tick;
        _autoTempTimer.Tick += AutoTempTimer_Tick;
        _autoTempTimer.Start();
    }

    private void AutoTempTimer_Tick(object? sender, EventArgs e)
    {
        _autoTempTimer?.Stop();
        if (_busy) { _autoTempTimer?.Start(); return; }   // 有别的写在跑：下一拍再试
        _ = CommitAutoTempAsync((int)Math.Round(AutoTempSlider.Value));
    }

    private async Task CommitAutoTempAsync(int t)
    {
        _busy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/settings",
                new JsonObject { ["log_auto_temp"] = t }));
            var back = result.Raw?["log_auto_temp"]?.ToString();
            Toast(result.Ok ? Loc.T($"触发温度：{back ?? t.ToString(CultureInfo.InvariantCulture)}°C")
                : result.Why(Loc.T("触发温度保存失败")), result.Ok);
        }
        finally
        {
            _busy = false;
            LoadAbout();      // 无论成败都回到真值
        }
    }

    /// <summary>
    /// 清理：先拉实时占用 → 确认框摆出"删几个、多大" → 才真删（删除不可逆）。
    ///
    /// 采集包（logs\adopt-*）与机型档案（devices\*.json）**默认都不清**：前者是要发给作者的
    /// 交付物，后者是本机采出来的偏移 —— 只有确认框里明确选"都清"才带上
    /// `packs:true` / `profiles:true`。
    /// 档案目录是源码仓库时后端会拒（那是手改真源），这里连选项都不摆。
    /// ⚠️ 采集包原来**根本清不掉**（只认三类日志文件，界面还报 0 B，2026-11-08 用户报）。
    /// </summary>
    private async void Clear_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        ClearButton.IsEnabled = false;
        LogUsageDto? usage;
        try
        {
            usage = await Task.Run(() => _api.LogUsage());
        }
        catch
        {
            usage = null;
        }
        ClearButton.IsEnabled = true;

        if (usage is null || usage.Ok != true)
        {
            Toast(Loc.T("读取日志占用失败，请稍后重试"), false);
            return;
        }

        var cap = usage.CapFiles is { } cf && cf > 0 ? Loc.T($"（其中区间导出 {cf} 个）") : "";
        var logFiles = usage.Files ?? 0;
        var logText = Loc.T($"日志：{logFiles} 个文件，合计 {Humanize.TryBytes(usage.Bytes) ?? "0 B"}{cap}。\n")
                      + Loc.T("会删掉 logs 目录里的日志文件：当天与历史日志（cc-*.log）、轮转旧档（cc-*.old.log）、")
                      + Loc.T("区间记录导出（capture-*.log）、崩溃现场（crash-*.log）、界面转储（ui-stall-*.dmp）。正在写的那份当天日志也会被清掉，随后立刻新建一份空的继续写。");

        var profFiles = usage.ProfileFiles ?? 0;
        var profCleanable = usage.ProfileCleanable != false;
        var packFiles = usage.PackFiles ?? 0;
        var withProfiles = false;
        var withPacks = false;

        var hasProfiles = profFiles > 0 && profCleanable;
        var hasPacks = packFiles > 0;

        if (hasPacks || hasProfiles)
        {
            // 三个问题一次问清：只清日志（保守默认） / 连采集包、档案一起清 / 取消
            // ⚠️ 默认必须是「只清日志」：采集包是要发给作者的交付物、档案是本机标定结果，
            //    回车就把它们删掉是绝不能接受的默认态。
            var extra = new System.Text.StringBuilder(logText);

            if (hasPacks)
            {
                var names = usage.PackNames ?? [];
                var list = string.Join("\n", names.Take(4).Select(n => "  · " + n));
                if (names.Count > 4) list += Loc.T($"\n  · 另有 {names.Count - 4} 个");
                extra.Append(Loc.T("\n\n采集包：")).Append(packFiles)
                     .Append(Loc.T(" 个，合计 ")).Append(Humanize.TryBytes(usage.PackBytes) ?? "0 B")
                     .Append(Loc.T("（logs\\adopt-*.json 与同名 .txt —— 「完整采集」生成、要发给作者的那份）"))
                     .Append(list.Length > 0 ? "\n" + list : "");
            }

            if (hasProfiles)
            {
                var names = usage.ProfileNames ?? [];
                var list = string.Join("\n", names.Take(4).Select(n => "  · " + n));
                if (names.Count > 4) list += Loc.T($"\n  · 另有 {names.Count - 4} 个");
                extra.Append(Loc.T("\n\n机型档案：")).Append(profFiles)
                     .Append(Loc.T(" 个，合计 ")).Append(Humanize.TryBytes(usage.ProfileBytes) ?? "0 B")
                     .Append(Loc.T("（完整采集给本机存的温度/转速偏移）"))
                     .Append(list.Length > 0 ? "\n" + list : "")
                     .Append(Loc.T("\n删掉后要重启控制中心才会回落到内置档案；重启之前仍在用内存里那份。"));
            }

            extra.Append(Loc.T("\n\n删除后都不可恢复。"));

            var allLabel = hasPacks && hasProfiles ? Loc.T("全部清掉")
                : hasPacks ? Loc.T("日志和采集包都清")
                : Loc.T("日志和档案都清");

            var pick = await UiDialog.ChooseAsync(this, Loc.T("清理日志，还是连采集包/档案一起清？"),
                extra.ToString(),
                [
                    ("logs", Loc.T("只清日志"), true, false),
                    ("all", allLabel, false, true),
                    ("cancel", Loc.T("取消"), false, false),
                ]);
            if (pick is null or "cancel") return;
            withPacks = pick == "all" && hasPacks;
            withProfiles = pick == "all" && hasProfiles;
        }
        else
        {
            // 没有采集包 / 档案要清（或档案在源码目录里不给清）：维持原来的二选一
            var profNote = profFiles > 0 && !profCleanable
                ? Loc.T($"\n\n机型档案 {profFiles} 个在源码仓库目录里，本次不会动它们。")
                : "";
            var go = await UiDialog.ConfirmAsync(this, Loc.T("清理日志文件？"),
                logText + Loc.T("\n\n删除后不可恢复。") + profNote,
                Loc.T("确认清理"), Loc.T("取消"), danger: true);
            if (!go) return;
        }

        _busy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/log/clear",
                new JsonObject { ["packs"] = withPacks, ["profiles"] = withProfiles }));
            if (result.Ok)
            {
                var deleted = Long(result.Raw?["deleted"]);
                var freed = Long(result.Raw?["freed"]);
                var packDeleted = Long(result.Raw?["packs_deleted"]);
                var packFreed = Long(result.Raw?["packs_freed"]);
                var profDeleted = Long(result.Raw?["profiles_deleted"]);
                var profFreed = Long(result.Raw?["profiles_freed"]);

                // 回执要把"删了几类"说全 —— 只报日志会让用户以为采集包还躺在那里
                var what = new List<string> { Loc.T($"{deleted} 个日志/转储") };
                if (packDeleted > 0) what.Add(Loc.T($"{packDeleted} 个采集包"));
                if (profDeleted > 0) what.Add(Loc.T($"{profDeleted} 个机型档案"));

                var tail = profDeleted > 0 ? Loc.T("；重启后档案才回落") : "";
                Toast(Loc.T($"已清理 {string.Join(" + ", what)}，")
                      + Loc.T($"释放 {Humanize.TryBytes(freed + packFreed + profFreed) ?? "0 B"}{tail}"), true);

                // 采集包删掉了就别再在界面上指着它（「提交采集包」那个按钮会指向不存在的文件）
                if (packDeleted > 0 && _adoptPackPath is { Length: > 0 } pack
                    && !System.IO.File.Exists(pack))
                {
                    _adoptPackPath = null;
                    AdoptSubmitButton.Visibility = Visibility.Collapsed;
                    AdoptHint.Text = Loc.T("采集包已随这次清理删除 —— 要发给作者的话请重新采集。");
                }

                if (profDeleted > 0)
                {
                    AdoptRestartButton.Visibility = Visibility.Collapsed;
                    AdoptState.Text = Loc.T("本机档案已清理（重启后回落内置档案）");
                }

                // 后端拒了档案/没删掉（源码目录 / 被占用）：日志已经清了，这里只补一句实话
                if (Text(result.Raw?["profile_error"]) is { Length: > 0 } why)
                    Toast(why, false);
                if (Text(result.Raw?["packs_error"]) is { Length: > 0 } pwhy)
                    Toast(pwhy, false);
            }
            else
            {
                Toast(result.Why(Loc.T("清理失败")), false);
            }
        }
        finally
        {
            _busy = false;
            LoadUsage();
            LoadAbout();
        }
    }

    private async void Open_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var result = await Task.Run(() => _api.Post("/api/app/log/open", new JsonObject()));
        if (!result.Ok) Toast(result.Why(Loc.T("打不开日志目录")), false);
    }

    /// <summary>「崩溃现场 · 打开文件」：在资源管理器里选中最新那份崩溃现场文件。</summary>
    private async void CrashOpen_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var body = new JsonObject();
        if (_crashFile is { Length: > 0 } f) body["select"] = f;
        var result = await Task.Run(() => _api.Post("/api/app/log/open", body));
        if (!result.Ok) Toast(result.Why(Loc.T("打不开崩溃现场文件")), false);
    }
}
