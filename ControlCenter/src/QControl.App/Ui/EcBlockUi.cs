using System.Windows;
using System.Windows.Controls;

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
    /// <summary>
    /// 页面里那句常驻说明（三页共用同一份文案，别各写一句）。
    ///
    /// ⚠️ 长度按**性能页左卡**（约 430px）卡着写的：那句一换行，就会顶到下面的三档按钮上
    ///    （2026-12-06 首版 55 字，实测换行后与按钮贴住）。"怎么退出"的指引留给顶栏胶囊，
    ///    这里只说清"为什么点不动"。
    /// </summary>
    public const string Note =
        "原厂控制中心正在运行：EC 操作已暂停，退出原厂软件后自动恢复";

    /// <summary>按当前状态置灰 / 恢复，并显示或收起说明行。</summary>
    /// <param name="blocked">`/api/status` 的 `ec.contended`。</param>
    /// <param name="note">页面里的说明 TextBlock（可空）。</param>
    /// <param name="areas">会写 EC 的容器（可空元素会被跳过）。</param>
    public static void Apply(bool blocked, TextBlock? note, params FrameworkElement?[] areas)
    {
        foreach (var area in areas)
        {
            if (area is null) continue;
            area.IsEnabled = !blocked;
            // ⚠️ 光 IsEnabled 不够：本项目的卡片按钮样式在禁用态只改了很淡的描边，
            //    截图对比过（三档按钮几乎看不出变化）。压暗到 0.45 与"曲线关着"那套
            //    视觉一致（见 CoolView.RenderCurveEnabled 的 0.45）。
            //    ⚠️ 调用点必须排在那些"每拍把 Opacity 设回 1.0"的方法**之后**，否则会被覆盖。
            area.Opacity = blocked ? 0.45 : 1.0;
        }

        if (note is null) return;
        note.Text = Note;
        note.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
    }
}
