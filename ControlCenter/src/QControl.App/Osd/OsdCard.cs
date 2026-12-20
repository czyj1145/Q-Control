using QControl.App.Render;
using QControl.App.Ui;

namespace QControl.App.Osd;

/// <summary>
/// OSD 显示内容。<c>Kind</c> 决定徽章里画什么图标与身份色（backlight / perf / fan / 其它→圆点）。
///
/// 2026-12-01 加两个可选量，让"状态"不只靠一句中文表达：
/// <list type="bullet">
/// <item><c>Tone</c> —— <c>ok</c> / <c>warn</c> / <c>off</c>：副标题按状态上色（绿/红/灰），
///       <c>off</c> 时图标与竖条也压灰、<c>warn</c> 时转暖红，一眼看出"出事了"；</item>
/// <item><c>Level</c> —— 有档位的提示（背光三档、性能三档）用它决定**颜色深浅/色相**：
///       性能按档换色相（蓝→青→红），背光低亮压暗一档。</item>
/// </list>
/// ⚠️ **档位不画方块条**：2026-10-13 用户明确要求「键盘背光下面的三个格子删除」，
///    档位信息只由副标题文字 + 颜色表达。别再把分段条加回来。
/// 三者都可空；缺省时卡片与旧版一致，外部 <c>/api/osd</c> 传自定义文案也不会变形。
/// </summary>
internal sealed record OsdSpec(string Kind, string Title, string Subtitle,
                               string? Tone = null, int? Level = null, int? Steps = null);

/// <summary>画好的一帧卡片：预乘 BGRA，调用方直接建位图贴 <c>UpdateLayeredWindow</c>。</summary>
internal sealed record CardBitmap(int W, int H, byte[] PremulBgra);

/// <summary>
/// 把一条提示画成 32bpp 预乘位图。版面数值集中在这张常量表里
/// （逻辑像素，乘 <c>scale</c> 后变物理像素）。
///
/// 底板**不透明**（2026-10-13 用户定的）：卡片很小，半透明会让文字和背后的
/// 窗口内容糊在一起。要改回半透明只动 <see cref="BgAlpha"/>。
///
/// 配色**不再写死**：全部来自 <see cref="OsdPalette"/>（暗/亮两套，2026-10-24 加），
/// 否则浅色模式下这块黑卡片会跟整个界面格格不入。
///
/// ⚠️ 为什么从 GDI+ 换成自绘：GDI+ 一进进程就拖着整个 WindowsDesktop 框架
///    （+7 MB 工作集起步）。这里形状走 <see cref="SoftCanvas"/> 的 SDF 光栅化，
///    文字走 <see cref="GdiText"/> 的 GDI 灰度字形，效果对齐早先实现。
/// ⚠️ 顺序仍是"底板 → 装饰 → 文字"，带 alpha 的装饰都画在不透明底上。
/// </summary>
internal static class OsdCard
{
    // ---------------- 版面（逻辑像素）----------------
    public const int Margin = 20;
    public const int CardH = 72;
    private const int CardMinW = 250;
    private const int CardPadX = 18;
    private const int BarW = 4;
    private const int BarInset = 14;
    private const int Gap = 13;
    private const int Badge = 40;
    private const int BadgeR = 11;
    private const int CardR = 16;
    private const float TitleSz = 21f;
    private const float SubSz = 13.5f;

    /// <summary>底板不透明度。配色在 <see cref="OsdPalette"/>，这里只管"要不要透"。</summary>
    private const byte BgAlpha = 255;

    public static CardBitmap Render(OsdSpec spec, float scale, OsdPalette pal)
    {
        var s = scale <= 0 ? 1f : scale;
        var title = spec.Title ?? "";
        var sub = spec.Subtitle ?? "";

        // 量文字（GDI 度量，与旧 GDI+ MeasureString 差别在 1~2px，肉眼无感）
        var (tw, th) = TextMetrics(title, TitleSz * s);
        var (sw, sh) = TextMetrics(sub, SubSz * s);

        var badge = Badge * s;
        var px = CardPadX * s;
        var stripeX = px;
        var badgeX = stripeX + BarW * s + Gap * s;
        var textX = badgeX + badge + Gap * s;

        // 档位只影响配色（见下面的 accent），**不占版面** —— 不画方块条
        var steps = spec.Steps is > 1 and <= 6 ? spec.Steps.Value : 0;
        var level = spec.Level is { } lv ? Math.Clamp(lv, 0, Math.Max(steps, 3)) : 0;

        var w = (int)MathF.Max(textX + MathF.Max(tw, sw) + px, CardMinW * s);
        var h = (int)(CardH * s);
        w = Math.Max(1, w);
        h = Math.Max(1, h);

        var c = new SoftCanvas(w, h);

        // ---- 身份色：哪一类提示；warn 状态下整个徽章转暖红（性能保持档位色，见 PerfAccent）----
        var accent = spec.Kind == "perf" && level > 0
            ? pal.PerfAccent(level)
            : pal.Accent(spec.Kind);
        // 背光低亮压暗一档：同色相不同明度，比多画一组格子干净（见 record 注释）
        if (spec.Kind == "backlight" && level == 1) accent = Mix(accent, pal.Muted, 0.45f);
        if (spec.Tone == "warn") accent = pal.Warn;
        else if (spec.Tone == "off") accent = Mix(accent, pal.Muted, 0.6f);

        // 徽章底是 accent 以 BadgeAlpha 叠在渐变底上；描边要"擦"回这块，得先算混合结果
        var badgeSolid = Blend(pal.BgTop, accent, pal.BadgeAlpha);

        // ⚠️ 底板**不掺类别色**（2026-12-01 试过 5~8%）：暗底上饱和色一掺，整张卡片像"警报卡"，
        //    浅色下更脏（风扇/狂暴两张直接变粉红）。类别只由竖条 + 徽章 + 副标题色表达。
        var top = (pal.BgTop.R, pal.BgTop.G, pal.BgTop.B, BgAlpha);
        var bottom = (pal.BgBottom.R, pal.BgBottom.G, pal.BgBottom.B, BgAlpha);
        c.FillRoundedGradient(0, 0, w, h, CardR * s, top, bottom);

        // ---- 左侧强调竖条（比卡片矮，读起来像"标记"而不是"边框"）----
        var barInset = BarInset * s;
        c.FillRounded((int)MathF.Round(stripeX), (int)MathF.Round(barInset),
                      Math.Max(1, (int)MathF.Round(BarW * s)),
                      Math.Max(1, (int)MathF.Round(h - 2 * barInset)),
                      BarW * s / 2f, accent.R, accent.G, accent.B, 255);

        // ---- 图标徽章 ----
        var badgeBox = new RectangleF(badgeX, (h - badge) / 2f, badge, badge);
        c.FillRounded((int)MathF.Round(badgeBox.X), (int)MathF.Round(badgeBox.Y),
                      Math.Max(1, (int)MathF.Round(badgeBox.Width)),
                      Math.Max(1, (int)MathF.Round(badgeBox.Height)),
                      BadgeR * s, accent.R, accent.G, accent.B, pal.BadgeAlpha);
        DrawIcon(c, spec.Kind, badgeBox, s, accent, badgeSolid, level);

        // 麦克风静音 / 摄像头关闭：压一条斜杠 —— 这两个图标的"禁用"含义在系统 UI 里是通用语言，
        // 比只改颜色更不容易看错（颜色只说明"状态变了"，斜杠说明"它被停用了"）。
        // ⚠️ 摄像头"操作失败"也是 warn，但设备并没有被关掉：按 kind+tone 精确匹配，
        //    别把失败的红卡画成"已禁用"，否则用户会以为摄像头被关了。
        if ((spec.Kind == "mic" && spec.Tone == "warn")
            || (spec.Kind == "camera" && spec.Tone == "off"))
        {
            var m = badge * 0.24f;
            c.StrokeLine(new PointF(badgeX + m, badgeBox.Y + m),
                         new PointF(badgeX + badge - m, badgeBox.Y + badge - m),
                         MathF.Max(1.5f, 1.9f * s), accent.R, accent.G, accent.B, 255);
        }

        // ---- 文字（有副标题时整体上移一点，让两行视觉居中）----
        var fg = (pal.Fg.R, pal.Fg.G, pal.Fg.B, (byte)255);
        var toneRgb = pal.ToneColor(spec.Tone) ?? pal.Fg2;
        var fg2 = (toneRgb.R, toneRgb.G, toneRgb.B, (byte)255);
        var ty = sub.Length > 0 ? h * 0.5f - 12.5f * s : h * 0.5f;
        DrawText(c, title, TitleSz * s, textX, ty, th, fg);
        if (sub.Length > 0)
            DrawText(c, sub, SubSz * s, textX, h * 0.5f + 13.5f * s, sh, fg2);

        // ---- 1px 内描边（暗色是极淡的高光，浅色是界面那条分割线）----
        c.StrokeRounded(0, 0, w, h, MathF.Max(1f, CardR * s - 1),
                        pal.Edge.R, pal.Edge.G, pal.Edge.B, pal.EdgeAlpha);

        return new CardBitmap(w, h, c.Buffer);
    }

    /// <summary>accent 以 alpha 叠在 bg 上的结果（徽章底那块实色，供描边"擦"回）。</summary>
    private static Rgb Blend(Rgb bg, Rgb fg, byte alpha) => Mix(bg, fg, alpha / 255f);

    /// <summary>线性混色：<paramref name="t"/> = 0 取 a、1 取 b。</summary>
    private static Rgb Mix(Rgb a, Rgb b, float t)
    {
        t = Math.Clamp(t, 0f, 1f);
        return new Rgb((byte)MathF.Round(a.R + (b.R - a.R) * t),
                       (byte)MathF.Round(a.G + (b.G - a.G) * t),
                       (byte)MathF.Round(a.B + (b.B - a.B) * t));
    }

    // ---------------------------------------------------------------- 开发用截图

    /// <summary>
    /// 把三种典型内容 × 暗/亮两套配色各渲一张 PNG（<c>&lt;stem&gt;-dark.png</c> / <c>-light.png</c>），
    /// 底衬一段模拟桌面 —— 卡片边缘、描边、字重全靠看图判断。
    ///
    /// 只在 <c>--osd-shot</c> 时调用（纯渲染，不起后端、不碰 EC、不提权）。
    /// 之所以要这个口子：OSD 是分层窗口 + 位图，走不了 <c>--ui-shot</c> 的窗口截图路径。
    /// </summary>
    public static int Shot(string path)
    {
        var samples = new OsdSpec[]
        {
            new("backlight", Loc.T("键盘背光"), Loc.T("高亮"), "ok", 2, 3),
            new("backlight", Loc.T("键盘背光"), Loc.T("关闭"), "off", 0, 3),
            new("perf", Loc.T("性能模式"), Loc.T("狂暴模式"), null, 3, 3),
            new("perf", Loc.T("性能模式"), Loc.T("游戏模式"), null, 2, 3),
            new("perf", Loc.T("性能模式"), Loc.T("办公模式"), null, 1, 3),
            new("fan", Loc.T("风扇"), Loc.T("最大（飓风）"), "warn"),
            new("caps", Loc.T("大写锁定"), Loc.T("已开启"), "ok"),
            new("caps", Loc.T("大写锁定"), Loc.T("已关闭"), "off"),
            new("scroll", Loc.T("滚动锁定"), Loc.T("已关闭"), "off"),
            new("touchpad", Loc.T("触控板"), Loc.T("已关闭"), "off"),
            new("mic", Loc.T("麦克风"), Loc.T("已静音"), "warn"),
            new("camera", Loc.T("摄像头"), Loc.T("已开启"), "ok"),
            new("camera", Loc.T("摄像头"), Loc.T("已关闭"), "off"),
            new("fnlock", Loc.T("Fn 键锁"), Loc.T("已锁定（F1~F12 优先）"), "ok"),
            new("media_play", Loc.T("媒体播放"), Loc.T("播放 / 暂停")),
        };
        var variants = new (string Name, OsdPalette Pal, Rgb DeskTop, Rgb DeskBottom)[]
        {
            ("dark", OsdPalette.Dark, Rgb.Hex("#2a2f3a"), Rgb.Hex("#1a1e26")),
            ("light", OsdPalette.Light, Rgb.Hex("#dfe4ec"), Rgb.Hex("#cfd6e2")),
        };

        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full) ?? ".";
        var stem = Path.GetFileNameWithoutExtension(full);
        Directory.CreateDirectory(dir);

        const float s = 1.25f;         // 常见缩放，字才看得清
        const int pad = 18;
        const int gapY = 16;

        foreach (var v in variants)
        {
            var cards = new List<CardBitmap>(samples.Length);
            foreach (var x in samples)
                cards.Add(Render(x, s, v.Pal));

            var w = cards.Max(c => c.W) + pad * 2;
            var h = cards.Sum(c => c.H) + gapY * (cards.Count - 1) + pad * 2;
            var c = new SoftCanvas(w, h);
            // 模拟桌面底色：白卡片必须有背景才看得出描边，深色卡片才看得出圆角
            c.FillRoundedGradient(0, 0, w, h, 0f,
                                  (v.DeskTop.R, v.DeskTop.G, v.DeskTop.B, (byte)255),
                                  (v.DeskBottom.R, v.DeskBottom.G, v.DeskBottom.B, (byte)255));

            var y = pad;
            foreach (var card in cards)
            {
                c.BlitPremul(card.PremulBgra, card.W, card.H, pad, y);
                y += card.H + gapY;
            }

            PngSave.FromCanvas(c, Path.Combine(dir, stem + "-" + v.Name + ".png"));
        }

        Console.WriteLine(Loc.T($"[shot] 已写入 {Path.Combine(dir, stem)}-dark.png / -light.png"));
        return 0;
    }

    // ---------------------------------------------------------------- 文字

    private static (float Width, float LineH) TextMetrics(string text, float px)
    {
        if (string.IsNullOrEmpty(text)) return (0f, 0f);
        var (asc, desc) = GdiText.VMetrics(px);
        return (GdiText.Measure(text, px), asc + desc);
    }

    /// <summary>把一行文字按"行盒视觉居中于 <paramref name="centerY"/>"画上去。</summary>
    private static void DrawText(SoftCanvas c, string text, float px, float x, float centerY,
                                 float lineH, (byte R, byte G, byte B, byte A) color)
    {
        if (string.IsNullOrEmpty(text) || lineH <= 0f) return;
        var (asc, _) = GdiText.VMetrics(px);
        var baseline = centerY - lineH / 2f + asc;
        GdiText.Draw(c, text, px, x, baseline, color.R, color.G, color.B, color.A);
    }

    // ---------------------------------------------------------------- 图标

    /// <summary>
    /// 极简图标：键盘（背光）/ 性能按档（羽毛·手柄·闪电）/ 风车（风扇）/ 圆点（通用）。
    /// <paramref name="level"/> 只对 <c>perf</c> 有意义（1 办公 / 2 游戏 / 3 狂暴）。
    /// </summary>
    private static void DrawIcon(SoftCanvas c, string kind, RectangleF box, float s, Rgb accent,
                                 Rgb badgeBg, int level = 0)
    {
        var cx = box.X + box.Width / 2f;
        var cy = box.Y + box.Height / 2f;
        var size = box.Width * 0.60f;
        var h = size / 2f;
        var stroke = MathF.Max(1.2f, 2f * s);
        var r = accent.R;
        var g = accent.G;
        var b = accent.B;

        switch (kind)
        {
            case "backlight":
            {
                // 键盘：圆角机身 + 两排键帽（下排是长空格）
                var body = new RectangleF(cx - h, cy - h * 0.72f, h * 2, h * 1.44f);
                StrokeRounded(c, body, 3f * s, stroke, accent, badgeBg);
                for (var i = 0; i < 4; i++)
                {
                    var kx = cx - h * 0.66f + i * h * 0.44f;
                    c.FillRounded((int)(kx - 1.6f * s), (int)(cy - h * 0.42f),
                                  Math.Max(1, (int)MathF.Ceiling(3.2f * s)),
                                  Math.Max(1, (int)MathF.Ceiling(h * 0.22f)),
                                  1f * s, r, g, b, 255);
                }
                c.FillRounded((int)(cx - h * 0.52f), (int)(cy + h * 0.02f),
                              Math.Max(1, (int)MathF.Ceiling(h * 1.04f)),
                              Math.Max(1, (int)MathF.Ceiling(h * 0.22f)),
                              1f * s, r, g, b, 255);
                break;
            }
            case "perf":
            {
                // 2026-12-01：按档位画界面「性能」页那张图（办公=羽毛 / 游戏=手柄 / 狂暴=闪电），
                // 不再三档共用一个闪电 —— 用户：「不要全都是闪电图标」。
                DrawPerf(c, level, cx, cy, size, stroke, accent, badgeBg);
                break;
            }
            case "fan":
            {
                c.StrokeEllipse(new PointF(cx, cy), h, stroke, r, g, b, 255);
                foreach (var deg in new[] { 90, 210, 330 })
                {
                    var t = deg * Math.PI / 180.0;
                    var rr = h * 0.74f;
                    c.StrokeLine(new PointF(cx, cy),
                                 new PointF((float)(cx + rr * Math.Cos(t)),
                                            (float)(cy + rr * Math.Sin(t))),
                                 stroke, r, g, b, 255);
                }
                c.FillEllipse(new PointF(cx, cy), MathF.Max(1.2f, 2.4f * s), r, g, b, 255);
                break;
            }
            case "caps":        // ⇪：向上箭头 + 底横线
            case "scroll":      // ⇩：同一个形状翻过来
            {
                var up = kind == "caps";
                var dir = up ? -1f : 1f;
                var pts = new[]
                {
                    new PointF(cx, cy + dir * h * 0.95f),
                    new PointF(cx - h * 0.72f, cy - dir * h * 0.08f),
                    new PointF(cx + h * 0.72f, cy - dir * h * 0.08f),
                };
                c.FillPolygon(pts, r, g, b, 255);
                c.FillRounded((int)MathF.Round(cx - h * 0.55f),
                              (int)MathF.Round(cy - dir * h * 0.45f) - (int)MathF.Round(1.6f * s) / 2,
                              Math.Max(1, (int)MathF.Round(h * 1.1f)),
                              Math.Max(1, (int)MathF.Round(1.6f * s)),
                              0.8f * s, r, g, b, 255);
                break;
            }
            case "num":         // "1"：竖线 + 左上斜线 + 底横
            {
                var w1 = MathF.Max(1.5f, 1.8f * s);
                var half = (int)MathF.Round(w1 / 2f);
                c.StrokeLine(new PointF(cx - h * 0.42f, cy - h * 0.42f),
                             new PointF(cx, cy - h * 0.88f), w1, r, g, b, 255);
                c.FillRounded((int)MathF.Round(cx) - half, (int)MathF.Round(cy - h * 0.88f),
                              Math.Max(1, (int)MathF.Round(w1)),
                              Math.Max(1, (int)MathF.Round(h * 1.72f)),
                              w1 / 2f, r, g, b, 255);
                c.FillRounded((int)MathF.Round(cx - h * 0.55f), (int)MathF.Round(cy + h * 0.84f),
                              Math.Max(1, (int)MathF.Round(h * 1.1f)),
                              Math.Max(1, (int)MathF.Round(w1)),
                              w1 / 2f, r, g, b, 255);
                break;
            }
            case "touchpad":    // 圆角板 + 按键分界
            {
                var pad = new RectangleF(cx - h, cy - h * 0.78f, h * 2, h * 1.56f);
                StrokeRounded(c, pad, 3f * s, stroke, accent, badgeBg);
                c.FillRounded((int)MathF.Round(cx - h * 0.72f), (int)MathF.Round(cy + h * 0.16f),
                              Math.Max(1, (int)MathF.Round(h * 1.44f)),
                              Math.Max(1, (int)MathF.Round(1.2f * s)),
                              0.6f, r, g, b, 255);
                break;
            }
            case "mic":         // 胶囊 + 底座
            {
                c.FillRounded((int)MathF.Round(cx - h * 0.29f), (int)MathF.Round(cy - h * 0.95f),
                              Math.Max(2, (int)MathF.Round(h * 0.58f)),
                              Math.Max(3, (int)MathF.Round(h * 1.15f)),
                              h * 0.29f, r, g, b, 255);
                c.FillRounded((int)MathF.Round(cx - h * 0.5f), (int)MathF.Round(cy + h * 0.3f),
                              Math.Max(3, (int)MathF.Round(h * 1.0f)),
                              Math.Max(1, (int)MathF.Round(1.5f * s)),
                              0.7f, r, g, b, 255);
                c.FillRounded((int)MathF.Round(cx) - Math.Max(1, (int)MathF.Round(1.5f * s)) / 2,
                              (int)MathF.Round(cy + h * 0.3f),
                              Math.Max(1, (int)MathF.Round(1.5f * s)),
                              Math.Max(2, (int)MathF.Round(h * 0.42f)),
                              0.7f, r, g, b, 255);
                break;
            }
            case "fnlock":      // 闭合的锁（Fn 锁开着）
            case "fnlock_off":  // 开口的锁（多媒体键优先）
            {
                // 锁体
                var body = new RectangleF(cx - h * 0.78f, cy - h * 0.05f, h * 1.56f, h * 1.15f);
                StrokeRounded(c, body, 2.4f * s, stroke, accent, badgeBg);
                // 锁梁：闭合时两端都落在锁体上，开口时右侧抬高并断开
                var open = kind == "fnlock_off";
                var arcCy = cy - h * 0.5f;
                var arcW = h * 0.9f;
                c.FillRounded((int)MathF.Round(cx - arcW / 2f), (int)MathF.Round(arcCy - h * 0.55f),
                              Math.Max(2, (int)MathF.Round(arcW)),
                              Math.Max(2, (int)MathF.Round(h * 0.6f)),
                              arcW / 2f, r, g, b, 255);
                c.FillRounded((int)MathF.Round(cx - arcW / 2f + stroke),
                              (int)MathF.Round(arcCy - h * 0.55f + stroke),
                              Math.Max(1, (int)MathF.Round(arcW - stroke * 2)),
                              Math.Max(1, (int)MathF.Round(h * 0.6f)),
                              arcW / 2f, badgeBg.R, badgeBg.G, badgeBg.B, 255);
                if (open)
                {
                    // 把弧的右腿切掉一截 = 开口
                    c.FillRounded((int)MathF.Round(cx + arcW * 0.06f), (int)MathF.Round(arcCy - h * 0.6f),
                                  Math.Max(2, (int)MathF.Round(arcW * 0.6f)),
                                  Math.Max(1, (int)MathF.Round(h * 0.34f)),
                                  0.6f, badgeBg.R, badgeBg.G, badgeBg.B, 255);
                }
                else
                {
                    // 闭合：两条腿落到锁体上
                    c.FillRounded((int)MathF.Round(cx - arcW / 2f + stroke), (int)MathF.Round(arcCy),
                                  Math.Max(1, (int)MathF.Round(stroke)), Math.Max(1, (int)MathF.Round(h * 0.42f)),
                                  0.4f, r, g, b, 255);
                    c.FillRounded((int)MathF.Round(cx + arcW / 2f - stroke * 2), (int)MathF.Round(arcCy),
                                  Math.Max(1, (int)MathF.Round(stroke)), Math.Max(1, (int)MathF.Round(h * 0.42f)),
                                  0.4f, r, g, b, 255);
                }
                // 钥匙孔
                c.FillEllipse(new PointF(cx, cy + h * 0.5f), h * 0.13f, r, g, b, 255);
                break;
            }
            case "camera":      // 机身 + 镜头 + 顶部小凸起
            {
                var body = new RectangleF(cx - h, cy - h * 0.62f, h * 2, h * 1.34f);
                StrokeRounded(c, body, 3f * s, stroke, accent, badgeBg);
                c.FillRounded((int)MathF.Round(cx - h * 0.3f), (int)MathF.Round(cy - h * 0.92f),
                              Math.Max(2, (int)MathF.Round(h * 0.6f)),
                              Math.Max(1, (int)MathF.Round(h * 0.34f)),
                              1.2f * s, r, g, b, 255);
                c.FillEllipse(new PointF(cx, cy + h * 0.05f), h * 0.42f, r, g, b, 255);
                c.FillEllipse(new PointF(cx, cy + h * 0.05f), h * 0.2f, badgeBg.R, badgeBg.G, badgeBg.B, 255);
                break;
            }
            case "win":         // 四格窗：与键盘上的 Win 键同一个图形
            {
                var q = h * 0.78f;                 // 单格边长
                var gap = h * 0.18f;               // 十字缝
                var x0 = cx - q - gap / 2f;
                var y0 = cy - q - gap / 2f;
                for (var gx = 0; gx < 2; gx++)
                {
                    for (var gy = 0; gy < 2; gy++)
                    {
                        c.FillRounded((int)MathF.Round(x0 + gx * (q + gap)),
                                      (int)MathF.Round(y0 + gy * (q + gap)),
                                      Math.Max(2, (int)MathF.Round(q)),
                                      Math.Max(2, (int)MathF.Round(q)),
                                      0.8f * s, r, g, b, 255);
                    }
                }
                break;
            }
            case "media_play":      // ▶ 播放/暂停（同一个键，副标题说明是切换）
            {
                var pts = new[]
                {
                    new PointF(cx - h * 0.5f, cy - h * 0.85f),
                    new PointF(cx + h * 0.8f, cy),
                    new PointF(cx - h * 0.5f, cy + h * 0.85f),
                };
                c.FillPolygon(pts, r, g, b, 255);
                break;
            }
            case "media_stop":      // ■
            {
                var side = MathF.Max(4f, h * 1.05f);
                c.FillRounded((int)MathF.Round(cx - side / 2f), (int)MathF.Round(cy - side / 2f),
                              Math.Max(2, (int)MathF.Round(side)), Math.Max(2, (int)MathF.Round(side)),
                              1.5f * s, r, g, b, 255);
                break;
            }
            case "media_prev":      // |◀
            case "media_next":      // ▶|
            {
                var dir = kind == "media_next" ? 1f : -1f;
                var pts = new[]
                {
                    new PointF(cx - dir * h * 0.15f, cy),
                    new PointF(cx - dir * h * 0.95f, cy - h * 0.75f),
                    new PointF(cx - dir * h * 0.95f, cy + h * 0.75f),
                };
                c.FillPolygon(pts, r, g, b, 255);
                var barW = MathF.Max(1.5f, 1.8f * s);
                c.FillRounded((int)MathF.Round(cx + dir * h * 0.5f),
                              (int)MathF.Round(cy - h * 0.8f),
                              Math.Max(1, (int)MathF.Round(barW)),
                              Math.Max(2, (int)MathF.Round(h * 1.6f)),
                              barW / 2f, r, g, b, 255);
                break;
            }
            default:
                c.FillEllipse(new PointF(cx, cy), h * 0.6f, r, g, b, 255);
                break;
        }
    }

    /// <summary>
    /// 性能模式图标 —— 与界面「性能」页三张档位卡**同一套轮廓**（<c>Ui/Icons.cs</c> 的
    /// <c>ModeOffice</c> 羽毛 / <c>ModeGame</c> 手柄 / <c>ModeBeast</c> 闪电）。
    ///
    /// 坐标原样照抄那三条 SVG path（24×24 网格），按 <paramref name="size"/> 等比铺到徽章上，
    /// 所以 OSD 和界面里的图标看起来是同一张图，只是尺寸不同。
    /// 未识别档位（level 0）退回闪电 —— 宁可给个通用符号，也别画错成"办公"。
    /// </summary>
    private static void DrawPerf(SoftCanvas c, int level, float cx, float cy, float size,
                                 float stroke, Rgb accent, Rgb badgeBg)
    {
        // 24 网格里各图标的实际占位不一样（羽毛几乎铺满，手柄只有中间 10 格高），
        // 放大一点点让它们在同一个徽章里"看起来一样大"；缩放绕中心，不破坏形状。
        var zoom = level == 2 ? 1.45f : 1f;
        float X(float v) => cx + (v - 12f) / 24f * size * zoom;      // 24 网格 → 屏幕
        float Y(float v) => cy + (v - 12f) / 24f * size * zoom;
        float L(float v) => v / 24f * size * zoom;                   // 长度换算

        switch (level)
        {
            case 1:     // 办公：羽毛（外轮廓闭合 + 一片羽轴）
            {
                var outline = new List<PointF>(48);
                Cubic(outline, 4, 20, 4, 20, 6.5f, 10.5f, 20, 4);
                Cubic(outline, 20, 4, 20, 4, 21, 16.5f, 12.5f, 19.5f);
                Cubic(outline, 12.5f, 19.5f, 8.4f, 20.8f, 4, 20, 4, 20);
                Polyline(c, outline, stroke, accent, X, Y, closed: true);

                var vein = new List<PointF>(16);
                Cubic(vein, 5.5f, 18.5f, 7, 13, 10.5f, 9.5f, 15, 7.5f);
                Polyline(c, vein, stroke, accent, X, Y, closed: false);
                break;
            }
            case 2:     // 游戏：手柄（圆角机身 + 十字键 + 两颗按钮）
            {
                var body = new RectangleF(X(2), Y(7.5f), L(20), L(10));
                StrokeRounded(c, body, L(5), stroke, accent, badgeBg);

                // ⚠️ 交叉键按界面原图是 3/24 网格，落到 40px 徽章上只有 4px、糊成一块；
                //    这里放大到 4.4/24（形状不变），这是"1.4 秒扫一眼"能认出来的下限。
                var arm = MathF.Max(2f, stroke * 1.15f);
                c.FillRounded((int)MathF.Round(X(6.6f)), (int)MathF.Round(Y(12.5f) - arm / 2f),
                              Math.Max(3, (int)MathF.Round(L(4.4f))), Math.Max(1, (int)MathF.Round(arm)),
                              arm / 2f, accent.R, accent.G, accent.B, 255);
                c.FillRounded((int)MathF.Round(X(8.8f) - arm / 2f), (int)MathF.Round(Y(10.3f)),
                              Math.Max(1, (int)MathF.Round(arm)), Math.Max(3, (int)MathF.Round(L(4.4f))),
                              arm / 2f, accent.R, accent.G, accent.B, 255);
                var dot = MathF.Max(1.2f, arm * 0.62f);
                c.FillEllipse(new PointF(X(16.2f), Y(11.2f)), dot, accent.R, accent.G, accent.B, 255);
                c.FillEllipse(new PointF(X(18.2f), Y(13.8f)), dot, accent.R, accent.G, accent.B, 255);
                break;
            }
            default:    // 狂暴 / 未知：闪电
            {
                var h = size / 2f;
                var pts = new[]
                {
                    new PointF(cx - h * 0.18f, cy - h),
                    new PointF(cx - h * 0.72f, cy + h * 0.18f),
                    new PointF(cx - h * 0.02f, cy + h * 0.18f),
                    new PointF(cx - h * 0.38f, cy + h),
                    new PointF(cx + h * 0.82f, cy - h * 0.26f),
                    new PointF(cx + h * 0.12f, cy - h * 0.26f),
                    new PointF(cx + h * 0.58f, cy - h),
                };
                c.FillPolygon(pts, accent.R, accent.G, accent.B, 255);
                break;
            }
        }
    }

    /// <summary>三次贝塞尔采样成折线（<paramref name="into"/> 存 24 网格坐标，首点不重复）。</summary>
    private static void Cubic(List<PointF> into,
                              float x0, float y0, float x1, float y1,
                              float x2, float y2, float x3, float y3, int steps = 12)
    {
        for (var i = 1; i <= steps; i++)
        {
            var t = i / (float)steps;
            var u = 1f - t;
            into.Add(new PointF(
                u * u * u * x0 + 3 * u * u * t * x1 + 3 * u * t * t * x2 + t * t * t * x3,
                u * u * u * y0 + 3 * u * u * t * y1 + 3 * u * t * t * y2 + t * t * t * y3));
        }
    }

    /// <summary>把 24 网格的折线逐段描边（<paramref name="closed"/> 时补最后一条回到起点）。</summary>
    private static void Polyline(SoftCanvas c, List<PointF> pts, float width, Rgb color,
                                 Func<float, float> X, Func<float, float> Y, bool closed)
    {
        for (var i = 0; i + 1 < pts.Count; i++)
            c.StrokeLine(new PointF(X(pts[i].X), Y(pts[i].Y)),
                         new PointF(X(pts[i + 1].X), Y(pts[i + 1].Y)),
                         width, color.R, color.G, color.B, 255);
        if (closed && pts.Count > 1)
            c.StrokeLine(new PointF(X(pts[^1].X), Y(pts[^1].Y)),
                         new PointF(X(pts[0].X), Y(pts[0].Y)),
                         width, color.R, color.G, color.B, 255);
    }

    /// <summary>圆角矩形描边：外框实心 + 内框用徽章底"擦"回，得到 stroke 效果。</summary>
    private static void StrokeRounded(SoftCanvas c, RectangleF box, float radius, float width,
                                      Rgb stroke, Rgb badgeBg)
    {
        c.FillRounded((int)MathF.Round(box.X - width / 2), (int)MathF.Round(box.Y - width / 2),
                      Math.Max(1, (int)MathF.Round(box.Width + width)),
                      Math.Max(1, (int)MathF.Round(box.Height + width)),
                      radius + width / 2, stroke.R, stroke.G, stroke.B, 255);
        // 徽章底 ≈ BgTop（不透明），把中间擦回来
        c.FillRounded((int)MathF.Round(box.X + width / 2), (int)MathF.Round(box.Y + width / 2),
                      Math.Max(1, (int)MathF.Round(box.Width - width)),
                      Math.Max(1, (int)MathF.Round(box.Height - width)),
                      MathF.Max(0.5f, radius - width / 2),
                      badgeBg.R, badgeBg.G, badgeBg.B, 255);
    }
}
