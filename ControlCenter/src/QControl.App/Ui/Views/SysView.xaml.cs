using System.Globalization;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Threading;
using QControl.App.Http.Contract;
using QControl.App.Ui.Controls;
using QControl.Core.Text;

namespace QControl.App.Ui.Views;

/// <summary>
/// 系统页：存储 / 电池 / 运行状态 / 机型配置 四张卡。
///
/// 数据来源分两条，别混：
///   · 存储/电池/运行状态 = **每秒快照**（主窗口推 <see cref="Update"/>）；
///   · 机型配置四条滑块 = <see cref="LocalApi.FanState"/>（纯内存，可随取随用），
///     进页时拉一次、之后每 5 秒对齐一次。
///
/// 写口分两种（别"统一"）：
///   · 转速下限 / 迟滞 / 最小写入间隔 → <c>POST /api/model/preset</c>（presets.fan.*）；
///   · 温度保护墙 → <c>POST /api/fancurve/config</c>（与曲线画布上那条红竖带同一个值）；
///
/// 显示纪律：哪一段没数据就整段/整行不出现（<see cref="KvRow.Set(null)"/>），
/// 绝不摆 "--" 占位；「电量」是卡的主读数，恒显示。
/// </summary>
public partial class SysView : UserControl
{
    /// <summary>一条滑块的值写到哪里（对应不同的校验与收尾）。</summary>
    private enum SliderTarget
    {
        /// <summary>POST /api/model/preset，path = ["fan", key]。</summary>
        FanPreset,
        /// <summary>POST /api/fancurve/config，temp_wall。</summary>
        FanConfig,
    }

    /// <summary>
    /// 四条滑块：key = 写入口的字段名；前三条走 model/preset，temp_wall 走 fancurve/config。
    /// <see cref="Hint"/> = 悬停说明，null = 不挂。
    /// </summary>
    private sealed record SliderSpec(
        string Key, string Label, string Unit, double Min, double Max, double Step, int Digits,
        SliderTarget Target = SliderTarget.FanPreset, string? Hint = null);

    private static SliderSpec[] Sliders =>
    [
        new("min_duty", Loc.T("转速下限"), "%", 30, 60, 1, 0),
        new("hysteresis", Loc.T("迟滞"), "°C", 0.5, 8, 0.5, 1, Hint:
            Loc.T("两个作用：① 曲线算出的转速与已写入的相差达到此值才真正写 EC，温度小幅抖动时不会让风扇反复微调；")
            + Loc.T("② 摸到温度保护墙后，需回落到（墙 − 迟滞）以下才恢复曲线")),
        new("min_interval", Loc.T("最小写入间隔"), "s", 2, 20, 1, 0, Hint:
            Loc.T("两次写入 EC 的最小间隔（秒）：转速变化再快，也最多每这么久才调一次，减少 EC 写入；")
            + Loc.T("切性能档、重新接管、飓风等手动操作不受此限，立即生效")),
        new("temp_wall", Loc.T("温度保护墙"), "°C", 60, 100, 1, 0, SliderTarget.FanConfig,
            Loc.T("CPU / GPU 任一边达到即强制最高转速并告警，回落到（墙 − 迟滞）以下自动恢复曲线")),
    ];

    private readonly LocalApi _api;

    // 机型配置：每个滑块 = (盒子, 值文字, Slider, 规格)
    private readonly List<(Border Box, TextBlock Value, Slider Slider, SliderSpec Spec)> _cfgSliders = [];
    private readonly DispatcherTimer _cfgDebounce;

    /// <summary>
    /// 待落盘的滑块，按触发顺序去重。
    /// ⚠️ 必须是**队列**不是单槽：单槽时 300ms 内连着拖两条滑块，
    ///    后一条直接把前一条顶掉 ⇒ 只有最后一条真的写了。
    ///    同一条再动就先摘出来再排到队尾，值取写那一刻的 <c>Slider.Value</c>（= 最终态）。
    /// </summary>
    private readonly List<SliderSpec> _cfgPending = [];
    private bool _cfgBusy;

    private int _tick;
    private bool _cfgLoaded;

    /// <summary>
    /// 真值回写滑块期间置 true。
    /// ⚠️ 少了这个闸门，程序给 Slider.Value 赋值同样会引发 ValueChanged，被当成"用户拖了滑块"
    ///    ⇒ 进页那一次（60→95 之类）会静默 POST 一遍默认值并弹「温度保护墙：95 °C」。
    ///    照 LightView._suppress。
    /// </summary>
    private bool _cfgSyncing;

    internal SysView(LocalApi api, Button fanReset)
    {
        _api = api;
        InitializeConsole(new ConsoleLayout(this),fanReset);
        BuildSliders();

        // 拖滑块时不要每一格都落盘（model.json 一次完整写盘），停手 300ms 再写
        _cfgDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _cfgDebounce.Tick += CfgDebounce_Tick;

        Loaded += (_, _) =>
        {
            LoadModelTag();
            LoadFanConfig();
        };
    }

    // ================================================================ 构建

    /// <summary>
    /// 四条滑块各成一个盒子：标签一行、滑块独占下一行铺满整宽。
    /// 两列排布（固定两列：半幅宽下 auto-fit 会排出难看的 3+1）；
    /// </summary>
    private void BuildSliders()
    {
        var rows = (Sliders.Length + 1) / 2;
        for (var i = 0; i < Sliders.Length; i++)
        {
            var spec = Sliders[i];
            // ⚠️ 调色板画笔（TxtBrush/DimBrush…）**不能**在构造函数里 FindResource：
            //     UserControl 是 new 出来再塞进窗口的，那一刻没有父级，查不到窗口 Resources
            //     里的运行时键（DETAILS 里那条老坑）。用 SetResourceReference 挂动态引用，
            //     等页面进树后再解析 —— Theme.xaml 里的样式反而可以直接 FindResource。
            var value = new TextBlock
            {
                Text = Loc.T("读取中…"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            value.SetResourceReference(TextBlock.ForegroundProperty, "TxtBrush");
            // 等宽数字：每秒对齐真值时数字宽度不跳，行才不会抖
            System.Windows.Documents.Typography.SetNumeralAlignment(value, FontNumeralAlignment.Tabular);

            var box = new Border { Style = (Style)FindResource("CfgSliderBox") };
            var stack = new StackPanel();
            var head = new Grid();
            var headLabel = new TextBlock
            {
                Text = spec.Label,
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            headLabel.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
            {
                head.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                head.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                Grid.SetRow(value,1);
                headLabel.TextWrapping = TextWrapping.Wrap;
                value.HorizontalAlignment = HorizontalAlignment.Left;
                value.SetResourceReference(TextBlock.ForegroundProperty,"AccBrush");
                value.Margin = new Thickness(0,2,0,0);
                headLabel.FontSize = 12;
                box.Padding = new Thickness(0,2,0,2);
                box.Background = System.Windows.Media.Brushes.Transparent;
                box.BorderThickness = new Thickness(0);
            }
            head.Children.Add(headLabel);
            head.Children.Add(value);
            stack.Children.Add(head);

            var slider = new Slider
            {
                Style = (Style)FindResource("RangeSlider"),
                Minimum = spec.Min,
                Maximum = spec.Max,
                SmallChange = spec.Step,
                LargeChange = spec.Step,
                TickFrequency = spec.Step,
                IsSnapToTickEnabled = true,
                IsMoveToPointEnabled = true,      // 点轨道直接跳
                Margin = new Thickness(0, 7, 0, 0),
                Tag = spec,
            };
            slider.Margin = new Thickness(0,4,0,0);
            slider.ValueChanged += CfgSlider_ValueChanged;
            stack.Children.Add(slider);
            box.Child = stack;

            var row = i / 2;
            var col = i % 2;
            var region = EcBlockUi.Shade(box,box);
            Grid.SetRow(region, row);
            Grid.SetColumn(region, col);
            var bottom = row < rows - 1 ? 12 : 0;
            box.Margin = col == 0 ? new Thickness(0, 0, 6, bottom) : new Thickness(6, 0, 0, bottom);
            SliderGrid.Children.Add(region);
            _cfgSliders.Add((box, value, slider, spec));

            // 悬停说明：Hint 非空才挂。
            // 挂 box = 整块可悬停；head 再挂一份，标签行单独悬停也触发。
            if (spec.Hint is { } hint)
            {
                box.ToolTip = hint;
                head.ToolTip = hint;
            }
        }
    }

    // ================================================================ 每秒刷新

    /// <summary>
    /// 重新对齐这一页的"一次性数据"（重复点击侧栏「系统」时由 MainWindow 调）：
    /// 机型配置（卡头徽章 + 四条滑块）改过 model.json 之后靠它回填，不用切页再切回来。
    /// 滑块回写有 <see cref="_cfgSyncing"/> 闸着，不会顺手写一遍盘。
    /// </summary>
    public void Refresh()
    {
        LoadModelTag();
        LoadFanConfig();
    }

    /// <summary>
    /// 这台机器到底能不能写 EC —— 决定「可写/只读」徽章和 EC 参数滑块能不能点。
    ///
    /// 为什么需要（2026-11-02 用 `--device quanta-gmwmi-generic` 预览才看见）：
    /// 未适配机型上那几条滑块照旧能拖、徽章还写着「可写」，而写入口其实关着 ——
    /// 拖完什么都不会发生（曲线连温度都读不到）。这是最典型的"骗人的界面"。
    /// ⚠️ 只改可视状态，不改值：配置本身照旧由 model.json 决定。
    /// </summary>
    private void RenderWritable(StatusDto status)
    {
        var writable = status.Device?.WritesAllowed == true;
        if (RwTagText is not null)
        {
            RwTagText.Text = writable ? Loc.T("可写") : Loc.T("只读");
            if (RwTagHost.BorderThickness.Top == 0)
                ConsoleLayout.SetStatus(RwTagHost,RwTagText,writable);
            else
                RwTagHost.BorderBrush = UiTheme.PaletteBrush(writable ? "AccBrush" : "LineBrush") ?? RwTagHost.BorderBrush;
            RwTagHost.ToolTip = writable
                ? Loc.T("当前机型已标定，改这几项会真的写进 EC / 配置")
                : Loc.T("当前机型未标定 EC 写权限：这几项改了也不会下发（见 docs/DEVICES.md）");
        }

        foreach (var (box, _, _, spec) in _cfgSliders)
        {
            var on = writable;
            box.IsEnabled = on;
            box.ToolTip = on
                ? spec.Hint
                : Loc.T("这台机器还没有标定 EC 写入：参数可以看，但不会生效");
        }
    }

    internal static string Bytes(double gb)
        => gb >= 1024 ? $"{Fmt(gb / 1024, 1)} TB" : $"{Fmt(gb)} GB";

    // ================================================================ 机型配置

    /// <summary>
    /// 卡头状态胶囊只在 model.json 解析失败时出现（原因挂悬停提示）。
    /// 正常时整枚隐藏：原先的「使用默认配置 / 原厂值已探测」读的是 factory_specs.source
    /// （出厂基准来自注册表探测还是内置兜底），与用户在卡片里改没改配置无关，
    /// 改完滑块仍显示「使用默认配置」会被误读成改动没生效。
    /// </summary>
    private void LoadModelTag()
    {
        var err = _api.ModelLoadError;
        ModelTagHost.Visibility = err is null ? Visibility.Collapsed : Visibility.Visible;
        if (err is not null)
        {
            ModelTag.Text = Loc.T("model.json 解析失败");
            ModelTag.ToolTip = err;
        }
    }

    private void LoadFanConfig(FanCurveStateDto? snapshot = null)
    {
        if (_cfgBusy) return;

        // ⚠️ 队列里还有没落盘的滑块（松手后那 300ms 防抖窗口内）⇒ 这一拍**不回写**。
        //    2026-11-03 修：5 秒一次的定时对齐只要落在这个窗口里，就会把用户刚拖到的值改回
        //    后端的旧值；而下发时取的是 `Slider.Value`（见 CfgDebounce_Tick），
        //    于是「改回旧值 → 写旧值 → toast 说已保存」——用户的改动被悄悄吃掉，还不报错。
        //    队列一清（防抖那一批写完）就会在 finally 里重新对齐，所以这里跳过不会留下脏显示。
        if (_cfgPending.Count > 0) return;

        var fan = snapshot ?? _api.FanState();
        if (!_cfgLoaded) _cfgLoaded = true;

        // ⚠️ 回写期间必须挂起 ValueChanged（见 _cfgSyncing 的说明）：
        //    这段赋值和用户拖滑块走的是同一个事件，不闸住就等于"进页即写一遍"。
        _cfgSyncing = true;
        try
        {
            foreach (var (_, value, slider, spec) in _cfgSliders)
            {
                var now = spec.Key switch
                {
                    "min_duty" => fan?.MinDuty,
                    "hysteresis" => fan?.Hysteresis,
                    "min_interval" => fan?.MinInterval,
                    "temp_wall" => fan?.TempWall,
                    _ => null,
                };
                if (now is not { } v) continue;

                // ⚠️ 数值必须带单位（% / °C / s）—— 值后面紧跟 " " + spec.Unit。
                //    漏拼 spec.Unit 会让机型配置四条滑块只剩裸数字、读不懂。
                value.Text = v.ToString(spec.Digits == 0 ? "F0" : "F1", CultureInfo.InvariantCulture) + " " + spec.Unit;
                // 手指还按在滑块上时别回写（否则拖到一半被拽回去）
                if (!slider.IsMouseCaptureWithin && Math.Abs(slider.Value - v) > 0.001)
                    slider.Value = spec.Key == "hysteresis" ? Math.Round(v * 2) / 2 : Math.Round(v);
            }
        }
        finally
        {
            _cfgSyncing = false;
        }
    }

    private void CfgSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_cfgSyncing) return;                       // 真值回写，不是用户操作
        if (sender is not Slider { Tag: SliderSpec spec } slider) return;
        // 防御：事件只由 BuildSliders 建出来的滑块触发，理论上一定能找到；
        // 但只要将来有人在别处挂同一个处理器，First 会让异常冒到 Dispatcher 上。
        var entry = _cfgSliders.FirstOrDefault(x => ReferenceEquals(x.Slider, sender));
        if (entry.Slider is null) return;

        // 拖动中只改数字（即时反馈），写由防抖触发
        entry.Value.Text = slider.Value.ToString(spec.Digits == 0 ? "F0" : "F1", CultureInfo.InvariantCulture) + " " + spec.Unit;
        _cfgPending.Remove(spec);      // 已在队里就挪到队尾 —— 值取写那一刻的 Slider.Value
        _cfgPending.Add(spec);
        _cfgDebounce.Stop();
        _cfgDebounce.Start();
    }

    private async void CfgDebounce_Tick(object? sender, EventArgs e)
    {
        _cfgDebounce.Stop();
        if (_cfgPending.Count == 0) return;
        // 上一批还在写：队列留着，过一会儿再来（直接 return 会把这批丢在队列里没人认领）
        if (_cfgBusy)
        {
            _cfgDebounce.Start();
            return;
        }

        var batch = _cfgPending.ToList();
        _cfgPending.Clear();

        _cfgBusy = true;
        try
        {
            var results = new List<(bool Ok, string Text, string Label)>();
            foreach (var spec in batch)
            {
                var entry = _cfgSliders.FirstOrDefault(x => x.Spec.Key == spec.Key);
                if (entry.Slider is null) continue;     // 队列里的键已不在表里：跳过这一条
                var value = entry.Slider.Value;
                var shown = value.ToString(spec.Digits == 0 ? "F0" : "F1", CultureInfo.InvariantCulture) + " " + spec.Unit;

                JsonObject body;
                string endpoint;
                switch (spec.Target)
                {
                    case SliderTarget.FanConfig:
                        endpoint = "/api/fancurve/config";
                        body = new JsonObject { ["temp_wall"] = value };
                        break;
                    default:
                        endpoint = "/api/model/preset";
                        body = new JsonObject
                        {
                            ["path"] = new JsonArray("fan", spec.Key),
                            ["value"] = value,
                        };
                        break;
                }

                var result = await Task.Run(() => _api.Post(endpoint, body));
                results.Add((result.Ok,
                    result.Ok ? $"{spec.Label}：{shown}" : result.Why(Loc.T($"{spec.Label}保存失败")),
                    spec.Label));
            }

            // ⚠️ MainWindow 的 Toast 是**单条覆盖式**（同一个 Border，后一条直接盖掉前一条）：
            //    多条时逐条弹只有最后一条看得见，用户会以为前面那几条没存上 ⇒ 汇总成一条。
            //    单条保持原样，不动已经对的文案。
            if (results.Count == 1) Toast(results[0].Text, results[0].Ok);
            else if (results.All(r => r.Ok))
                Toast(Loc.T($"已保存 {results.Count} 项：") + string.Join("、", results.Select(r => r.Label)), true);
            else Toast(results.First(r => !r.Ok).Text, false);
        }
        finally
        {
            _cfgBusy = false;
            LoadFanConfig();      // 无论成败都回到真值（队列已清空，写期间新拖的会再排一次防抖）
        }
    }

    internal static async Task RestoreDefaultsAsync(UserControl owner, LocalApi api, Button button)
    {
        void Toast(string text,bool ok) => (Window.GetWindow(owner) as MainWindow)?.Toast(text,ok);
        var go = await UiDialog.ConfirmAsync(owner, Loc.T("恢复出厂设置？"),
            Loc.T("将重置控制中心的全部预设，包括性能、散热和背光配置。此操作无法撤销。\n\n")
            + Loc.T("风扇会恢复成真正的出厂状态：参数回默认，三档曲线从原厂 UserFan1/2/3 读回")
            + Loc.T("，停止自定义曲线并尝试交回固件控制。\n\n")
            + Loc.T("CPU 调校也会交回固件默认（Intel：清电压偏移并写回固件墙；AMD：释放 EC 覆盖）。"),
            Loc.T("恢复出厂"), Loc.T("取消"), danger: true);
        if (!go) return;

        button.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => api.Post("/api/model/reset", new JsonObject()));
            if (!result.Ok)
            {
                Toast(result.Why(Loc.T("恢复失败")), result.Ok);
                return;
            }
            var oem = result.Raw?["oem_curves"]?.AsObject();
            var n = oem?["written"]?.AsArray().Count ?? 0;

            // CPU 调校那一步可能单独失败（非管理员 / ThrottleStop 在跑 / 没有 MSR 通道）——
            // 配置确实回出厂了，但硬件没动，必须说清是哪一头，别让用户以为全好了。
            var cpu = result.Raw?["cpu_tuning"]?.AsObject();
            var cpuOk = cpu?["ok"]?.GetValue<bool>() == true;
            var amdCpu = cpu?["amd"]?.GetValue<bool>() == true;
            var wallWritten = cpu?["wall_written"]?.GetValue<bool>() == true;
            var voltFailed = cpu?["volt_failed"]?.GetValue<bool>() == true;
            var voltErr = cpu?["volt_error"]?.GetValue<string>() ?? Loc.T("固件拒绝写入");
            // AMD 交回的是 EC 覆盖，不是六路 MSR 欠压/固件墙；Intel 才按 wall_written 区分墙是否写回。
            // 欠压清零被固件拒收时功耗墙仍已交回：按部分完成提示，不能说成"欠压已归零"。
            var cpuNote = cpu is null
                ? ""
                : !cpuOk
                    ? Loc.T("；但 CPU 调校没复位（") + (cpu["error"]?.GetValue<string>() ?? Loc.T("通道不可用")) + "）"
                    : amdCpu
                        ? Loc.T("；AMD CPU 配置覆盖已交回固件默认")
                        : voltFailed
                            ? wallWritten
                                ? Loc.T("；功耗墙已按固件值写回，六路欠压未能清零：") + voltErr
                                : Loc.T("；六路欠压未能清零：") + voltErr
                            : wallWritten
                                ? Loc.T("；六路欠压已归零，功耗墙已按固件值写回")
                                : Loc.T("；六路欠压已归零（功耗墙没动：没有可信的原厂值，重启后固件会自己写回）");

            Toast((oem?["ok"]?.GetValue<bool>() == true
                    ? Loc.T($"已恢复出厂配置，风扇三档曲线按原厂导入 {n} 档")
                    : Loc.T("已恢复出厂配置（风扇三档曲线未能从原厂读取）")) + cpuNote,
                cpuOk && !voltFailed);

            // 性能页那边可能还挂着"拖了没点应用"的功耗墙/欠压 —— 配置与硬件都回出厂了，
            // 那些待应用值必须一起作废，否则滑块会停在旧位置（2026-11-28 用户报障）。
            (Window.GetWindow(owner) as MainWindow)?.OnModelReset();
        }
        finally
        {
            button.IsEnabled = true;

        }
    }

    // ================================================================ 小工具

    private void Toast(string text, bool ok) => (Window.GetWindow(this) as MainWindow)?.Toast(text, ok);

    /// <summary>数值格式：F0 = 四舍五入到整数，digits&gt;0 时给定位小数。</summary>
    private static string Fmt(double? v, int digits = 0)
        => v is double d ? d.ToString(digits == 0 ? "F0" : "F" + digits, CultureInfo.InvariantCulture) : "--";
}
