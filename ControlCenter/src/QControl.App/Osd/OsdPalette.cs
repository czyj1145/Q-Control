using QControl.App.Ui;

namespace QControl.App.Osd;

/// <summary>
/// OSD 提示条的两套配色。底板/文字/描边直接取 <see cref="ThemeHex"/>（与界面、托盘菜单
/// 同一份真源），只有"强调色"是 OSD 自己的一套 —— 卡片很小，界面的青色在上面显不出层次。
///
/// ⚠️ 2026-10-24 之前 OSD 只有一套写死的深色，浅色模式下屏幕左上角突然黑一块，
///    用户报「OSD 外观不会跟随白天黑夜模式」。现在 <see cref="Resolve"/> **每次弹出时现算**，
///    与 <c>Tray/TrayPalette</c> 同一套路子：切完主题立刻按 FN，出来的就是新色，
///    不需要谁去推送，auto 下系统主题变了也不用监听。
///
/// ⚠️ 2026-12-01 加"语义色"：同一个 OSD 现在要同时表达**哪一类提示**（<see cref="Accent"/>）
///    和**状态好坏**（<see cref="ToneColor"/>）。两者分开 —— 身份色回答"这是什么"，
///    状态色回答"现在是开着还是关了/失败了"。别把它们合成一个，否则背光关灯和麦克风静音
///    会长得一样。
/// </summary>
internal sealed record OsdPalette(
    Rgb BgTop,      // 底板渐变起点
    Rgb BgBottom,   // 底板渐变终点
    Rgb Bar,        // 默认强调色（未识别类别时用）
    Rgb Fg,         // 标题
    Rgb Fg2,        // 副标题（中性态）
    Rgb Edge,       // 1px 内描边
    byte EdgeAlpha,
    byte BadgeAlpha,
    Rgb Ok,         // 状态色：开启 / 已锁定 / 正常
    Rgb Warn,       // 状态色：失败 / 静音 / 飓风这类"要留神"
    Rgb Muted,      // 状态色：关闭 / 解锁 / 中性
    bool IsLight)
{
    /// <summary>暗色：沿用 OSD 原来的深色卡片（黑底白字 + 亮蓝强调）。</summary>
    public static readonly OsdPalette Dark = new(
        BgTop: Rgb.Hex("#202430"),
        BgBottom: Rgb.Hex("#11131a"),
        Bar: Rgb.Hex("#60a5fa"),
        Fg: Rgb.Hex("#ffffff"),
        Fg2: Rgb.Hex("#98a2ba"),
        Edge: Rgb.Hex("#ffffff"),
        EdgeAlpha: 26,
        BadgeAlpha: 46,
        Ok: Rgb.Hex("#3ddc97"),
        Warn: Rgb.Hex("#ff7a6b"),
        Muted: Rgb.Hex("#8b95a7"),
        IsLight: false);

    /// <summary>
    /// 浅色：#f4f7fc 卡片 → <see cref="ThemeHex.LightCardBottom"/>，文字用界面主字色，
    /// 描边直接用界面那条分割线。强调色在 #60a5fa → #2f7fd6 压深一档，
    /// 否则白底上（尤其徽章底色只有 38/255）几乎看不见。
    /// </summary>
    public static readonly OsdPalette Light = new(
        BgTop: Rgb.Hex(ThemeHex.LightPanel),
        BgBottom: Rgb.Hex(ThemeHex.LightCardBottom),
        Bar: Rgb.Hex("#2f7fd6"),
        Fg: Rgb.Hex(ThemeHex.LightTxt),
        Fg2: Rgb.Hex("#5d6979"),
        Edge: Rgb.Hex(ThemeHex.LightLine),
        EdgeAlpha: 255,
        BadgeAlpha: 38,
        Ok: Rgb.Hex("#0f7a4e"),
        Warn: Rgb.Hex("#c0392b"),
        Muted: Rgb.Hex("#6b7787"),
        IsLight: true);

    /// <summary>
    /// 类别身份色：同一个键的提示条永远是这个颜色，用户第二次看到就不用读字。
    ///
    /// 取值原则：**同族同色**（Caps/Num/Scroll、触控板、Win 锁都是"键盘/输入"蓝），
    /// 只有真正不同性质的东西才换色相（背光暖黄、FnLock 紫、媒体紫、性能按档）。
    /// </summary>
    public Rgb Accent(string? kind) => kind switch
    {
        // 背光用蓝（2026-12-01 用户：「键盘换蓝色」）。比"键盘类"那组蓝略亮一点，
        // 三档靠明度区分：高亮=亮蓝、低亮=压暗、关闭=灰。
        "backlight" => IsLight ? Rgb.Hex("#1668b8") : Rgb.Hex("#4ea8ff"),
        "perf" => PerfAccent(2),
        "fan" => IsLight ? Rgb.Hex("#1a7fa8") : Rgb.Hex("#57d1ff"),
        "caps" or "num" or "scroll" or "touchpad" or "win" or "camera" or "mic"
            => IsLight ? Rgb.Hex("#2f6fd0") : Rgb.Hex("#6fa8ff"),
        "fnlock" or "fnlock_off" => IsLight ? Rgb.Hex("#6c4bb8") : Rgb.Hex("#b48cff"),
        "media_play" or "media_stop" or "media_prev" or "media_next"
            => IsLight ? Rgb.Hex("#7a4bb8") : Rgb.Hex("#c58cff"),
        _ => Bar,
    };

    /// <summary>
    /// 性能三档的身份色：办公=青、游戏=蓝、狂暴=红（2026-12-01 按用户要求对调前两档）。
    /// 与界面档位卡同一套心理暗示（越热越红），也让"按了 FN+3 到哪一档"不用读字就能看出来。
    /// </summary>
    public Rgb PerfAccent(int level) => level switch
    {
        <= 1 => IsLight ? Rgb.Hex("#0f8f83") : Rgb.Hex("#38d6c4"),
        2 => IsLight ? Rgb.Hex("#2f7fd6") : Rgb.Hex("#5eb8ff"),
        _ => IsLight ? Rgb.Hex("#cf3a2f") : Rgb.Hex("#ff6b5e"),
    };

    /// <summary>
    /// 状态色。tone 由调用方给（<c>ok</c> / <c>warn</c> / <c>off</c>），
    /// 没给就返回 null = 沿用副标题原来的中性灰。
    /// </summary>
    public Rgb? ToneColor(string? tone) => tone switch
    {
        "ok" => Ok,
        "warn" => Warn,
        "off" => Muted,
        _ => null,
    };

    /// <summary>
    /// token（<c>presets.ui.theme</c>）→ 此刻该用的那套色。auto 由 <see cref="ThemeIntent"/>
    /// 按注册表现算，**不缓存**。
    /// </summary>
    public static OsdPalette Resolve(string? token) => ThemeIntent.IsLight(token) ? Light : Dark;
}
