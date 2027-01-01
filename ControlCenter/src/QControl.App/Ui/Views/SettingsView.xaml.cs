using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using QControl.App.Http.Contract;
using QControl.App.Ui.Controls;
using QControl.Core.Devices;

namespace QControl.App.Ui.Views;

/// <summary>
/// 设置页：EC 写入 / 启动与窗口 / 界面与按键 / 原厂软件。
///
/// **四张卡**：EC 写入 / 启动与窗口 / 界面与按键 / 原厂软件。
/// 类似的合成一张，别拆成五张单行卡；**中间两列必须行数相同**（各三行），
/// 否则底边差一整行 —— 见 XAML 顶部 2026-11-21 那段。
///
/// **这一页一次 EC 都不写** —— 全是配置项（写 `presets`）与界面偏好；
/// 唯一会碰硬件的是「EC 控制」那颗总闸，而它也只是改 `presets.ec.enabled`，
/// 真正的写入许可由 `Device.writes_allowed` 统一判定（见 DETAILS.md 的「EC 控制总闸」）。
/// 唯一碰系统输入的是「锁定 Win 键」（进程内的键盘钩子，不碰 EC、不要管理员）。
///
/// 别"简化"的几条：
///   · **EC 总闸的默认态不在这里决定**：后端按机型档案下发（已验证=开 / 未适配=关），
///     界面只负责画。两者必须一致，否则会出现"界面开着、后端还在拦"；
///   · 未适配机型要**打开**时先过一道风险确认（关掉不问 —— 关掉永远是更安全的方向）；
///   · 开关写失败必须**回到真值**：每次写完都重新读一遍 `/api/app/settings`，
///     绝不停在用户点出来的样子（所有设置都走这个套路）；
///   · 原厂软件的两颗各管一件事：「启动时自动退出」只写配置、下次启动生效；
///     「立即退出」只管此刻。别合并；
///
/// ⚠️ 两个慢读（`/api/app/settings` 要查计划任务，`/api/vendor/state` 要枚举进程）都走后台，
///    回 UI 只经 Dispatcher；关窗后的回包直接丢弃。
/// </summary>
public partial class SettingsView : UserControl
{
    /// <summary>启动默认页的可选项 —— 六项（不带硬件/关于）。</summary>
    private static (string Key, string Label)[] StartPages =>
    [
        ("dash", Loc.T("总览")),
        ("perf", Loc.T("性能")),
        ("cool", Loc.T("散热")),
        ("light", Loc.T("背光")),
        ("sys", Loc.T("系统")),
        ("set", Loc.T("设置")),
    ];

    // ⚠️ 「背光自动熄灭」那一行 **2026-11-01 搬到背光页**（LightView）：
    //    它改的是键盘背光本身，跟"这一页要开什么界面、弹不弹提示"不是一类东西；
    //    放在背光页「亮度」正下方，用户找熄灯逻辑时不用先在设置里翻。
    //    配置键没动（仍是 `presets.light.auto_off_min` / `auto_off_on_lock`），
    //    老 model.json 不用迁移；搬走顺带把这一行的高度还给了「界面与提示」那张卡。

    private readonly LocalApi _api;

    private readonly SwitchButton _ecSwitch;
    private readonly TextBlock _ecDesc;
    private readonly SwitchButton _autoStartSwitch;

    private readonly Dictionary<string, CardButton> _startModeButtons = new(StringComparer.Ordinal);
    private readonly ComboBox _startPageCombo;
    private readonly ComboBox _osdModeCombo;

    /// <summary>
    /// 「FN 提示条」那一行的说明。原厂不在这台机器上时要换一句话 ——
    /// 否则用户只会看到两个灰掉的选项，不知道为什么。
    /// </summary>
    private readonly TextBlock _osdDesc;

    /// <summary>
    /// 提示条归属五选一（2026-12-12 加「关闭」）。原厂 OSD 是单体进程，**按不了单个键**，
    /// 所以只能在这几个粒度上选；文案要让人一眼看出"另一边的代价"。
    /// </summary>
    private static (string Key, string Label)[] OsdModes =>
    [
        ("vendor_backlight", Loc.T("原厂 + 补背光")),
        ("vendor", Loc.T("只用原厂")),
        ("ours", Loc.T("只用我们")),
        ("both", Loc.T("两边都弹")),
        ("off", Loc.T("关闭")),
    ];

    private readonly SwitchButton _vendorKillSwitch;
    private readonly SwitchButton _vendorBlockSwitch;
    private string _vendorSavedStart = "auto";
    private readonly TextBlock _vendorNow;
    private readonly Button _vendorStop;

    private AppSettingsDto? _settings;
    private bool _busy;
    /// <summary>Vendor 回读的请求序号：只认最后一次，防止旧帧晚到把开关拨回旧值。</summary>
    private int _vendorSeq;
    /// <summary>最近一次 RenderVendor 看到的原厂进程数（按钮可用性重算用，不必再查 COM）。</summary>
    private int _vendorRunCount;
    /// <summary>
    /// 最近一次后台回读取到的原厂存在形态。OSD 那两项能不能选要用它，
    /// 而**不能就地现查**：`LocalApi.VendorInstallState` 每次都是"计划任务 COM 查询 + 两条注册表读"，
    /// 设置页每 5 秒在 UI 线程上跑一次就是白卡（2026-12-10 审查）。
    /// 默认按"装了"处理 —— 与 <c>LocalApi</c> 没后端时同一条保守口径：宁可多摆两项可选。
    /// </summary>
    private QControl.Core.Devices.VendorPresence _vendorPresence
        = QControl.Core.Devices.VendorPresence.Installed;
    private bool _syncing;
    private int _tick;

    internal SettingsView(LocalApi api)
    {
        _api = api;
        InitializeConsole(new ConsoleLayout(this));

        // ---------------- EC 写入 ----------------
        _ecSwitch = new SwitchButton { Style = (Style)FindResource("SwitchButton") };
        _ecSwitch.Click += Ec_Click;
        var ecRow = UiKit.MakeSetRow(this, Icons.Ec, Loc.T("允许向 EC 写入"),
            Loc.T("风扇、性能模式、键盘背光、显卡模式都靠 EC 命令下发；关掉后只读不写"), _ecSwitch);
        _ecDesc = ecRow.Desc;
        EcRows.Children.Add(ecRow.Root);
        EcBlockUi.ShadeCard(ecRow.Root,_ecSwitch);

        // ---------------- 独立灯珠（Logo / 尾灯）**没有设置项** ----------------
        // 2026-11-18 用户要求撤掉，"自动 / 强制开 / 关"三态已删除：
        // 有灯且识别到了就该生效，识别不到就不该出现 —— 不该让用户来纠正软件的判断。
        // 判定只看 Device.ExtraLightsByProfile（名字命中档案才给），背光页自己摆控件。

        // ---------------- 启动与窗口（三行） ----------------
        var segWindow = UiKit.SegButton(this, Loc.T("显示窗口"));
        var segTray = UiKit.SegButton(this, Loc.T("静默进托盘"));
        _startModeButtons["window"] = segWindow;
        _startModeButtons["tray"] = segTray;
        segWindow.Click += (_, _) => SaveAsync(new JsonObject { ["start_mode"] = "window" },
            Loc.T("已设置：启动时直接开窗口（下次生效）"));
        segTray.Click += (_, _) => SaveAsync(new JsonObject { ["start_mode"] = "tray" },
            Loc.T("已设置：静默进托盘（下次生效）"));
        StartRows.Children.Add(UiKit.MakeSetRow(this, Icons.Tray, Loc.T("启动方式"),
            Loc.T("双击程序启动时：直接开窗口或静默进托盘"),
            ConsoleLayout.Inline(segWindow,segTray)).Root);
        {
            segWindow.MinWidth = 72;
            segTray.MinWidth = 85;
            segTray.Margin = new Thickness(7,0,0,0);
            segWindow.Height = segTray.Height = 33;
            segWindow.FontSize = segTray.FontSize = 13;
        }

        _autoStartSwitch = new SwitchButton { Style = (Style)FindResource("SwitchButton") };
        _autoStartSwitch.Click += AutoStart_Click;
        StartRows.Children.Add(UiKit.MakeSetRow(this, Icons.Power, Loc.T("随 Windows 自动启动"),
            Loc.T("登录后静默进托盘（不弹窗），托盘左键打开控制中心"), _autoStartSwitch).Root);

        // 启动默认页**回到这张卡**（2026-11-21）：它管的是"启动后落在哪一页"，与上面两行同一类。
        // （2026-10-28 曾搬到「界面与按键」补行；现在那张卡有「锁定 Win 键」撑起来了，
        //   留着它那卡就四行、这卡三行 —— 两列底边差一整行，正是用户说的"不整齐"。）
        _startPageCombo = new ComboBox { Style = (Style)FindResource("Select") };
        _startPageCombo.MinWidth=82;
        foreach (var (key, label) in StartPages)
            _startPageCombo.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        _startPageCombo.SelectionChanged += StartPage_Changed;
        StartRows.Children.Add(UiKit.MakeSetRow(this, Icons.Home, Loc.T("启动默认页"),
            Loc.T("打开界面时先落在哪一页（下次生效）"), _startPageCombo).Root);

        // 界面语言：下拉放卡头（见 XAML），选项随当前语言显示。自动 = 跟随系统：
        // 中文 / 繁中系统用中文，其余语言用英文；手动选 zh / en 覆盖。
        foreach (var (key, label) in new (string Key, string Label)[]
                 {
                     ("auto", Loc.T("自动（跟随系统）")),
                     ("zh", Loc.T("简体中文")),
                     ("en", "English"),
                 })
            LanguageCombo.Items.Add(new ComboBoxItem { Content = label, Tag = key });

        UiRows.Children.Add(UiKit.MakeSetRow(this,Icons.Sun,Loc.T("外观"),Loc.T("切换后立即生效"),AppearancePicker()).Root);
        UiRows.Children.Add(UiKit.MakeSetRow(this,Icons.Gear,Loc.T("界面风格"),Loc.T("切换后立即生效"),ConsoleLayout.Inline(StylePicker(),
            new TextBlock { Text = Loc.T("主题色"), Margin = new Thickness(16,0,0,0), VerticalAlignment = VerticalAlignment.Center },
            AccentPicker())).Root);
        UiRows.Children.Add(UiKit.MakeSetRow(this,Icons.Sun,Loc.T("自定义主题色"),
            Loc.T("取色器或输入 HEX，即时生效"),CustomAccentControl()).Root);

        // 背景图片：导入的照片铺在界面底下（卡片之下），恢复默认随时回退。
        var wallpaperPick = new Button { Content = Loc.T("选择图片"), Style = (Style)FindResource("MiniButton") };
        wallpaperPick.Click += WallpaperPick_Click;
        var wallpaperReset = new Button { Content = Loc.T("恢复默认"), Style = (Style)FindResource("MiniButton") };
        wallpaperReset.Click += WallpaperClear_Click;
        UiRows.Children.Add(UiKit.MakeSetRow(this, Icons.Image, Loc.T("背景图片"),
            Loc.T("选一张照片铺在界面底下，随主题压一层底色保证读数可读"),
            ConsoleLayout.Inline(wallpaperPick, wallpaperReset)).Root);

        // FN 提示条五选一（2026-12-12 加「关闭」）：原厂控制中心也会弹它自己那套，
        // 用户要求能选"谁显示"。默认「原厂为主，只补背光」—— 原厂没有背光那张图。
        _osdModeCombo = new ComboBox { Style = (Style)FindResource("Select") };
        foreach (var (key, label) in OsdModes)
            _osdModeCombo.Items.Add(new ComboBoxItem { Content = label, Tag = key });
        _osdModeCombo.SelectionChanged += OsdMode_Changed;
        var osdRow = UiKit.MakeSetRow(this, Icons.Bell, Loc.T("FN 提示条"),
            Loc.T("FN 键的提示归谁画"), _osdModeCombo);
        _osdDesc = osdRow.Desc;

        {
            _osdModeCombo.MinWidth = 119;
            UiRows.Children.Add(osdRow.Root);
        }

        // ---------------- 原厂软件（三行） ----------------
        //
        // 顺序就是处置力度：先"让它以后别再自己起来"（动系统状态、可逆），
        // 再"每次启动顺手收掉"（动进程，配置级），最后"现在这一下"（一次性）。
        _vendorBlockSwitch = new SwitchButton { Style = (Style)FindResource("SwitchButton") };
        _vendorBlockSwitch.Click += VendorBlock_Click;
        VendorRows.Children.Add(UiKit.MakeSetRow(this, Icons.Auto, Loc.T("抑制原厂开机自启"),
            Loc.T("禁用它的登录计划任务与 Hotkey OSD 服务（不删除、不卸载，关掉这颗开关就恢复）"),
            _vendorBlockSwitch).Root);

        _vendorKillSwitch = new SwitchButton { Style = (Style)FindResource("SwitchButton") };
        _vendorKillSwitch.Click += VendorKill_Click;
        VendorRows.Children.Add(UiKit.MakeSetRow(this, Icons.Power, Loc.T("启动时自动退出原厂软件"),
            Loc.T("启动后停掉原厂的控制中心与守护进程（提示条靠原厂时，OSD 服务单独保留）"),
            _vendorKillSwitch).Root);

        // 「立即退出」只在真有进程时才可用 —— 没进程可退时按下去只会弹"它本来就没在跑"，
        // 那种按钮等于骗人（用户定的规矩：不可用的东西不摆出来）。
        _vendorStop = new Button
        {
            Content = Loc.T("立即退出"),
            Style = (Style)FindResource("MiniButton"),
            ToolTip = Loc.T("停服务 + 结束进程（只影响现在，下次开机会回来）"),
        };
        _vendorStop.Click += VendorStop_Click;
        {
            _vendorStop.Content = Loc.T("立即退出原厂");
            _vendorStop.Height = 33;
        }
        var vendorRow = UiKit.MakeSetRow(this, null, Loc.T("当前状态"), Loc.T("读取中…"), _vendorStop);
        _vendorNow = vendorRow.Desc;
        VendorRows.Children.Add(vendorRow.Root);

        {
            foreach (var group in new[] { StartRows,UiRows,VendorRows,EcRows })
                foreach (var row in group.Children.OfType<Border>())
                {
                    row.Margin = new Thickness(0);
                    row.MinHeight = group == EcRows ? 47 : 51;
                    row.Padding = new Thickness(0,4,0,4);
                }
            vendorRow.Root.MinHeight = 58;
            _vendorNow.TextWrapping = TextWrapping.Wrap;
        }

        Loaded += (_, _) =>
        {
            LoadSettings();
            LoadVendor();
            SyncThemeViews();
        };
    }

    public void Update(StatusDto? status)
    {
        RenderAccess(status);
        if (++_tick % 5 == 0) LoadVendor();
    }

    /// <summary>
    /// 重新加载这一页（重复点击侧栏「设置」时由 MainWindow 调）：配置项 + 原厂软件现状
    /// + 数据源档位。原厂进程 / 计划任务 / 服务启动类型都是**外部可改**的，
    /// 那边装完 / 卸完不用切页再切回来。
    /// 回写期间（<see cref="_busy"/>）不拦 —— 读回来的就是真值，正好把开关拨回去。
    /// </summary>
    public void Refresh()
    {
        // ⚠️ 主题这一组是**纯本地状态**（<see cref="UiTheme.Mode"/>，侧栏那颗按钮就能改），
        //    必须同步刷完：底下三项都是后台读（`Offload`），等它们回来要几百毫秒，
        //    期间用户看到的就是"点了刷新但开关没动"（2026-10-24 用户报的正是这个）。
        SyncThemeViews();
        LoadSettings();
        LoadVendor();
    }

    // ================================================================ 读取

    /// <summary>
    /// 「退出原厂软件」按钮的可用性只由「有没有进程 + 现在忙不忙」决定。
    /// 抽出来是为了在 `_busy` 变化的那一拍立刻重算：RenderVendor 用的是**渲染那一刻**
    /// 的 `_busy`，POST 期间的 5 秒轮询会把按钮灰掉，写完不重算就要等下一拍。
    /// </summary>
    private void SyncVendorStop() => _vendorStop.IsEnabled = _vendorRunCount > 0 && !_busy;

    private void LoadSettings() => Offload(() => _api.Settings(), RenderSettings);

    private void LoadVendor()
    {
        // 每 5 秒的轮询与「写完之后立刻读」可能同时在飞；谁先回谁渲染会让
        // POST 之前抓到的旧帧盖掉刚保存成功的开关。只认最后一次请求的结果。
        var seq = Interlocked.Increment(ref _vendorSeq);
        // 存在形态（装了 / 没装 / 卸载残留）一并取：`/api/vendor/state` 只报"入口在不在"，
        // 判"入口指向的程序还在不在"要读动作与 ImagePath —— 放在后台线程算，别让 COM 卡 UI。
        Offload(() => (_api.Vendor(), _api.VendorInstallState), v =>
        {
            if (seq == Volatile.Read(ref _vendorSeq)) RenderVendor(v.Item1, v.Item2);
        });
    }

    /// <summary>
    /// 后台读一次、回 UI 线程渲染。
    /// ⚠️ 三种情况都要吞掉：窗口已关（Dispatcher 停了 ⇒ BeginInvoke 抛）、后台抛异常、
    ///    页面已卸载。否则每次关窗都会在日志里留一条"看起来像 bug"的异常。
    /// </summary>
    private void Offload<T>(Func<T> work, Action<T> render)
    {
        Task.Run(work).ContinueWith(t =>
        {
            if (t.Status != TaskStatus.RanToCompletion) return;
            try { Dispatcher.BeginInvoke(new Action(() => render(t.Result))); }
            catch { /* 窗口已关，结果没地方放 */ }
        }, TaskScheduler.Default);
    }

    private void RenderSettings(AppSettingsDto? s)
    {
        // ⚠️ 主题那一组**先刷**，而且不受下面那个 null 分支影响：它的真源是进程内的
        //    UiTheme.Mode（顶栏那颗按钮 / 系统跟随都能改它），不是后端。
        //    早先这行在方法末尾，读不到 /api/app/settings 时直接 return ⇒
        //    「外观」那排按钮停在旧状态，只有切页（Loaded 重新触发）才归位。
        SyncThemeViews();
        SyncLanguageCombo(s?.Language);

        if (s is null)
        {
            EcTag.Text = Loc.T("EC 读不到");
            if (_accessRows != null) ConsoleLayout.SetStatus(EcTagBox,EcTag,false);
            _ecDesc.Text = Loc.T("读不到设置（后端没初始化，或 /api/app/settings 失败）");
            _ecSwitch.IsEnabled = false;
            return;
        }

        _settings = s;

        // EC 控制 -------------------------------------------------------
        var capable = s.EcCapable == true;
        var on = s.EcWrites == true;
        var verified = s.DeviceVerified == true;
        // 「这台机器本身可信」（档案验过且型号名命中 calibrated_for，或档案来自本机采集）。
        // 不可信 ⇒ EC 一个字节都不发：开关直接置灰，文案指向一键采集（2026-12-08）。
        var trusted = s.DeviceTrusted == true;
        var who = string.IsNullOrWhiteSpace(s.DeviceName) ? Loc.T("未知机型") : Loc.T(s.DeviceName!);

        _syncing = true;
        _ecSwitch.IsOn = on && trusted;
        _ecSwitch.IsEnabled = capable && trusted;
        _autoStartSwitch.IsOn = s.Autostart == true;
        SyncOsdModeCombo(s.OsdMode);
        _vendorKillSwitch.IsOn = s.VendorKillOnStart == true;
        foreach (var (key, button) in _startModeButtons)
            button.IsOn = key == (s.StartMode ?? "window");
        SyncStartPageCombo();
        _syncing = false;

        // 卡名就叫「EC 写入」，标签单写"已开启"会指代不清 —— 带上 EC。
        EcTag.Text = !capable ? Loc.T("EC 不可用")
                   : !trusted ? Loc.T("未适配")
                   : on ? Loc.T("EC 已开启") : Loc.T("EC 已关闭");
        if (_accessRows != null) ConsoleLayout.SetStatus(EcTagBox,EcTag,capable && trusted && on);
        _ecDesc.Text = !capable
            ? Loc.T($"{who} · 本机没有可用的 EC 命令表（没连上广达 RW_GMWMI 接口），控制中心不碰 EC")
            : !trusted
                ? Loc.T($"{who} · 尚未完成适配：EC 读写已停用。")
                  + Loc.T("请在「关于 › 机型适配」中执行「完整采集」，完成后重启本程序启用")
                : verified
                    ? on
                        ? Loc.T($"{who} · 已验证机型。风扇/性能模式/键盘背光/显卡模式都靠 EC 命令下发")
                        : Loc.T($"{who} · 你已关闭 EC 写入：只显示状态，不再下发任何命令（读数照常）")
                    : on
                        ? Loc.T($"{who} · 已有本机档案（采集产物）。风扇/背光/性能档按它的能力下发")
                        : Loc.T($"{who} · 已有本机档案（采集产物）；打开后按它的能力下发");
    }

    /// <param name="presence">
    /// 装 / 没装 / **卸载残留**（入口还在、程序文件没了）。`VendorStateDto` 只报入口本身，
    /// 看不出"入口指向的东西还在不在" —— 残留的机器上那几行会一直显示"已禁用 / 按需"，
    /// 用户会以为原厂还在，只是被关掉了。
    /// </param>
    private void RenderVendor(VendorStateDto? s, VendorPresence presence)
    {
        // ⚠️ 缓存这份"存在形态"：`SyncOsdModeCombo` 也要它，而那里是 UI 线程上的渲染路径 ——
        //    自己现查就是每 5 秒在 UI 线程上做一次计划任务 COM 查询 + 两条注册表读
        //    （2026-12-10 审查）。这份值本来就是 <see cref="RefreshVendor"/> 在后台线程取回来的。
        _vendorPresence = presence;
        if (s is null)
        {
            _vendorNow.Text = Loc.T("读取失败：后端可能还没就绪");
            VendorTag.Text = Loc.T("未知");
            _vendorStop.IsEnabled = false;
            return;
        }

        var run = s.Running ?? [];
        // 状态串用中文短名而不是进程名（ControlCenterDaemon.exe 那一长串在半幅宽里会折三行，
        // 而且用户要的是"谁在跑"，不是 exe 文件名）：按来源归成两类
        var kinds = new List<string>();
        foreach (var name in run)
        {
            var kind = name?.ToLowerInvariant().StartsWith("controlcenter") == true
                       || string.Equals(name, "CdsOSrv.exe", StringComparison.OrdinalIgnoreCase)
                ? Loc.T("控制中心")
                : "Hotkey OSD";
            if (!kinds.Contains(kind)) kinds.Add(kind);
        }

        var bits = new List<string> { kinds.Count > 0 ? Loc.T("运行中：") + string.Join(" + ", kinds) : Loc.T("未运行") };
        if (s.Task?.Exists == true) bits.Add(Loc.T("登录自启：") + (s.Task.Enabled == true ? Loc.T("开") : Loc.T("已禁用")));
        if (s.Service is { Exists:true } osd)
            bits.Add(Loc.T("原厂 OSD 服务：") + ServiceLabel(osd.StartLabel) + (osd.Running switch
                { true => " · " + Loc.T("运行中"), false => " · " + Loc.T("未运行"), _ => "" }));
        else if (s.Service?.Exists == false) bits.Add(Loc.T("原厂 OSD 服务：未安装"));
        // 残留优先说：入口还在但程序文件没了，上面那两行"已禁用 / 按需"会让人以为
        // 原厂只是被关掉了（设置页是全程序唯一能看到原厂现状的地方）。
        if (presence == VendorPresence.Stale)
            bits.Add(Loc.T("原厂程序文件已不在（这两条入口是卸载残留）"));
        else if (s.Task?.Exists != true && s.Service?.Exists != true)
            bits.Add(Loc.T("没找到原厂的自启动入口（可能没安装）"));

        _vendorNow.Text = string.Join(" · ", bits);
        // 开关显示的是「原厂自启现在是不是被抑制着」：配置说抑制、或系统实际
        // 处于抑制态（任务被禁用 / 服务手动）都算开着。旧版本恢复失败会把配置
        // 写成 false 而系统还锁着 —— 只看配置会把开关拨回"关"，用户再点一次
        // 只会重新抑制，没法恢复。以实际状态兜底，点一下发 false 就能真正恢复。
        var blockOn = s.BlockAutostart == true || s.Blocked == true;
        VendorTag.Text = run.Count > 0 ? Loc.T("运行中") : blockOn ? Loc.T("已抑制") : Loc.T("未运行");
        _vendorRunCount = run.Count;
        SyncVendorStop();

        // 恢复时要说"会恢复成什么"，那个值是我们第一次抑制时记下的原值，不是猜的。
        _vendorSavedStart = s.SavedServiceStart ?? "auto";
        _syncing = true;
        _vendorKillSwitch.IsOn = s.KillOnStart == true;
        _vendorBlockSwitch.IsOn = blockOn;
        _syncing = false;
    }

    private static string ServiceLabel(string? label) => label switch
    {
        "auto" => Loc.T("自动"),
        "demand" => Loc.T("手动"),
        "disabled" => Loc.T("已禁用"),
        "boot" => Loc.T("引导"),
        "system" => Loc.T("系统"),
        null => "--",
        _ => label,
    };

    private void SyncStartPageCombo()
    {
        var saved = _api.SavedStartPage ?? "dash";
        foreach (var item in _startPageCombo.Items.OfType<ComboBoxItem>())
        {
            if ((string?)item.Tag != saved) continue;
            if (!ReferenceEquals(_startPageCombo.SelectedItem, item)) _startPageCombo.SelectedItem = item;
            return;
        }
    }

    /// <summary>把语言下拉贴到配置值（auto / zh / en）；读不到时按 auto 画。</summary>
    private void SyncLanguageCombo(string? saved)
    {
        var want = Loc.NormalizeSetting(saved);
        _syncing = true;
        try
        {
            foreach (var item in LanguageCombo.Items.OfType<ComboBoxItem>())
            {
                if ((string?)item.Tag != want) continue;
                if (!ReferenceEquals(LanguageCombo.SelectedItem, item)) LanguageCombo.SelectedItem = item;
                break;
            }
        }
        finally { _syncing = false; }
    }

    private async void Language_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _busy) return;
        if (LanguageCombo.SelectedItem is not ComboBoxItem item) return;
        if ((string?)item.Tag is not { Length: > 0 } key) return;
        if (Loc.NormalizeSetting(_settings?.Language) == key) return;

        _busy = true;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/settings",
                new JsonObject { ["language"] = key }));
            if (!result.Ok)
            {
                Toast(result.Why(Loc.T("保存失败")), false);
                SyncLanguageCombo(_settings?.Language);
                return;
            }
            // 后端已切好进程内语言；这里重建窗口（保留在设置页），所有页面/托盘/OSD 文案一起换。
            _ = Dispatcher.BeginInvoke(new Action(() => UiEntry.Reload("set")));
        }
        finally { _busy = false; }
    }

    /// <summary>
    /// 主题变了（由 <see cref="MainWindow"/> 统一转发，页面自己不订 <see cref="UiTheme.Changed"/>）。
    ///
    /// 这一页有两处显示直接说"现在是哪一档"：卡片头上的标签（日间 / 夜间 / 跟随系统）
    /// 和「外观」那排按钮。它们都是 code-behind 写的文字与选中态，不走
    /// DynamicResource —— 顶栏那颗夜间/日间按钮一按，标签就会停在旧的那一档
    /// （日间模式里写着「夜间」，是这轮报上来的那个"夜里剩下的东西"）。
    /// </summary>
    public void ApplyTheme() => SyncThemeViews();

    /// <summary>外观状态：标签与「外观」按钮同口径（日间 / 夜间 / 跟随系统），跟着 <see cref="UiTheme"/>。</summary>
    private void SyncThemeViews()    {
        _syncing = true;
        foreach (var (button,rounded) in _styles)
        {
            var selected = rounded == UiTheme.Rounded;
            button.SetResourceReference(ForegroundProperty,selected ? "AccBrush" : "TxtBrush");
            button.SetResourceReference(BackgroundProperty,selected ? "AccSoftBrush" : "Panel2Brush");
        }
        foreach (var (button,mode) in _appearances)
        {
            var selected = mode == UiTheme.Mode;
            button.SetResourceReference(ForegroundProperty,selected ? "AccBrush" : "TxtBrush");
            button.SetResourceReference(BackgroundProperty,selected ? "AccSoftBrush" : "Panel2Brush");
        }
        _syncing = false;
        SyncAccentViews();
        ThemeTag.Text = UiTheme.Mode == ThemeMode.Auto
            ? Loc.T("跟随系统")
            : UiTheme.Palette == UiPalette.Light ? Loc.T("日间") : Loc.T("夜间");
    }


    // ================================================================ 写入

    /// <summary>
    /// 写一个设置键。**无论成败都重新读一遍**：失败时界面必须回到真值，
    /// 不能停在用户点出来的样子。
    /// </summary>
    private async void SaveAsync(JsonObject body, string okMessage, bool reloadVendor = false)
    {
        _busy = true;
        SyncVendorStop();
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/settings", body));
            var note = result.Raw?["note"] is JsonValue nv && nv.TryGetValue<string>(out var ns) ? ns : null;
            Toast(result.Ok ? (note ?? okMessage) : result.Why(Loc.T("保存失败")), result.Ok);
        }
        finally
        {
            _busy = false;
            LoadSettings();
            if (reloadVendor) LoadVendor();
            else SyncVendorStop();     // 不额外查 COM，也要把按钮按写后的 _busy 拨回来
        }
    }

    private void Ec_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _syncing) return;

        var want = !_ecSwitch.IsOn;
        // 未适配机型：打开前必须问一句。关掉不问（关掉永远是更安全的方向）。
        if (want && _settings?.DeviceVerified != true) ConfirmUnverifiedEc(want);
        else SaveEc(want);
    }

    private async void ConfirmUnverifiedEc(bool want)
    {
        var name = _settings?.DeviceName is { Length: > 0 } dn ? Loc.T(dn) : Loc.T("这台机器");
        var go = await UiDialog.ConfirmAsync(this, Loc.T("确认打开 EC 写入"),
            Loc.T($"{name} 没有在本机标定过：命令表、温度/转速偏移与背光分区都按 NL5 逆向出来的表预置（同一广达固件家族）。\n\n")
            + Loc.T("打开后风扇、性能模式、键盘背光、显卡模式都按这套语义写进 EC —— ")
            + Loc.T("写错可能导致风扇停转、亮错分区、屏幕参数异常。读数越界（≤0 或 >115 ℃、>8000 rpm）时按缺失处理。\n\n")
            + Loc.T("建议逐项试一遍；不对就关掉开关，并在「关于 › 机型适配」交一份采集包。\n\n")
            + Loc.T("确认要打开 EC 写入吗？（随时可以在这一页关掉）"),
            Loc.T("打开写入"), Loc.T("取消"), danger: true);
        if (go) SaveEc(want);
        else RenderSettings(_settings);      // 取消：把开关拨回真值（它本来就没被点过，这里只是稳一下）
    }

    private void SaveEc(bool want) => SaveAsync(new JsonObject { ["ec_enabled"] = want },
        want ? Loc.T("已开启 EC 写入") : Loc.T("已关闭 EC 写入：之后不再下发任何命令（风扇会停在最后写入的转速上）"));

    // ---------------- 背景图片 ----------------
    // 导入 / 恢复默认都走 /api/app/settings（后端拷文件 + 记文件名）。成功后当场让当前
    // 窗口换底图 —— 本页与 MainWindow 同一个 UI 会话，ApplyWallpaper 立即可见，不用重开窗口。

    private async void WallpaperPick_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = Loc.T("选择背景图片"),
            Filter = Loc.T("图片文件|*.jpg;*.jpeg;*.png;*.bmp;*.webp"),
        };
        if (dlg.ShowDialog(Window.GetWindow(this)) != true) return;

        _busy = true;
        SyncVendorStop();
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/settings",
                new JsonObject { ["wallpaper"] = dlg.FileName }));
            Toast(result.Ok ? Loc.T("背景图片已设置") : result.Why(Loc.T("背景图片设置失败")), result.Ok);
            if (result.Ok) (Window.GetWindow(this) as MainWindow)?.ApplyWallpaper();
        }
        finally
        {
            _busy = false;
            SyncVendorStop();
        }
    }

    private async void WallpaperClear_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        SyncVendorStop();
        try
        {
            var result = await Task.Run(() => _api.Post("/api/app/settings",
                new JsonObject { ["wallpaper_clear"] = true }));
            Toast(result.Ok ? Loc.T("已恢复默认背景") : result.Why(Loc.T("恢复默认失败")), result.Ok);
            if (result.Ok) (Window.GetWindow(this) as MainWindow)?.ApplyWallpaper();
        }
        finally
        {
            _busy = false;
            SyncVendorStop();
        }
    }

    private void AutoStart_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _syncing) return;
        var want = !_autoStartSwitch.IsOn;
        SaveAsync(new JsonObject { ["autostart"] = want },
            want ? Loc.T("已开启：登录后静默进托盘（下次生效）") : Loc.T("已关闭：登录后不再自动启动（下次生效）"));
    }

    private void StartPage_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_syncing || _busy) return;
        if (_startPageCombo.SelectedItem is not ComboBoxItem item) return;
        var key = (string?)item.Tag;
        if (key is null) return;

        // 走 /api/model/preset（单个配置项）：WPF 侧的启动页只由本程序读，
        // 不必为此给 /api/app/settings 加一个新键（那会动一次契约）。
        var body = new JsonObject
        {
            ["path"] = new JsonArray("ui", "start_page"),
            ["value"] = key,
        };
        _ = SaveStartPageAsync(body, (string)item.Content);
    }

    private async Task SaveStartPageAsync(JsonObject body, string label)
    {
        var result = await Task.Run(() => _api.Post("/api/model/preset", body));
        Toast(result.Ok ? Loc.T($"启动默认页：{label}（下次生效）") : result.Why(Loc.T("保存失败")), result.Ok);
    }


    private void OsdMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_busy || _syncing) return;
        if (_osdModeCombo.SelectedItem is not ComboBoxItem item) return;
        if ((string?)item.Tag is not { Length: > 0 } key) return;

        var tip = key switch
        {
            "vendor" => Loc.T("已切换：全用原厂（背光无提示）"),
            "vendor_backlight" => Loc.T("已切换：原厂 + 补背光"),
            "ours" => Loc.T("已切换：只用我们（原厂 OSD 已停）"),
            "off" => Loc.T("已切换：关闭提示条（两边都不弹）"),
            _ => Loc.T("已切换：两边都弹"),
        };
        SaveAsync(new JsonObject { ["osd_mode"] = key }, tip);
    }

    /// <summary>
    /// 把下拉框贴到配置里的模式上（值没变就不动，避免每拍刷新触发一次 SelectionChanged）。
    ///
    /// ⚠️ 原厂不在这台机器上时，「原厂 + 补背光」「只用原厂」这两项**置灰**（2026-12-09）：
    ///    它们的语义是"交给原厂画"，而原厂的提示条是 `hkosdservice` 拉起的 `HkeyOSDSvis.exe`，
    ///    卸载后根本不存在 —— 后端会把模式降级成 `ours` 并写回配置（见 `OsdVendorFallback`）。
    ///    不置灰的话，用户点一下、后端改回去、下拉框自己跳回来，看起来就是"选了没反应"。
    ///    置灰而不是藏起来：藏了用户会以为功能被砍，置灰还能在悬停时看到原因。
    /// </summary>
    private void SyncOsdModeCombo(string? saved)
    {
        var vendorPresent = _vendorPresence == QControl.Core.Devices.VendorPresence.Installed;

        var want = string.IsNullOrEmpty(saved) ? "vendor_backlight" : saved;
        // 旧配置里可能还留着 vendor / vendor_backlight（后端写回之前的那一拍）：
        // 这一拍先贴到 ours，别把一个灰掉的项显示成"当前选择"。
        if (!vendorPresent && want is "vendor" or "vendor_backlight") want = "ours";

        foreach (var item in _osdModeCombo.Items.OfType<ComboBoxItem>())
        {
            var key = (string?)item.Tag;
            var vendorOnly = key is "vendor" or "vendor_backlight";
            var enabled = vendorPresent || !vendorOnly;

            if (item.IsEnabled != enabled)
            {
                item.IsEnabled = enabled;
                if (!enabled)
                {
                    item.SetResourceReference(Control.ForegroundProperty,"DimBrush");
                    item.ToolTip = Loc.T("原厂控制中心不在这台机器上，它的提示条起不来");
                    // 禁用的控件默认不弹 ToolTip —— 不设这个，原因就等于没写。
                    ToolTipService.SetShowOnDisabled(item, true);
                }
                else
                {
                    // 用户后来又把原厂装回来了：清掉本地值，交还给主题和选中态 Trigger。
                    item.ClearValue(Control.ForegroundProperty);
                    item.ClearValue(FrameworkElement.ToolTipProperty);
                }
            }

            if (key != want) continue;
            if (!ReferenceEquals(_osdModeCombo.SelectedItem, item)) _osdModeCombo.SelectedItem = item;
        }

        // 一句说完，**不许折行**：这一行的说明原来是一行，折成两行会把整张卡的行高顶起来
        // （用户按行高对齐排的版）。原因写在灰项的 ToolTip 里，那里不占高度。
        _osdDesc.Text = vendorPresent ? Loc.T("FN 键的提示归谁画") : Loc.T("原厂不在，前两项不可选");
    }

    /// <summary>
    /// 抑制 / 恢复原厂开机自启 —— 原厂卡里**唯一会真动系统状态**的开关
    /// （计划任务 Enabled + 服务启动类型，两处都可逆）。
    ///
    /// ⚠️ 不要在这里自己改 `IsOn`：成败以后端实际结果为准（后端写成功才落盘
    ///    `block_autostart`），`reloadVendor` 会读回真值把开关拨正。自己先拨过去，
    ///    失败时界面就在撒谎（用户定的规矩：绝不显示错的状态）。
    /// </summary>
    private void VendorBlock_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _syncing) return;
        var want = !_vendorBlockSwitch.IsOn;

        SaveAsync(new JsonObject { ["vendor_block_autostart"] = want },
            want
                ? Loc.T("已抑制：登录自启与 OSD 服务自启已关闭（当前进程不受影响，下次生效）")
                : _vendorSavedStart == "disabled"
                    ? Loc.T("已恢复：它本来就是禁用的，没有可恢复的自启（开关已按实际状态复位）")
                    : Loc.T("已恢复：原厂自启回到「") + ServiceLabel(_vendorSavedStart) + "」，"
                      + Loc.T("OSD 服务已拉起（原厂控制中心本身下次登录时回来）"),
            reloadVendor: true);
    }

    private void VendorKill_Click(object sender, RoutedEventArgs e)
    {
        if (_busy || _syncing) return;
        var want = !_vendorKillSwitch.IsOn;
        // 只写配置、此刻不动任何进程 —— 开关名说的是"启动时"。要立刻退请点右边那颗。
        SaveAsync(new JsonObject { ["vendor_kill_on_start"] = want },
            want ? Loc.T("已开启：启动控制中心时自动退出原厂软件（下次生效）")
                 : Loc.T("已关闭：启动时不再动原厂软件"),
            reloadVendor: true);
    }

    private async void VendorStop_Click(object sender, RoutedEventArgs e)
    {
        if (_busy) return;
        _busy = true;
        _vendorStop.IsEnabled = false;
        try
        {
            var result = await Task.Run(() => _api.Post("/api/vendor/stop", new JsonObject()));

            var parts = new List<string>();
            if (result.Raw?["services"] is JsonArray services && services.Count > 0)
                parts.Add(Loc.T("停服务 ") + string.Join("、", services.Select(x => x?.ToString())));
            if (result.Raw?["killed"] is JsonArray killed && killed.Count > 0)
                parts.Add(Loc.T("结束进程 ") + string.Join("、", killed.Select(x => x?.ToString())));

            var errors = result.Raw?["errors"] is JsonArray errs && errs.Count > 0
                ? string.Join("；", errs.Select(x => x?.ToString()))
                : null;

            // 后端会把 `hkosdservice` 按当前提示条模式重新拉起（见 AppState.StopVendor）：
            // 于是"停服务"那一项马上又被恢复，文案必须如实说，否则用户以为被停掉了。
            var kept = result.Raw?["osd_service_kept"]?.GetValue<bool>() == true;

            Toast(result.Ok
                    ? Loc.T("已退出原厂软件") + (parts.Count > 0 ? "（" + string.Join(" · ", parts) + "）" : "")
                      + (kept ? Loc.T("；提示条用的 OSD 服务已按设置恢复") : "")
                    : errors ?? result.Why(Loc.T("退出失败")),
                result.Ok);
        }
        finally
        {
            _busy = false;
            LoadVendor();
        }
    }

    // ================================================================ 小工具

    private void Toast(string text, bool ok) => (Window.GetWindow(this) as MainWindow)?.Toast(text, ok);
}
