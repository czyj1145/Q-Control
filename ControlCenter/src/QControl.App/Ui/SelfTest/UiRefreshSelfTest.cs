using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using QControl.App.Ui.Controls;
using QControl.App.Http.Contract;
using QControl.App.Ui.Views;

namespace QControl.App.Ui.SelfTest;

/// <summary>
/// 「重复点侧栏同一项 = 刷新这一页」的自检 —— <c>--ui-refresh-selftest</c>。
///
/// 为什么值得单独一条：这条路径**只有"第二次点同一项"才走得到**（<c>ShowPage</c> 里
/// <c>changed == false</c> 的分支），截图和一次性开窗都验不出来。而它要调的
/// <see cref="RefreshPage"/> 会挨页去碰各页自己的加载函数（读计划任务 COM、枚举进程、
/// 后台采集硬件档案…），任何一页在"页面已建好、控件已进树"的状态下出问题，用户看到
/// 的就是"点一下侧栏就闪退"。所以：八页各点两下，全过才算通过。
///
/// 同时钉住一条设计意图：重复点击是**原地刷新，不是重建页面**。若哪天有人在
/// <c>ShowPage</c> 里把它改成重建，页面实例会换掉、滚动位置和编辑态全丢，
/// 这里的 <see cref="object.ReferenceEquals"/> 会当场报出来。
///
/// ⚠️ 只读：不建 AppState（不碰 EC、不占端口、不提权），日常实例在跑时也能安全跑。
/// </summary>
internal static class UiRefreshSelfTest
{
    /// <summary>侧栏全部八页（顺序同侧栏）。</summary>
    private static readonly string[] Pages =
        ["dash", "perf", "cool", "light", "sys", "hw", "about", "set"];

    /// <summary>
    /// 点完之后等多久再关窗。Refresh 里的异步拉取（Offload 到线程池 / 后台采集硬件档案）
    /// 要时间跑回来 —— 等太短就等于没验到"结果落回界面"那一步。
    /// </summary>
    private const int SettleMs = 900;

    /// <summary>
    /// 「跟随系统」按钮必须跟着 <see cref="UiTheme.Mode"/> 走 —— 而且要在**重复点击
    /// 侧栏「设置」**这条路径上就归位，不能等切页。
    /// 断的是同步结果：这条路径上若把主题同步塞进后台读（`Offload`），这里会当场失败。
    /// </summary>
    private static string? ThemeAutoFollowsMode(MainWindow window)
    {
        window.ShowPage("set");
        if (window.PageHost.Content is not SettingsView view) return "设置页没有挂到 PageHost 上";

        UiTheme.SetMode(ThemeMode.Auto);
        window.ShowPage("set");                     // 重复点当前项 ⇒ 刷新
        if (ReadThemeAuto(view) != true) return "选着「跟随系统」时，刷新后按钮没亮起";
        if (view.ThemeTag.Text != Loc.T("跟随系统"))
            return "跟随系统时卡片标签与「外观」按钮描述不一致";

        UiTheme.SetMode(ThemeMode.Light);           // 等价于顶栏那颗按钮切到日间
        window.ShowPage("set");
        if (ReadThemeAuto(view) != false)
            return "切到日间（已退出跟随）后，重复点「设置」按钮仍停在开启状态";
        if (view.ThemeTag.Text != Loc.T("日间"))
            return "日间模式下卡片标签没有跟「外观」按钮统一";

        UiTheme.SetMode(ThemeMode.Dark);
        window.ShowPage("set");
        if (ReadThemeAuto(view) != false) return "切回夜间（已退出跟随）后按钮没有取消选中";
        if (view.ThemeTag.Text != Loc.T("夜间"))
            return "夜间模式下卡片标签没有跟「外观」按钮统一";
        if (!Equals(window.FindName("AppearanceSwitch") is Button sw ? sw.ToolTip : null,
                    Loc.T("切换夜间 / 日间")))
            return "顶栏外观按钮提示与设置页「夜间 / 日间」描述不一致";
        return null;
    }

    /// <summary>提示条是否已经建出来（＝「已刷新」那条至少弹过一次）。</summary>
    private static bool ToastShown(MainWindow window)
    {
        var field = typeof(MainWindow).GetField("_toast",
            BindingFlags.Instance | BindingFlags.NonPublic);
        return field?.GetValue(window) is Border;
    }

    private static bool? ReadThemeAuto(SettingsView view)
    {
        var button = PageControls(view).OfType<Button>()
            .SingleOrDefault(b => Equals(b.Content,Loc.T("跟随系统")));
        return button == null ? null : ReferenceEquals(button.Background,button.FindResource("AccSoftBrush"));
    }

    private static IEnumerable<UIElement> PageControls(DependencyObject root)
    {
        if (root is UIElement element) yield return element;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            foreach (var descendant in PageControls(child))
                yield return descendant;
    }

    // 模板内的 Border 不在逻辑树里，切换布局后检查实际显示的控件。
    private static void CheckCurveMarker()
    {
        var drawing = new DrawingGroup();
        using (var dc = drawing.Open())
            Controls.CurveEditor.DrawMarker(dc, Brushes.Black, null, new Point(4, 4), 4);
        var shape = ((GeometryDrawing)drawing.Children[0]).Geometry;
        if (UiTheme.Rounded ? shape is not EllipseGeometry : shape is not RectangleGeometry)
            throw new InvalidOperationException("曲线点位未跟随界面风格");
    }

    private static void CheckConsoleEdges(DependencyObject node, string page)
    {
        if (node is UIElement { IsVisible: false }) return;
        if (node is Slider slider && slider.Template != slider.FindResource("ConsoleRange"))
            throw new InvalidOperationException($"{page} 滑块未使用共享风格模板");
        if (node is StackPanel { Name: "PreferenceGroups" } groups)
        {
            var cards = groups.Children.OfType<Border>().ToArray();
            for (int i = 1; i < cards.Length; i++)
            {
                var gap = cards[i].TranslatePoint(default, cards[i-1]).Y - cards[i-1].ActualHeight;
                if (Math.Abs(gap - (UiTheme.Rounded ? 6 : 0)) > 1)
                    throw new InvalidOperationException($"设置卡片间距异常 {gap}");
            }
        }
        if (UiTheme.Rounded)
        {
            if (node is Border { Name: "Handle" } handle && Math.Abs(handle.ActualWidth - handle.ActualHeight) > 0.01)
                throw new InvalidOperationException($"{page} 滑块手柄不是正圆");
            if (node is Border { CornerRadius.TopLeft: 12, Child: TextBlock } badge &&
                badge.Padding.Left != badge.Padding.Right)
                throw new InvalidOperationException($"{page} 胶囊左右留白不一致");
            if (node is Border { CornerRadius.TopLeft: 0 } box &&
                (box is Controls.CutCornerBorder || box.Name is "Face" or "Box" or "Handle" or "Tile" or "Track"))
                throw new InvalidOperationException($"{page} 圆润风格仍有直角控件 {box.Name}");
            if (node is Grid { Clip: PathGeometry } && page == "dash")
                throw new InvalidOperationException("总览仍有切角");
        }
        else if (node is Border border && border.CornerRadius != default)
            throw new InvalidOperationException(
                $"{page} 新版仍有圆角 {border.CornerRadius} ({border.TemplatedParent?.GetType().Name} / {border.Name})");
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            CheckConsoleEdges(VisualTreeHelper.GetChild(node,i), page);
    }

    private static void CheckTrendWindow(TrendSurface trend)
    {
        byte[] Render()
        {
            trend.UpdateLayout();
            var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(800,300,96,96,PixelFormats.Pbgra32);
            bitmap.Render(trend);
            var pixels = new byte[800 * 300 * 4];
            bitmap.CopyPixels(pixels, 800 * 4, 0);
            return pixels;
        }

        List<HistoryPointsItemDto> points =
        [
            new() { T = 0, CpuT = 99 }, new() { T = 1, CpuT = 42, GpuP = 21 },
            new() { T = 33, CpuT = null, GpuP = double.NaN }, new() { T = 61, CpuT = 50, GpuP = 17 }
        ];
        trend.SetPeriod(60);
        trend.Update(new HistoryDto { Points = points });
        var clipped = Render();
        trend.ResetPlot();
        trend.Update(new HistoryDto { Points = points.GetRange(1, points.Count - 1) });
        if (!clipped.AsSpan().SequenceEqual(Render()))
            throw new InvalidOperationException("趋势图裁剪后与仅显示可见采样点的结果不一致");
        trend.SetPeriod(150);
        trend.Update(new HistoryDto { Points = points });
        if (clipped.AsSpan().SequenceEqual(Render()))
            throw new InvalidOperationException("趋势图扩大时间窗后没有重新显示较早的采样点");

        HistoryDto Samples(double at, double? power) => new() { Points = [
            new() { T = 0, CpuP = 40, GpuT = 31 }, new() { T = 5, CpuP = 40, GpuT = 31 },
            new() { T = at, CpuP = power, GpuT = 31 }, new() { T = 20, CpuP = 40, GpuT = 31 }
        ] };
        trend.Update(Samples(10, 40));
        var flat = Render();
        trend.Update(Samples(10, 90));
        var peak = Render();
        trend.Update(Samples(15, 90));
        var shifted = Render();
        trend.Update(Samples(10, null));
        var gap = Render();
        trend.Update(Samples(10, 40));
        if (flat.AsSpan().SequenceEqual(peak) || peak.AsSpan().SequenceEqual(shifted) ||
            flat.AsSpan().SequenceEqual(gap) || !flat.AsSpan().SequenceEqual(Render()))
            throw new InvalidOperationException("趋势图未更新水平段、峰值、时间位置或缺测断点");
    }

    // 只推送内存样本，不触发设备操作。首帧到达前 LocalApi 没有机型配置。
    private static void CheckConsoleReadings(MainWindow window)
    {
        const long gb = 1L << 30;
        var status = new StatusDto
        {
            Device = new() { MachineTrusted=true,Caps=new() { EcRead=true,FanCount=2,PerfModes=["office","game","beast"] } },
            Perf = new() { Mode="game" }, Ec = new() { Fan1Rpm=2710,Fan2Rpm=2300 },
            Memory = new() { Used=3*gb,Total=10*gb }, Hwmon = new() { Vmem=new() { UsedGb=7,LimitGb=10 } },
            DiskInfo = [new() { VolumeBytes=100*gb,UsedBytes=44*gb },new() { VolumeBytes=100*gb,UsedBytes=56*gb }]
        };
        var fan = new FanCurveStateDto { Enabled=true,MinDuty=30,Hysteresis=3,TempWall=92,MinInterval=5,AppliedDutyCpu=54 };
        var page = (DependencyObject)window.PageHost.Content;
        void Require(params string[] values)
        {
            var visible = PageControls(page).OfType<TextBlock>().Where(t=>t.IsVisible).Select(t=>t.Text).ToHashSet();
            foreach (var value in values)
                if (!visible.Contains(value)) throw new InvalidOperationException($"新版页面缺少读数 {value}");
        }
        static void CheckBlocked(TextBlock note,FrameworkElement[] areas,params FrameworkElement[] content)
        {
            var enabled = areas.Select(a => a.IsEnabled).ToArray();
            var shaded = content.Select(EcBlockUi.GetShaded).ToArray();
            var visibility = note.Visibility;
            EcBlockUi.Apply(true,note,areas);
            if (note.Visibility != Visibility.Visible || areas.Any(a => a.IsEnabled || a.Opacity != 1))
                throw new InvalidOperationException("原厂占用时应禁用写入，但不降低区域透明度");
            if (EcBlockUi.GetShaded(note) || content.Any(c => !EcBlockUi.GetShaded(c)))
                throw new InvalidOperationException("受限内容应整块置灰，原因说明保持正常");
            EcBlockUi.Apply(false,note,areas);
            if (!areas.Select(a => a.IsEnabled).SequenceEqual(enabled) ||
                !content.Select(EcBlockUi.GetShaded).SequenceEqual(shaded))
                throw new InvalidOperationException("解除占用后控件状态未恢复");
            note.Visibility = visibility;
        }
        switch (page)
        {
            case ConsoleOverview dashboard:
                if (TrendSurface.Reading(100,0) != "100°C" || TrendSurface.Reading(49.8,3) != "50W" ||
                    TrendSurface.Reading(0,5) != "0%" || TrendSurface.Reading(null,1) != "")
                    throw new InvalidOperationException("历史趋势单位或缺失读数错误");
                dashboard.Update(status,null,fan);
                window.UpdateLayout();
                Require("30%","70%","50%","54%","Fn + Esc");
                // EC RAM 直读占空优先于曲线目标占空，且没有占空来源时不拿转速比冒充。
                dashboard.Update(new StatusDto
                {
                    Device = status.Device, Perf = status.Perf,
                    Ec = new() { Fan1Rpm=2710,Fan2Rpm=2300,Fan1Duty=61,Fan2Duty=47 }
                },null,fan);
                window.UpdateLayout();
                Require("61%","47%");
                if (PageControls(page).OfType<TextBlock>().Any(t=>t.IsVisible && t.Text=="54%"))
                    throw new InvalidOperationException("总览未优先使用 EC RAM 直读占空比");
                dashboard.Update(new StatusDto
                {
                    Device = status.Device, Perf = status.Perf,
                    Ec = new() { Fan1Rpm=2000,Fan2Rpm=1800 }
                },null,null);
                window.UpdateLayout();
                if (PageControls(page).OfType<TextBlock>().Any(t=>t.IsVisible && t.Text=="40%"))
                    throw new InvalidOperationException("无占空来源时总览显示了转速比");
                dashboard.Update(status,null,fan);
                window.UpdateLayout();
                var controls = PageControls(page).ToArray();
                var shortcuts = controls.OfType<Button>().Where(b => b.Template?.FindName("Veil",b) is Border).ToArray();
                if (shortcuts.Length != 6) throw new InvalidOperationException("快捷控制遮罩缺失");
                foreach (var button in shortcuts)
                {
                    var enabled = button.IsEnabled;
                    button.IsEnabled = false;
                    window.UpdateLayout();
                    var veil = (Border)button.Template.FindName("Veil",button);
                    if (!veil.IsVisible || veil.RenderSize != button.RenderSize ||
                        veil.TranslatePoint(new Point(),button) != new Point())
                        throw new InvalidOperationException("快捷控制遮罩未对齐");
                    button.IsEnabled = enabled;
                }
                var trend = controls.OfType<TrendSurface>().Single();
                CheckTrendWindow(trend);
                foreach (int count in new[] { 65, 1, 0, 33 })
                {
                    trend.Update(new HistoryDto { Points = Enumerable.Range(0,count)
                        .Select(i => new HistoryPointsItemDto { T = i, CpuT = 50+i }).ToList() });
                    trend.UpdateLayout();
                    var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(800,300,96,96,PixelFormats.Pbgra32);
                    bitmap.Render(trend);
                }
                trend.Update(null);
                var periods = controls.OfType<Button>().Where(b => b.Tag is int).ToArray();
                if (!periods.Select(b => (int)b.Tag).SequenceEqual(new[] { 60,150 }) ||
                    controls.OfType<Slider>().Count() != 2)
                    throw new InvalidOperationException("历史趋势仅允许两档，快捷区保留亮度及音量滑块");
                foreach (var period in periods)
                {
                    period.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    if (!Equals(period.Background,dashboard.FindResource("AccSoftBrush")))
                        throw new InvalidOperationException("历史趋势选中态未更新");
                }
                if (ConsoleOverview.NextBacklight(0) != 1 || ConsoleOverview.NextBacklight(1) != 2 ||
                    ConsoleOverview.NextBacklight(2) != 0 || ConsoleOverview.NextBacklight(null) != null ||
                    ConsoleOverview.NextBacklight(3) != null)
                    throw new InvalidOperationException("键盘背光三档循环错误");
                if (!ConsoleOverview.ManualMax(new() { Enabled=true, Mode="manual", AppliedDutyCpu=100, AppliedDutyGpu=100 }) ||
                    ConsoleOverview.ManualMax(new() { Enabled=true, Mode="auto", AppliedDutyCpu=100, AppliedDutyGpu=100 }) ||
                    ConsoleOverview.ManualMax(new() { Enabled=true, Mode="manual", AppliedDutyCpu=100, AppliedDutyGpu=100, AppliedDutySys=70 }))
                    throw new InvalidOperationException("最大转速误判了温控或手动档位");
                break;
            case SettingsView:
                if (PageControls(page).OfType<TextBlock>().Any(t=>t.Text==Loc.T("锁定 Win 键")))
                    throw new InvalidOperationException("新版设置不应重复快捷控制中的 Win 键锁");
                if (PageControls(page).OfType<Button>().Count(b => Equals(b.Content,Loc.T("恢复出厂设置"))) != 1)
                    throw new InvalidOperationException("设置页应有一个全局恢复入口");
                break;
            case CoolView cooling:
                CheckBlocked(cooling.EcBlockNote,[cooling.CurveGate,cooling.LockPanel,cooling.CurveBlock],
                    cooling.CurveGate,cooling.LockPanel,cooling.Editor,cooling.SlotsHost,cooling.CurveToolsRow);
                if (PageControls(page).OfType<Button>().Count(b => Equals(b.Content,Loc.T("恢复风扇出厂"))) != 1)
                    throw new InvalidOperationException("散热页应有一个风扇恢复入口");
                if (CoolView.SpeedPercent(2500,5000)!=50 || CoolView.SpeedPercent(6000,5000)!=100 ||
                    CoolView.SpeedPercent(0,5000)!=0 || CoolView.SpeedPercent(null,5000)!=null)
                    throw new InvalidOperationException("风扇转速比错误");
                if (CoolView.AppliedDuties(new() { Enabled=true, AppliedDutyCpu=63,AppliedDutyGpu=40,AppliedDutySys=88 }) != (63L,40L,88L) ||
                    CoolView.AppliedDuties(new() { Enabled=false, AppliedDutyCpu=63,AppliedDutyGpu=40,AppliedDutySys=88 }) != (null,null,null) ||
                    CoolView.AppliedDuties(new() { Enabled=true, Mode="manual", AppliedDutyCpu=90, AppliedDutyGpu=80, AppliedDutySys=70 }) != (null,null,null) ||
                    CoolView.AppliedDuties(new() { Enabled=true, EcHurricane=true,AppliedDutyCpu=80 }).Cpu.HasValue ||
                    CoolView.AppliedDuties(new() { Enabled=true, AppliedDutyGpu=255 }).Gpu.HasValue)
                    throw new InvalidOperationException("风扇占空比混用或未清除");
                CheckFanWheel();
                break;
            case ConsoleSystem system:
                system.Update(status,fan);
                window.UpdateLayout();
                Require("30% / 3 °C","92 / 89 °C","54%  ·  2710 RPM");
                var driveValue = PageControls(page).OfType<TextBlock>().First(t => t.Text == "44%");
                system.Update(new StatusDto { DiskInfo = [
                    new() { VolumeBytes=100*gb,UsedBytes=61*gb,Temp=42 },new() { Model="SSD B" }] },fan);
                window.UpdateLayout();
                Require("61%","42 °C","SSD B");
                if (driveValue.Text != "61%" || !driveValue.IsVisible)
                    throw new InvalidOperationException("存储设备更新时重复创建控件");
                system.Update(status,fan);
                break;
            case PerfView performance:
                var modeCells = performance.ModesHost.Children.OfType<Grid>().ToArray();
                if (modeCells.Length != 3 || modeCells.Any(cell => cell.Children.Count != 2 ||
                    cell.Children[0] is not CardButton || cell.Children[1] is not Border))
                    throw new InvalidOperationException("性能模式应逐个按钮遮罩");
                CheckBlocked(performance.EcBlockNote,[performance.ModesHost,performance.GfxBlock],
                    [performance.GfxBlock,..modeCells.Select(cell => (CardButton)cell.Children[0])]);
                var renderPower = typeof(PerfView).GetMethod("RenderCpuPower", BindingFlags.Instance|BindingFlags.NonPublic)!;
                var power = new LocalApi.CpuPowerInfo(true,45,80,false,false,null,null,null,null,null,null,null,true,"intel");
                var panel = performance.CpuPanel;
                typeof(CpuTuningPanel).GetMethod("Render", BindingFlags.Instance|BindingFlags.NonPublic|BindingFlags.DeclaredOnly)!
                    .Invoke(panel,[power]);
                renderPower.Invoke(performance,[power]);
                window.UpdateLayout();
                if (!performance.CpuStateBox.IsVisible || performance.CpuState.Text != Loc.T("TS 接管"))
                    throw new InvalidOperationException("未显示 TS 接管");
                if (performance.CpuStateBox.ToolTip is not string tsTip ||
                    !tsTip.Contains("ThrottleStop", StringComparison.Ordinal))
                    throw new InvalidOperationException("TS 接管胶囊缺少悬停说明");
                if (!EcBlockUi.GetShaded(panel) || !EcBlockUi.GetShaded(performance.CpuEntry) ||
                    !EcBlockUi.GetShaded(performance.CpuStateBox) || !EcBlockUi.GetShaded(performance.CpuRisk))
                    throw new InvalidOperationException("TS 接管后 CPU 配置未整卡置灰");
                // 接管说明只在卡头胶囊（悬停即出），面板里不再重复占一行
                if (panel.StateLine.IsVisible)
                    throw new InvalidOperationException("TS 接管时面板内不应再显示接管说明");
                renderPower.Invoke(performance,[power with { TsRunning=false,XtuRunning=true }]);
                window.UpdateLayout();
                if (!EcBlockUi.GetShaded(panel) || !EcBlockUi.GetShaded(performance.CpuEntry) ||
                    !EcBlockUi.GetShaded(performance.CpuStateBox) || !EcBlockUi.GetShaded(performance.CpuRisk) ||
                    !performance.CpuStateBox.IsVisible || performance.CpuState.Text != Loc.T("XTU 接管"))
                    throw new InvalidOperationException("XTU 接管后 CPU 配置未整卡置灰");
                renderPower.Invoke(performance,[power with { TsRunning=false, VoltAvailable=true }]);
                window.UpdateLayout();
                if (!performance.CpuStateBox.IsVisible || performance.CpuState.Text == Loc.T("TS 接管") ||
                    performance.CpuState.Text == Loc.T("XTU 接管"))
                    throw new InvalidOperationException("TS 退出后胶囊未恢复状态");
                if (!Equals(performance.CpuStateBox.ToolTip, performance.CpuState.Text))
                    throw new InvalidOperationException("TS 退出后胶囊兜底悬停说明未恢复");
                if (!EcBlockUi.GetShaded(panel) || !EcBlockUi.GetShaded(performance.CpuRisk) ||
                    EcBlockUi.GetShaded(performance.CpuEntry) || EcBlockUi.GetShaded(performance.CpuStateBox) ||
                    !performance.CpuCfgSwitch.IsEnabled)
                    throw new InvalidOperationException("关闭总开关时仅横线下方区域置灰，开关栏保持正常");
                foreach (var key in new[] { "c2", "c3", "c1" })
                {
                    renderPower.Invoke(performance,[power with { TsRunning=false,CpuEnabled=true,ActiveConfig=key }]);
                    if (performance.CpuPanel.DisplayedConfig != key || !performance.CpuPanel.IsEnabled || EcBlockUi.GetShaded(panel) ||
                        EcBlockUi.GetShaded(performance.CpuRisk) || EcBlockUi.GetShaded(performance.CpuEntry) ||
                        !performance.CpuCfgSwitch.IsEnabled)
                        throw new InvalidOperationException("CPU 配置未同步到 " + key);
                }
                break;
            case AboutView diagnostics:
                diagnostics.UpdateProfile(new StatusDto { Device = new() { Id="test-id",Name="Test Model",MachineTrusted=true } });
                window.UpdateLayout();
                Require("Test Model","test-id",Loc.T("已验证"));
                if (!diagnostics.AdoptProgressBox.IsVisible || diagnostics.AdoptSegGrid.ColumnDefinitions.Count != 4)
                    throw new InvalidOperationException("采集进度条待机时不可见");
                PageControls(page).OfType<Button>().Single(b => Equals(b.Content, Loc.T("刷新诊断")))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                window.UpdateLayout();
                foreach (var label in new[] { "前台私有工作集", "前台工作集", "前台专用内存", "前台托管堆", "前台线程数", "前台句柄数" })
                {
                    if (label == "前台私有工作集" && AppState.PrivateWorkingSetMb() <= 0) continue;
                    var metric = PageControls(page).OfType<Border>().Any(row => row.IsVisible &&
                        row.ToolTip is TextBlock { Text.Length: > 0 } &&
                        PageControls(row).OfType<TextBlock>().Any(t => t.Text == Loc.T(label)));
                    if (!metric) throw new InvalidOperationException($"缺少内存读数或说明 {label}");
                }
                var sample = PageControls(page).OfType<TextBlock>()
                    .Single(t => t.Text.StartsWith($"PID {Environment.ProcessId}  ·  ", StringComparison.Ordinal));
                if (!sample.IsVisible) throw new InvalidOperationException("内存采样时间不可见");
                foreach (var title in new[] { Loc.T("运行环境") + " · " + Loc.T("EC 通信诊断"), Loc.T("进程内存") })
                    if (!PageControls(page).OfType<TextBlock>().Any(t => t.IsVisible && t.Text == title))
                        throw new InvalidOperationException($"诊断卡片不可见 {title}");
                break;
            case LightView lighting:
                CheckBlocked(lighting.EcBlockNote,[lighting.Ctl],
                    lighting.TabsHost,lighting.EffHost,lighting.HexText,lighting.Wheel);
                static Color Ink(long effect,int zone,double seconds,int level=2)
                    => LightView.PreviewInk(effect,level,[255,100,32],zone,3,seconds);
                if (Ink(3,0,0)==Ink(3,0,1.5) || Ink(6,0,0)==Ink(6,0,2) ||
                    Ink(6,0,1)==Ink(6,1,1) || Ink(7,0,.1)==Ink(7,1,.1) || Ink(7,0,0)!=Ink(7,1,1) || Ink(7,0,0)==Ink(7,0,.05) ||
                    Ink(1,0,0)==Ink(1,0,0,1) || Ink(7,0,0,0)!=Ink(7,1,1,0))
                    throw new InvalidOperationException("灯效预览的时间、分区或亮度变化错误");
                if (!LightView.ParseHex("#2060e0",out var rgb) || rgb!=Color.FromRgb(32,96,224) ||
                    !LightView.ParseHex("FFFFFF",out _) || LightView.ParseHex("#FFFFFZ",out _) ||
                    LightView.ParseHex("#12345",out _))
                    throw new InvalidOperationException("背光 HEX 输入解析错误");
                lighting.Update(status);
                window.UpdateLayout();
                var profiles = PageControls(page).OfType<CardButton>()
                    .Where(b=>b.IsVisible && b.Tag is "office" or "game" or "beast" or "custom").ToList();
                if (profiles.Count != 4 || !profiles.Any(b=>b.IsOn && b.Tag is "game"))
                    throw new InvalidOperationException("背光档案没有跟随首帧机型和系统模式");
                // 仅预览，不触发松手写入。拖动时保留同一份键帽绘图，只换画刷。
                var preview = typeof(LightView).GetField("_lightingSurface", BindingFlags.Instance|BindingFlags.NonPublic)!
                    .GetValue(lighting) as FrameworkElement ?? throw new InvalidOperationException("缺少灯光预览");
                var pick = typeof(LightView).GetMethod("OnWheelPicked", BindingFlags.Instance|BindingFlags.NonPublic)!;
                pick.Invoke(lighting,[32,96,224,false]);
                if (!preview.IsArrangeValid || lighting.HexText.Text != "#2060E0")
                    throw new InvalidOperationException("拖动色盘时预览未同步或键盘重复布局");
                break;
        }
    }

    // 复用同一只完整的风扇，先满再降、重复刷新，并在小尺寸上检查最后 1% 的缺口。
    private static void CheckFanWheel()
    {
        foreach (int side in new[] { 52,66,85 })
        {
            var wheel = new CoolView.FanWheel { Background=Brushes.Black, Foreground=Brushes.White };
            var size = new Size(side,side);
            var pixels = new int[side*side];
            foreach (int? pct in new int?[] { 100,99,95,83,67,50,47,35,0,25,75,98,100,null })
            {
                wheel.Display(pct == 0 ? 0 : 6500, pct);
                wheel.Measure(size);
                wheel.Arrange(new Rect(size));
                wheel.UpdateLayout();
                var image = new System.Windows.Media.Imaging.RenderTargetBitmap(side,side,96,96,PixelFormats.Pbgra32);
                image.Render(wheel);
                image.CopyPixels(pixels,side*4,0);
                for (int step=0;step<100;step++)
                {
                    var theta = (step+.5) * Math.Tau / 100;
                    int x = (int)(side*(.5+37.0/84*Math.Sin(theta)));
                    int y = (int)(side*(.5-37.0/84*Math.Cos(theta)));
                    int pixel = pixels[side*y+x];
                    if (pct.HasValue ? ((pixel & 255) >= 128) != (step < pct.Value) : pixel != 0)
                        throw new InvalidOperationException($"风扇 {side}px 占空比 {pct}% 在 {step}% 处绘制错误");
                }
            }
        }
    }

    private static void CheckEditorCoordinates()
    {
        {
            var editor = new CurveEditor();
            byte[] Draw(double temperature, int floor = 30, int wall = 90, bool protecting = false)
            {
                editor.SetData([new(40, 35), new(90, 95)], temperature, 55, true, floor, wall, protecting);
                editor.UpdateLayout();
                var bitmap = new System.Windows.Media.Imaging.RenderTargetBitmap(516,284,96,96,PixelFormats.Pbgra32);
                bitmap.Render(editor);
                var pixels = new byte[516 * 284 * 4];
                bitmap.CopyPixels(pixels, 516 * 4, 0);
                return pixels;
            }
            foreach (var width in new[] { 355,516 })
            {
                var size = new Size(width,284);
                editor.Measure(size);
                editor.Arrange(new Rect(size));
                foreach (var point in new CurvePt[] { new(30,30),new(63,57),new(100,100) })
                    if (editor.FromCanvas(editor.ToCanvas(point),CurveEditor.TMin,CurveEditor.TMax) != point)
                        throw new InvalidOperationException($"曲线坐标往返不一致 {width} {point}");
                if (editor.FromCanvas(new Point(0,284),40,80) != new CurvePt(40,30) ||
                    editor.FromCanvas(new Point(width,0),40,80) != new CurvePt(80,100))
                    throw new InvalidOperationException("拖动曲线越过了相邻点或转速下限");
            }
            var first = Draw(52);
            if (first.AsSpan().SequenceEqual(Draw(63)) || first.AsSpan().SequenceEqual(Draw(52, floor: 45)) ||
                first.AsSpan().SequenceEqual(Draw(52, wall: 80)) || first.AsSpan().SequenceEqual(Draw(52, protecting: true)) ||
                !first.AsSpan().SequenceEqual(Draw(52)))
                throw new InvalidOperationException("曲线实时温度、转速下限或温度保护墙刷新错误");
        }
    }

    public static int Run()
    {
        string? error = null;

        var thread = new Thread(() =>
        {
            try
            {
                string? fail = null;
                var passed = 0;

                // 与 UiHost.Run 同一条规矩：会话开始先换一份干净的调色板字典
                // （见 UiReopenSelfTest 里那段说明）。
                UiTheme.ResetPalette();
                CheckEditorCoordinates();

                var window = new MainWindow(state: null)
                {
                    ShowInTaskbar = false,
                    WindowStartupLocation = WindowStartupLocation.Manual,
                    Left = -20000,          // 摆屏外：不闪、不抢焦点
                    Top = -20000,
                };
                window.Show();
                var original = UiTheme.Mode;
                UiTheme.SetMode(ThemeMode.Light);
                var originalAccent = UiTheme.Accent;
                var previousMode = UiTheme.Mode;
                foreach (var key in UiPalette.Presets.Select(p => p.Key).Append("#FF7A3D"))
                foreach (var accentMode in new[] { ThemeMode.Dark, ThemeMode.Light })
                {
                    UiTheme.SetMode(accentMode);
                    UiTheme.SetAccent(key);
                    if (((SolidColorBrush)window.FindResource("AccBrush")).Color != UiTheme.Palette.WithAccent(key).Acc)
                        throw new InvalidOperationException($"主题色切换失败 {key}");
                }
                UiTheme.SetMode(previousMode);
                UiTheme.SetAccent(originalAccent);
                var panel = window.FindResource("PanelBrush");
                var accent = window.FindResource("AccBrush");
                UiTheme.SetRounded(true);
                if (!ReferenceEquals(panel,window.FindResource("PanelBrush")) ||
                    !ReferenceEquals(accent,window.FindResource("AccBrush")) || window.DotField.IsVisible)
                    throw new InvalidOperationException("圆润风格改写配色或保留了点阵背景");
                foreach (var button in new[] { window.MinButton, window.MaxButton, window.CloseButton })
                {
                    if (button.Template.FindName("Hover",button) is not Border { CornerRadius.TopLeft: 8 } hover ||
                        hover.Margin != default || button.Width != 38 || button.Height != 38 ||
                        button.Template.FindName("Glyph",button) is not ContentPresenter { IsVisible: true } glyph ||
                        !Equals(glyph.Content,button.Content) || button.FontSize != 12)
                        throw new InvalidOperationException($"窗口按钮仍为硬朗风格 {button.Name}");
                }
                var spec = new Osd.OsdSpec("caps","Caps","On");
                foreach (var palette in new[] { Osd.OsdPalette.Light, Osd.OsdPalette.Dark })
                {
                    var soft = Osd.OsdCard.Render(spec,1,palette,true);
                    var square = Osd.OsdCard.Render(spec,1,palette,false);
                    if (soft.PremulBgra[3] != 0 || square.PremulBgra[3] == 0 ||
                        soft.PremulBgra[(soft.H / 2 * soft.W + soft.W / 2) * 4 + 3] == 0)
                        throw new InvalidOperationException("Fn 提示条圆角或底色异常");
                }
                var guide = new GuideWindow(new System.Text.Json.Nodes.JsonObject { ["hardware_only"] = true })
                {
                    Left = -20000, Top = -20000
                };
                guide.Show();
                guide.HwFansOther.Visibility = Visibility.Visible;
                guide.UpdateLayout();
                var chrome = System.Windows.Shell.WindowChrome.GetWindowChrome(guide);
                if (chrome.CornerRadius.TopLeft != 16 || guide.GuideFrame.BorderThickness != new Thickness(1) ||
                    guide.StepSeg1.CornerRadius.TopLeft == 0 ||
                    guide.HwFansOther.Template.FindName("Input",guide.HwFansOther) is not Border { CornerRadius.TopLeft: > 0 })
                    throw new InvalidOperationException("采集问卷仍有直角边框");
                CheckConsoleEdges(guide,"guide");
                UiTheme.SetMode(ThemeMode.Dark);
                if (window.PageIndex.Clip is not RectangleGeometry { RadiusX: 10 } ||
                    window.FindResource("PanelRadius") is not CornerRadius { TopLeft: 16 })
                    throw new InvalidOperationException("圆润风格未随主题保留");
                UiTheme.SetRounded(false);
                guide.UpdateLayout();
                if (chrome.CornerRadius.TopLeft != 0 || guide.GuideFrame.BorderThickness.Top != 3)
                    throw new InvalidOperationException("采集问卷未恢复硬朗风格");
                guide.Close();
                UiTheme.SetMode(original);
                if (window.PageIndex.Clip is not StreamGeometry || window.PageIndex.CornerRadius.TopLeft != 0)
                    throw new InvalidOperationException("硬朗风格未恢复");
                UiTheme.PreparePageStyles();
                if (UiTheme.Styles["MiniCard"] is not Style { IsSealed: true })
                    throw new InvalidOperationException("首次切页前未准备共享样式");

                foreach (var key in Pages)
                {
                    window.ShowPage(key);                      // 第一次：切过去（首次进入要建页）
                    var first = window.PageHost.Content;
                    window.ShowPage(key);                      // 第二次：重复点当前项 ⇒ 刷新
                    var again = window.PageHost.Content;

                    if (first is FrameworkElement page &&
                        !ReferenceEquals(page.FindResource("PageScroll"), UiTheme.Styles["PageScroll"]))
                    {
                        fail = $"{key} 页未复用本次窗口的样式";
                        break;
                    }

                    if (first is null)
                    {
                        fail = $"{key} 页切过去之后 PageHost 是空的";
                        break;
                    }
                    if (!ReferenceEquals(first, again))
                    {
                        fail = $"{key} 页在重复点击后被重建了（应为复用同一实例、原地刷新）";
                        break;
                    }
                    CheckConsoleReadings(window);
                    UiTheme.SetRounded(true);
                    window.UpdateLayout();
                    CheckCurveMarker();
                    CheckConsoleEdges(window.PageHost,key);
                    foreach (var about in PageControls(window.PageHost).OfType<AboutView>())
                    {
                        if (key == "set" && (about.UpdateRow.Background is null || about.UpdateRow.CornerRadius.BottomLeft == 0))
                            throw new InvalidOperationException("更新栏底色或圆角丢失");
                        if (key == "about" && about.AdoptSeg1.CornerRadius.TopLeft == 0)
                            throw new InvalidOperationException("采集进度条仍为直角");
                    }
                    if (!ReferenceEquals(first, window.PageHost.Content))
                        throw new InvalidOperationException($"{key} 切换圆润风格后重建了页面");
                    UiTheme.SetRounded(false);
                    window.UpdateLayout();
                    CheckCurveMarker();
                    CheckConsoleEdges(window.PageHost,key);
                    if (!window.ConsoleRail.IsVisible)
                        throw new InvalidOperationException($"导航栏不可见 {key}");
                    passed++;
                }

                // 在设置页切换时，其他页已脱离可视树。重新挂载后也必须使用当前风格。
                foreach (var rounded in new[] { true, false })
                {
                    window.ShowPage("set");
                    UiTheme.SetRounded(rounded);
                    foreach (var key in Pages)
                    {
                        window.ShowPage(key);
                        window.UpdateLayout();
                        CheckConsoleEdges(window.PageHost, key);
                    }
                }

                // 主题开关那条真实故障的回归（2026-10-24 用户报）：
                // 选着「跟随系统」→ 用顶栏那颗按钮切到日间（= 退出跟随）→ 点「设置」，
                // 开关必须当场关掉。原实现里这几项都是后台读，等回来要几百毫秒，
                // 用户看到的就是"点了没反应"，只有切页（Loaded 重新触发）才归位。
                if (fail is null) fail = ThemeAutoFollowsMode(window);

                // 刷新必须有可见反馈：光重拉数据，屏幕上一秒一变的数字看不出任何差别
                // （2026-10-24 用户报「点了没反应、需要的是能刷新」）。
                // 脉动是动画，读不出结果；这里验提示条确实被弹出来过 —— 只有走
                // 「重复点击 ⇒ RefreshPage + 反馈」那条分支才可能创建它。
                if (fail is null && !ToastShown(window))
                    fail = "重复点击没有触发刷新反馈（「已刷新」提示条没被弹出来）";

                if (fail is null)
                {
                    // 让各页 Refresh 里那几次异步读真正回来、落到控件上（这一步出异常
                    // 会被 Dispatcher 的未处理异常路径打出来，也就等于验到了）。
                    window.Closed += (_, _) => Dispatcher.CurrentDispatcher.InvokeShutdown();

                    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SettleMs) };
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        window.Close();
                    };
                    timer.Start();
                    Dispatcher.Run();
                }
                else
                {
                    window.Close();
                    error = fail;
                }

                if (fail is null)
                    Console.WriteLine(Loc.T($"[refresh] 全部通过（{passed} 页各点两下：切过去 + 原地刷新；")
                        + Loc.T("设置页「跟随系统」按钮随模式当场归位）"));
            }
            catch (Exception ex)
            {
                error = ex.ToString();
            }
        })
        {
            IsBackground = true,
            Name = "cc-ui-refresh",
        };
        thread.SetApartmentState(ApartmentState.STA);

        thread.Start();
        // 超时就不等了：真卡在消息循环里时，无参 Join 会把整条自检（连 CI）挂死。
        if (!thread.Join(TimeSpan.FromSeconds(60)) && error is null)
            error = "自检线程 60s 内没有结束（消息循环没收尾）";

        if (error is null) return 0;

        Console.Error.WriteLine($"[refresh] FAIL {error}");
        return 2;
    }
}
