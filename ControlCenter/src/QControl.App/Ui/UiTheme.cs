using System.Windows;
using System.Windows.Media;

namespace QControl.App.Ui;

/// <summary>
/// 主题解析：**auto 不落盘**（存的是"跟随系统"这个意图），生效色在这里现算。
/// 真源是 model.json 的 <c>presets.ui.theme</c>，WPF 没有刷新闪白这回事，
/// 只读它一份就够。
///
/// ⚠️ token 解析与"跟随系统"的判定在 <see cref="ThemeIntent"/> 里（那边不含 WPF 类型，
///    托盘菜单要用）。这里只管把意图翻成 <see cref="UiPalette"/> 并重灌共享字典。
/// ⚠️ 系统切换时没有事件回调（不想为这点小事挂 SystemEvents 那条 STA 线程），
///    改成主窗口每秒 tick 里按需读一次注册表（只有 auto 才读，读一次 ~微秒）。
/// </summary>
internal static class UiTheme
{
    public static ThemeMode Mode { get; private set; } = ThemeMode.Dark;

    /// <summary>当前**生效**的配色（auto 已解析成暗/亮）。</summary>
    public static UiPalette Palette { get; private set; } = UiPalette.Dark;

    /// <summary>生效配色变了（切模式或系统主题变了）。</summary>
    public static event Action? Changed;

    /// <summary>
    /// 进程级**共享**调色板字典：窗口和**每个页面**都把它合并进自己的 Resources。
    ///
    /// 为什么不能只灌窗口：页面里的控件多半是 cs 现 <c>new TextBlock</c> 建的，
    /// 这时候元素还没挂进窗口的逻辑树（ContentControl.Content 那一下的时机问题），
    /// <c>FindResource("TxtBrush")</c> 会一路查到空 —— 抛
    /// ResourceReferenceKeyNotFoundException，紧跟着再把占位对象（NamedObject）
    /// 强转成 Brush 又抛一次 InvalidCastException。挂在页面**自己**的字典上就不依赖
    /// 树了：构造完立刻能查。
    ///
    /// 换主题 = 在 <see cref="Resolve"/> 里重灌这一份字典（键被覆盖，绑了
    /// DynamicResource 的控件自己跟着变），不需要谁去挨个通知页面。
    ///
    /// ⚠️ 它有**线程亲和**：字典会把自己登记进合并过它的每个 Window / 元素的 owner
    /// 列表里，注销时机只看对象本身，不看 UI 线程死活。所以这个字段是**按 UI 会话**
    /// 活的，不是进程级单例 —— 新会话必须调 <see cref="ResetPalette"/> 换一份新的，
    /// 见那里的注释。
    /// </summary>
    public static ResourceDictionary PaletteRes => _paletteRes ??= new ResourceDictionary();

    [ThreadStatic] private static ResourceDictionary? _paletteRes;
    [ThreadStatic] private static ResourceDictionary? _styles;

    internal static ResourceDictionary Styles => _styles ??= new ResourceDictionary
    {
        Source = new Uri("/QControl;component/Ui/Theme.xaml", UriKind.Relative),
    };

    // 工作集回收后在 UI 线程空闲时解析跨页复用的样式，避免首次切页集中回填。
    // 颜色仍通过 DynamicResource 更新，不提前构造页面或加载设备数据。
    internal static void PreparePageStyles()
    {
        foreach (var key in new[] { "SwitchButton", "MiniButton", "MiniButtonDanger", "CardTag",
                                    "RangeSlider", "MiniCard", "PageScroll", "ConsolePanel", "CardTagText" })
            if (Styles[key] is Style style) style.Seal();
    }

    /// <summary>
    /// 丢掉旧的调色板字典 —— **UI 会话开始时（造窗口之前）和结束时各调一次**。
    ///
    /// 为什么必须换：窗口把这份字典合并进自己的 Resources，字典就把它登记成 owner。
    /// 用户关掉窗口后，Window 对象与那条 STA 线程都结束了，可**登记还在字典里**
    /// （字典是静态字段，比窗口活得久）。下一次开窗是**另一条 STA 线程**，构造函数里
    /// 的 Load → Apply 一写键就触发 ResourceDictionary.NotifyOwners，顺着 owner 链去动
    /// 上一会话的窗口 → ThemeManager.SyncWindowThemeMode 撞 VerifyAccess →
    /// InvalidOperationException「调用线程无法访问此对象」，窗口再也开不出来
    /// （关一次再点托盘必现）。
    ///
    /// 顺带解决泄漏：旧的字典实例连带上一个窗口的可视树，会一直被这个静态字段钉住。
    ///
    /// ⚠️ 只能在 UI 线程上调（会话开始/结束都在那条 cc-ui 线程上）。
    /// </summary>
    public static void ResetPalette()
    {
        _styles = null;
        _paletteRes = null;
        HighContrastPalette.Reset();
    }

    /// <summary>
    /// 从共享调色板字典里取画笔，**不依赖可视树、绝不抛异常**。
    ///
    /// 为什么需要它：页面里用 <c>new Run(...)</c> 现建的 inline / 图形，在渲染期用
    /// <c>(Brush)FindResource("TxtBrush")</c> 静态查，元素还没进逻辑树（或资源未生效）时
    /// 会连抛 ResourceReferenceKeyNotFoundException + InvalidCastException（NamedObject → Brush），
    /// 颜色被迫回退。共享字典 <see cref="PaletteRes"/> 是调色板的真源、启动即灌好，
    /// 直接查它即可，与树无关，换主题后下次渲染自然拿到新色（页面 Render 会重建这些元素）。
    /// </summary>
    public static Brush? PaletteBrush(string key)
        => PaletteRes.Contains(key) ? PaletteRes[key] as Brush : null;

    /// <summary>把共享调色板合并进某个元素自己的资源字典（幂等，可以反复调）。</summary>
    public static void AttachPalette(FrameworkElement element)
    {
        var merged = element.Resources.MergedDictionaries;
        foreach (var d in merged)
            if (ReferenceEquals(d, PaletteRes)) return;
        merged.Add(PaletteRes);
    }

    internal static UiPalette.AccentPreset Accent { get; private set; } = UiPalette.Presets[0];
    internal static UiPalette EffectivePalette { get; private set; } = UiPalette.Dark;

    internal static void SetAccent(UiPalette.AccentPreset preset)
    {
        if (Accent == preset) return;
        Accent = preset;
        Resolve(notify:false);
        Changed?.Invoke();
    }

    public static void Load(string? saved, bool rounded = false, string? accent = null)
    {
        Rounded = rounded;
        Accent = UiPalette.Presets.FirstOrDefault(p => p.Key == accent) ?? UiPalette.Presets[0];
        Mode = ThemeIntent.Parse(saved);
        Resolve(notify: false);
    }

    internal static bool Rounded { get; private set; }

    /// <summary>
    /// 背景图生效时把大面积表面（卡片 / 侧栏 / 顶栏）压成半透明，照片从底下透出来；
    /// 浮层（ToolTip / 确认框 / 下拉菜单）走 PopupBrush，永远不透明。
    /// 开 / 关都通过 <see cref="SetWallpaperMode"/> 走一次 <see cref="Resolve"/> 重灌共享字典。
    /// </summary>
    internal static bool WallpaperMode { get; private set; }

    internal static void SetWallpaperMode(bool on)
    {
        if (WallpaperMode == on) return;
        WallpaperMode = on;
        Resolve(notify: false);
    }

    /// <summary>
    /// 背景图模式的表面透明度：两种主题统一 70%。亮色是深色文字，照片透出只会让底子
    /// 变暗、吃文字对比，此前亮色单独收档到 75%；75% 验证读数仍然成立，统一到与暗色
    /// 相同的一档。浮层（ToolTip / 确认框 / 下拉菜单）走 PopupBrush，永远不透明。
    /// 抽成独立静态方法是为了不拉起 Loc / 心跳就能直接单测。
    /// </summary>
    internal static void ApplyTranslucentSurfaces(ResourceDictionary res)
    {
        const byte a = 0xB4;
        Color Faded(Color c) => Color.FromArgb(a, c.R, c.G, c.B);
        static SolidColorBrush Refade(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        if (res["PanelBrush"] is SolidColorBrush p)  res["PanelBrush"]  = Refade(Faded(p.Color));
        if (res["Panel2Brush"] is SolidColorBrush p2) res["Panel2Brush"] = Refade(Faded(p2.Color));
        if (res["RailBrush"] is SolidColorBrush r)   res["RailBrush"]   = Refade(Faded(r.Color));
        if (res["TopbarBrush"] is SolidColorBrush t) res["TopbarBrush"] = Refade(Faded(t.Color));
        if (res["CardBrush"] is LinearGradientBrush card && card.GradientStops.Count >= 2)
        {
            var g = new LinearGradientBrush { StartPoint = card.StartPoint, EndPoint = card.EndPoint };
            foreach (var stop in card.GradientStops)
                g.GradientStops.Add(new GradientStop(Faded(stop.Color), stop.Offset));
            g.Freeze();
            res["CardBrush"] = g;
        }
    }

    internal static void SetRounded(bool rounded)
    {
        if (Rounded == rounded) return;
        Rounded = rounded;
        ApplyStyle();
        Changed?.Invoke();
    }

    // 独立小窗的原生区域与内容边框同步，避免圆角外露出矩形底色。
    internal static void FrameWindow(Window window, System.Windows.Controls.Border frame)
    {
        var chrome = new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0, ResizeBorderThickness = new Thickness(0),
            GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false
        };
        System.Windows.Data.BindingOperations.SetBinding(chrome,
            System.Windows.Shell.WindowChrome.CornerRadiusProperty,
            new System.Windows.Data.Binding("CornerRadius") { Source = frame });
        System.Windows.Shell.WindowChrome.SetWindowChrome(window, chrome);
    }

    private static void ApplyStyle()
    {
        var res = PaletteRes;

        res["PanelRadius"] = new CornerRadius(Rounded ? 16 : 0);
        res["ControlRadius"] = new CornerRadius(Rounded ? 10 : 0);
        res["SliderHandleHeight"] = Rounded ? 12d : 16d;
        res["CompactBadgeInset"] = Rounded ? new Thickness(5.5,0,5.5,0) : new Thickness(4,0,4,0);
        res["BadgeRadius"] = new CornerRadius(Rounded ? 12 : 0);
        res["DialogCheckRadius"] = new CornerRadius(Rounded ? 5 : 0);
        res["TableBottomRadius"] = Rounded ? new CornerRadius(0,0,15,15) : default(CornerRadius);
        // 边框与内边距合计保持原值，切换风格时内容位置不变。
        res["TableInset"] = new Thickness(0,Rounded ? 1 : 0,0,0);
        res["GuideInset"] = Rounded ? new Thickness(13,16,13,13) : new Thickness(14);
        res["SummaryInset"] = Rounded ? new Thickness(11,5,9,5) : new Thickness(10,6,10,6);
        res["BadgeInset"] = Rounded ? new Thickness(8.5,0,8.5,0) : new Thickness(7,0,7,0);
        res["TagInset"] = Rounded ? new Thickness(8.5,1,8.5,1) : new Thickness(7,1,7,1);
        res["SaveInset"] = Rounded ? new Thickness(9.5,0,9.5,0) : new Thickness(8,0,8,0);
        res["GroupInset"] = Rounded ? new Thickness(1,1,1,0) : new Thickness(0);
        res["HeaderInset"] = new Thickness(0,Rounded ? 1 : 0,0,0);
        res["TableEdge"] = Rounded ? new Thickness(1) : new Thickness(1,2,1,1);
        res["GuideEdge"] = Rounded ? new Thickness(1) : new Thickness(0,3,0,0);
        res["SelectItemRadius"] = new CornerRadius(Rounded ? 7 : 0);
        res["SummaryEdge"] = Rounded ? new Thickness(1) : new Thickness(2,0,0,0);
        res["BadgeEdge"] = Rounded ? new Thickness(0) : new Thickness(3,0,0,0);
        res["PanelEdge"] = Rounded ? new Thickness(1) : new Thickness(1,0,1,1);
        res["HeaderEdge"] = new Thickness(0,Rounded ? 0 : 2,0,0);
        res["GroupEdge"] = Rounded ? new Thickness(0) : new Thickness(1,1,1,0);
        res["GroupGap"] = new Thickness(0,Rounded ? 6 : 0,0,0);
        res["CaptionRadius"] = new CornerRadius(Rounded ? 8 : 0);
        res["Decoration"] = Rounded ? Visibility.Collapsed : Visibility.Visible;
        res["SmallRadius"] = new CornerRadius(Rounded ? 5 : 0);
        res["DotRadius"] = Rounded ? 7d : 0d;
        res["ModeSlant"] = Rounded ? Transform.Identity : new SkewTransform(-7,0);
    }

    public static ThemeMode Parse(string? token) => ThemeIntent.Parse(token);

    public static string Token(ThemeMode mode) => ThemeIntent.Token(mode);

    /// <summary>切模式。返回 true = 需要落盘（调用方负责写回 presets.ui.theme）。</summary>
    public static bool SetMode(ThemeMode mode)
    {
        if (Mode == mode) return false;
        Mode = mode;
        Resolve(notify: true);
        return true;
    }

    /// <summary>手动切（侧栏那颗按钮）：暗 ↔ 亮。auto 状态下点它 = 脱离跟随。</summary>
    public static ThemeMode ManualOpposite()
        => Palette == UiPalette.Dark ? ThemeMode.Light : ThemeMode.Dark;

    /// <summary>
    /// 关闭「跟随系统」时用的那一档：**钉在当前生效的配色上，不翻色**。
    /// 跟随时 Windows 是浅色就固定浅色、是深色就固定深色 —— 用户要的是"停在眼前这一档"，
    /// 不是"切到反色"。以前的 `ManualOpposite()` 在跟随状态下正好给反色，关掉跟随
    /// 就跳到白天/黑夜，与文案「已固定为当前外观」不符。
    /// </summary>
    public static ThemeMode ManualCurrent()
        => Palette == UiPalette.Light ? ThemeMode.Light : ThemeMode.Dark;

    /// <summary>auto 模式下由主窗口每秒调一次：系统主题变了就重刷。</summary>
    public static void PollSystem()
    {
        if (Mode != ThemeMode.Auto) return;
        Resolve(notify: true);
    }

    public static bool SystemIsLight() => ThemeIntent.SystemIsLight();

    private static void Resolve(bool notify)
    {
        // 系统高对比度优先于深/浅主题；关闭后回到用户选择的主题。
        var next = SystemParameters.HighContrast
            ? HighContrastPalette.Current
            : (ThemeIntent.IsLight(Mode) ? UiPalette.Light : UiPalette.Dark);
        if (ReferenceEquals(next, Palette) && notify) return;
        UiHeartbeat.Step(Loc.T("主题:重灌调色板"));
        Palette = next;
        EffectivePalette = Palette.WithAccent(Accent);
        EffectivePalette.Apply(PaletteRes);
        ApplyStyle();          // 重灌共享字典 —— 所有引用者一起变
        // 高对比度主题下不动透明度：那套配色的可读性靠完全不透明撑着。
        if (WallpaperMode && !SystemParameters.HighContrast)
            ApplyTranslucentSurfaces(PaletteRes);
        if (notify) Changed?.Invoke();
    }
}
