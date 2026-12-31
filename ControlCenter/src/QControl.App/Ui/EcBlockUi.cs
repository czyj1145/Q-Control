using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace QControl.App.Ui;

/// <summary>
/// 「原厂占用 EC」时的**界面让位**：把会写 EC 的那几块置灰，并在页面里挂一句说明。
///
/// <para>
/// 为什么不是"点了再报错"：闸门落下后每一次写都会抛异常，用户点一下才看到一条 toast，
/// 关掉就没了 —— 他并不知道**为什么**点不动，会以为程序坏了。置灰 + 一句常驻说明
/// 才是诚实的表达：不是坏了，是我们主动把 EC 让给原厂了。
/// </para>
///
/// <para>
/// ⚠️ 只置灰**会写 EC** 的区域：风扇手动/曲线、系统三档、背光控制面板。
///    不碰 CPU 调校（走 MSR）、显卡超频（走 NVML）、电源计划（走 powercfg）——
///    那几块跟 EC 通道无关，原厂在跑也照样能用。
/// </para>
///
/// <para>
/// ⚠️ 用容器级 `IsEnabled = false`，不要逐个控件去改：WPF 的 IsEnabled 会沿逻辑树
///    向下合并，而各页每拍都在把子控件设回 true（例如「最大转速」按规矩恒为可点），
///    逐个改会被下一拍覆盖掉。容器级是唯一稳的写法。
/// </para>
/// </summary>
internal static class EcBlockUi
{
    // 遮罩已覆盖整块内容时，子控件保留原有选中态和配色，不再叠加单控件的禁用色。
    public static readonly DependencyProperty ShadedProperty = DependencyProperty.RegisterAttached(
        "Shaded", typeof(bool), typeof(EcBlockUi), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.Inherits));

    public static bool GetShaded(DependencyObject element) => (bool)element.GetValue(ShadedProperty);

    // 只在不透明底板上方绘制一层灰色。避免降低整个容器的 Opacity，露出窗口的点阵背景。
    private sealed class Veil : Border
    {
        protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
        {
            base.OnPropertyChanged(e);
            // 外层已遮住整卡时，内层不再叠色。
            if (e.Property == ShadedProperty) Opacity = (bool)e.NewValue ? 0 : 1;
        }
    }

    internal static Grid Shade(FrameworkElement content, UIElement source, bool fullCard = false)
    {
        var veil = new Veil { IsHitTestVisible = false };
        veil.SetResourceReference(Border.CornerRadiusProperty, "ControlRadius");
        veil.SetResourceReference(Border.BackgroundProperty, "DisabledVeilBrush");
        var region = new Grid { Children = { content, veil } };
        if (!fullCard)
        {
            veil.SetBinding(FrameworkElement.MarginProperty,new Binding(nameof(content.Margin)) { Source=content });
            region.SetBinding(UIElement.VisibilityProperty,new Binding(nameof(content.Visibility)) { Source=content });
        }
        void Update()
        {
            veil.Visibility = source.IsEnabled ? Visibility.Collapsed : Visibility.Visible;
            if (source.IsEnabled) content.ClearValue(ShadedProperty);
            else content.SetValue(ShadedProperty, true);
        }
        source.IsEnabledChanged += (_, _) => Update();
        Update();
        return region;
    }

    internal static void ShadeCard(Border card, UIElement source)
    {
        var body = (FrameworkElement)card.Child;
        card.Child = null;
        card.Child = Shade(body, source, fullCard:true);
    }

    /// <summary>
    /// 页面里那句常驻说明（三页共用同一份文案，别各写一句）。
    ///
    /// ⚠️ 分成两行是**故意的**（\n 而不是靠自动换行）：性能页左卡只有约 430px，
    ///    一句长文案会在任意位置折断，首版就断在「原厂占 / 用 EC」中间，还顶到下面的三档按钮上。
    /// ⚠️ 第二行必须指向设置页那颗开关：用户看完"为什么点不动"紧接着要问"那怎么办"，
    ///    答案有两个 —— 现在退出（顶栏胶囊 / 设置「立即退出」），或让它别再自己起来
    ///    （设置「抑制原厂开机自启」）。只写"退出"等于每次开机都要再退一次。
    /// </summary>
    public static string Note =>
        Loc.T("原厂控制中心正在运行：EC 操作已暂停\n")
        + Loc.T("设置 › 原厂软件：可立即退出，或抑制它的开机自启");

    /// <summary>
    /// 「这台机器的键盘背光不接管」（档案 `ec.backlight_mode: "none"`，现场机型：隐星 G15）。
    ///
    /// 为什么要单独一句、而不是复用 <see cref="Note"/>：那不是"让位给谁"、也不会自己恢复 ——
    /// 它是一条硬件边界（`0x0100` 会把 EC 卡在半条命令上，只能拔电复位）。
    /// 所以第二行必须指向用户还能用的那条路（Fn 键 / 原厂控制中心），否则等于只说"不行"。
    /// </summary>
    public static string BacklightNote =>
        Loc.T("这台机器的键盘背光不接管：0x0100 会让它的 EC 卡住\n")
        + Loc.T("键盘亮度用 Fn 键调（固件自己管，原厂控制中心也没有这一项）");

    /// <summary>按当前状态置灰 / 恢复，并显示或收起说明行（默认文案见 <see cref="Note"/>）。</summary>
    public static void Apply(bool blocked, TextBlock? note, params FrameworkElement?[] areas)
        => Apply(blocked, note, Note, areas);

    /// <summary>同上，但换一句说明（例如背光不接管时用 <see cref="BacklightNote"/>）。</summary>
    /// <param name="blocked">要写 EC 的那几块是否该让位。</param>
    /// <param name="note">页面里的说明 TextBlock（可空）。</param>
    /// <param name="text">这一页该挂的那句话。</param>
    /// <param name="areas">会写 EC 的容器（可空元素会被跳过）。</param>
    public static void Apply(bool blocked, TextBlock? note, string text, params FrameworkElement?[] areas)
    {
        foreach (var area in areas)
        {
            if (area is null) continue;
            area.IsEnabled = !blocked;
        }

        if (note is null) return;
        note.Text = text;
        note.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
    }
}
