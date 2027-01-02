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
    // ================================================================ 版本更新
    //
    // 这一块干两件事：**检测**（后端查一次最新发布，GitHub → Gitee 回退）和
    // **下载 / 安装**（把安装包下到本机、校验、再起安装器）。
    //
    // 为什么不再"交给浏览器"（2026-11-14 用户要求）：点「前往下载」要跳出去、在对的附件里挑、
    // 下完再回来关程序 —— 三步里任一步走散都是"更新失败"（下成便携版 zip、下到旧版本、
    // 忘了先退出导致覆盖安装失败）。现在点一次就下到本机，SHA256 对上了才允许安装。
    //
    // ⚠️ 界面从不自己判断"能不能装"：能装与否由后端在 install 里再核一遍
    //    （文件还在不在、哈希是否通过），这里只负责把后端状态画出来。
    // ⚠️ 检查是**异步**的：后端起后台任务立刻返回，这里每 500 ms 拉一次内存状态直到出结果。
    //    为什么不在 UI 线程等：两个源各自 8 秒超时，最坏 16 秒，等到最后窗口就是假死。
    //    下载期间同样靠这个轮询画进度（后端读的是内存计数，不打网络）。

    private UpdateDto? _update;
    private DispatcherTimer? _updatePoll;
    private int _updatePollTicks;

    /// <summary>下载相关的三个瞬时态 —— 只有它们需要界面继续轮询。</summary>
    private static bool DlBusy(UpdateDownloadDto? d)
        => d?.State is "probing" or "downloading" or "cancelling" or "verifying";

    /// <summary>
    /// 把 `/api/app/update` 快照画成作者卡底部那一块：**版本号 + 状态短标签 + 说明 + 按钮**。
    ///
    /// 为什么版本号和更新检查挤在同一块：它们是同一件事的两面（"我这一版" / "有没有下一版"），
    /// 拆到两张卡里就得来回看；而右边「应用信息」本就该只讲运行信息
    /// （机型 / 端口 / 启动时间 / 已运行），六项全堆那儿太挤。
    /// </summary>
    private void RenderUpdate(UpdateDto? u)
    {
        _update = u;

        if (u is null)
        {
            VerValue.Text = "—";
            VerValue.ToolTip = null;
            PaintUpdate(dot: "DimBrush", title: "DimBrush");
            UpdateTitle.Text = "";
            UpdateDesc.Text = Loc.T("读不到后端状态，请重启控制中心");
            UpdateDesc.ToolTip = null;
            HideAlt();
            SetPrimary(Loc.T("检查更新"), enabled: false, tip: null);
            StopUpdatePoll();
            return;
        }

        var latest = u.Latest;
        var current = string.IsNullOrEmpty(u.Current) ? "—" : u.Current!;
        VerValue.Text = current;
        VerValue.ToolTip = Loc.T("当前版本 ") + current;

        switch (u.State)
        {
            case "checking":
                PaintUpdate(dot: "AccBrush", title: "DimBrush");
                UpdateTitle.Text = Loc.T("正在查询…");
                UpdateDesc.Text = Loc.T("向 GitHub / Gitee 查一次最新发布");
                UpdateDesc.ToolTip = null;
                HideAlt();
                SetPrimary(Loc.T("检查中…"), enabled: false, tip: Loc.T("正在查询：两个源各 8 秒超时，最长 16 秒"));
                StartUpdatePoll();
                return;      // 还在查：保持轮询，别在这里停表

            case "newer" when latest is not null:
                // 下载 / 校验 / 已下好这几态都在这里画；只有"还没下"才是纯提示
                if (RenderNewer(u, latest))
                {
                    StartUpdatePoll();
                    return;
                }
                break;

            case "latest":
                PaintUpdate(dot: "OkBrush", title: "OkBrush");   // 绿 = 这一路通了、且已是最新
                UpdateTitle.Text = Loc.T("已是最新");
                UpdateDesc.Text = string.IsNullOrEmpty(u.CheckedAt)
                    ? Loc.T("与更新源上的版本一致")
                    : Loc.T("上次检查 ") + u.CheckedAt;
                UpdateDesc.ToolTip = null;
                HideAlt();
                SetPrimary(Loc.T("检查更新"), enabled: true, tip: Loc.T("再查一次（自动检查每天一次）"));
                break;

            case "empty":
                // 两家更新源都 404：还没对外发布过任何版本（仓库私有也是这个响应）。
                // 说法要中性、颜色也要中性 —— 这不是错误，别让人以为控制中心坏了。
                PaintUpdate(dot: "DimBrush", title: "DimBrush");
                UpdateTitle.Text = Loc.T("还未发布");
                UpdateDesc.Text = Loc.T("更新源上还没有发布过版本");
                UpdateDesc.ToolTip = Loc.T("仓库可能仍为私有，或尚未创建 release；发布首个版本后此处会自动提示");
                HideAlt();
                SetPrimary(Loc.T("再查一次"), enabled: true, tip: Loc.T("尚未对外发布；发布首个版本后将在此显示新版本提示与下载入口"));
                break;

            case "error":
                PaintUpdate(dot: "HotBrush", title: "HotBrush",
                            border: "HotBrush", background: "HotSoftBrush");
                UpdateTitle.Text = Loc.T("检查失败");
                var why = ErrorText(u) ?? Loc.T("更新源没给原因");
                UpdateDesc.Text = why;
                UpdateDesc.ToolTip = why;      // 一行放不下的部分靠悬停看
                HideAlt();
                SetPrimary(Loc.T("重试"), enabled: true, tip: Loc.T("重新查询 GitHub / Gitee"));
                break;

            default:   // idle：进程刚起来、还没查过
                PaintUpdate(dot: "DimBrush", title: "DimBrush");
                UpdateTitle.Text = Loc.T("还没检查");
                UpdateDesc.Text = Loc.T("打开窗口时每天自动查一次");
                UpdateDesc.ToolTip = null;
                HideAlt();
                SetPrimary(Loc.T("检查更新"), enabled: true,
                           tip: Loc.T("向 GitHub 查一次最新发布（不通再走 Gitee）"));
                break;
        }

        StopUpdatePoll();
    }

    /// <summary>
    /// 「有新版本」这一态的全部子状态：未下载 / 下载中 / 取消中 / 校验中 / 已就绪 / 安装中 / 下载失败。
    ///
    /// 返回 true = 还在动（下载 / 取消 / 校验），调用方要继续轮询；false = 停在等用户动手。
    ///
    /// ⚠️ 判断"这份下载是不是属于当前这个新版本"必须比 tag：用户可能先下过 v0.2.0，
    ///    之后更新源又发了 v0.3.0 —— 拿旧包去装就是把版本装回去。
    /// </summary>
    private bool RenderNewer(UpdateDto u, UpdateLatestDto latest)
    {
        var dl = u.Download;
        // 判定在 Core（UpdateCard）：这份下载属不属于当前这一版、停在哪个子状态。
        // 文案与配色仍在这里 —— Core 只回答"是哪一种"。
        var stage = UpdateCard.Stage(UpdateCard.SameRelease(dl?.Version, latest.Tag), dl?.State);
        var d = dl!;   // stage ≠ Newer 时必不为 null：SameRelease 要求版本能比上

        var lv = string.IsNullOrEmpty(latest.Version) ? Loc.T("新版本") : latest.Version!;
        var pre = latest.Prerelease == true ? Loc.T("（预发布）") : "";

        if (stage == UpdateCardStage.Probing)
        {
            // 测速段还没有可信进度：如实说在挑通道，摆一个 0% 反而是假数据。
            PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush", background: "AccSoftBrush");
            UpdateTitle.Text = Loc.T("正在选下载通道…");
            UpdateDesc.Text = Loc.T("同时测一下 GitHub 与 Gitee，选最快的那条");
            UpdateDesc.ToolTip = Loc.T("每条只借 256 KB 测速；最终仍按整包体积与 SHA256 校验");
            SetPrimary(Loc.T("取消"), enabled: true, tip: Loc.T("停止测速并退出下载"));
            ShowRelease(latest);
            return true;
        }

        if (stage == UpdateCardStage.Downloading)
        {
            // 下载中是**唯一**该把整行点亮又带进度的时候：强调色 + 实心圆点，
            // 但按钮降级成普通样式（这时候主动作是"取消"，不是"继续"）。
            PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush", background: "AccSoftBrush");
            UpdateTitle.Text = Loc.T($"正在下载 {d.Percent ?? 0}%");
            var parts = new List<string>
            {
                $"{Humanize.BytesOrDash(d.Received)} / {Humanize.BytesOrDash(d.Total)}",
                Humanize.Rate(d.Speed),
            };
            if (Humanize.Eta(d.Eta) is { } eta) parts.Add(eta);
            UpdateDesc.Text = string.Join(" · ", parts);
            UpdateDesc.ToolTip = DownloadTip(d);
            SetPrimary(Loc.T("取消"), enabled: true, tip: Loc.T("停止下载并删掉半截文件"));
            ShowRelease(latest);
            return true;
        }

        if (stage == UpdateCardStage.Cancelling)
        {
            PaintUpdate(dot: "DimBrush", title: "DimBrush");
            UpdateTitle.Text = Loc.T("正在取消…");
            UpdateDesc.Text = Loc.T("停掉下载并删掉半截文件");
            UpdateDesc.ToolTip = null;
            SetPrimary(Loc.T("取消中…"), enabled: false, tip: null);
            ShowRelease(latest);
            return true;
        }

        if (stage == UpdateCardStage.Verifying)
        {
            PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush", background: "AccSoftBrush");
            UpdateTitle.Text = Loc.T("正在校验…");
            UpdateDesc.Text = Loc.T("核对 SHA256 与文件体积（几秒）");
            UpdateDesc.ToolTip = d.File;
            SetPrimary(Loc.T("校验中…"), enabled: false, tip: null);
            ShowRelease(latest);
            return true;
        }

        if (stage == UpdateCardStage.Installing)
        {
            // 安装阶段继续轮询（返回 true）：后端每 500ms 从安装状态文件读出真实步骤与已用时；
            // 安装器失败 / 意外退出 / 超时后后端把状态放回 ready + error，这里随即显示原因并恢复按钮。
            var ins = d.Install;
            PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush", background: "AccSoftBrush");
            UpdateTitle.Text = Loc.T("正在安装…");
            var parts = new List<string>();
            if (ins?.Waiting == true) parts.Add(Loc.T("等待管理员授权…"));
            else if (ins?.Text is { Length: > 0 } stepText) parts.Add(stepText);
            else parts.Add(Loc.T("正在启动安装程序…"));
            if (ins?.ElapsedS is long sec && sec >= 1)
                parts.Add(Loc.T($"已用时 {Humanize.Uptime(sec)}"));
            UpdateDesc.Text = string.Join(" · ", parts);
            UpdateDesc.ToolTip = InstallTip(d, ins);
            SetPrimary(Loc.T("安装中…"), enabled: false, tip: Loc.T("安装程序正在写文件"));
            ShowRelease(latest);
            return true;
        }

        if (stage == UpdateCardStage.Ready)
        {
            var installErr = DlError(d);
            if (!string.IsNullOrEmpty(installErr))
            {
                // 上一次静默安装失败（例如旧程序退不掉 / 安装器报错 / 意外退出）：
                // 直接摆出原因并让按钮可重试，不必重启程序。
                PaintUpdate(dot: "HotBrush", title: "HotBrush", border: "HotBrush", background: "HotSoftBrush");
                UpdateTitle.Text = Loc.T("安装未完成");
                UpdateDesc.Text = installErr!;
                UpdateDesc.ToolTip = installErr;
                ShowRelease(latest);
                var retry = d.Verified == true;
                SetPrimary(retry ? Loc.T("重新安装") : Loc.T("打开发布页"), enabled: true,
                           tip: retry ? Loc.T("再试一次静默安装（会弹管理员授权）")
                                      : Loc.T("发布未提供校验和，只能到发布页手动下载核对"));
                return false;
            }

            PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush", background: "AccSoftBrush",
                        accentButton: true);
            UpdateTitle.Text = Loc.T($"已下载 {lv}{pre}");
            UpdateDesc.Text = d.Verified == true
                ? Loc.T("SHA256 校验通过 · 点「安装」覆盖安装并自动重启")
                : Loc.T("发布未提供 SHA256，无法自动安装 · 请到发布页手动下载");
            UpdateDesc.ToolTip = UpdateCard.ReadyTip(
                d.Target, d.Portable == true, d.File, d.ExpectedSha256, latest.Tag, latest.Version);

            // 没有官方校验和的包**不提供**自动安装入口：那份文件从哪来无从判断，
            // 而安装会提权执行（2026-12-06 审查 S4）。按钮改成"打开发布页"。
            var installable = d.Verified == true;
            SetPrimary(installable ? Loc.T("安装") : Loc.T("打开发布页"),
                       enabled: true,
                       tip: installable ? Loc.T("安装前会再核一遍 SHA256；会弹管理员授权")
                                        : Loc.T("发布未提供校验和，只能到发布页手动下载核对"));
            ShowRelease(latest);
            return false;
        }

        if (stage == UpdateCardStage.DownloadFailed)
        {
            PaintUpdate(dot: "HotBrush", title: "HotBrush", border: "HotBrush", background: "HotSoftBrush");
            UpdateTitle.Text = Loc.T("下载失败");
            var why = DlError(d) ?? Loc.T("更新源没给原因");
            UpdateDesc.Text = why;
            UpdateDesc.ToolTip = why;
            ShowRelease(latest);
            SetPrimary(InstallerAsset(latest) is null ? Loc.T("打开发布页") : Loc.T("重试下载"), enabled: true,
                       tip: Loc.T("重新下载安装包"));
            return false;
        }

        // ---- 还没下：正常的新版本提示 ----
        // 这一态是**唯一**值得把整行点亮的时候：强调色圆点 + 淡强调底 + 实心按钮。
        // 圆点**不脉冲** —— 脉冲表示"正在进行"，而"有新版本"是已经出结果、等你动手。
        PaintUpdate(dot: "AccBrush", title: "AccBrush", border: "AccBrush",
                    background: "AccSoftBrush", accentButton: true);
        UpdateTitle.Text = Loc.T($"有新版本 {lv}{pre}");

        var bits = new List<string>();
        if (Humanize.Day(latest.PublishedAt) is { } day) bits.Add(day + Loc.T(" 发布"));
        // 摘要取公告的**第一条正文**（不是原始 Markdown）：以前直接把 body 前 48 字塞进来，
        // 于是这一行显示的是「## 更新内容 ### 新增 **侧栏新…」—— 标记全露在外面。
        if (NotesSummary(latest.Notes) is { Length: > 0 } note) bits.Add(Humanize.OneLine(note, 48));
        UpdateDesc.Text = bits.Count > 0 ? string.Join(" · ", bits) : Loc.T("点「下载」把安装包下到本机");
        // 说明只占一行，长的部分会被省略号吃掉 —— 完整公告点「更新说明」看弹窗
        UpdateDesc.ToolTip = latest.Notes is { Length: > 0 } full ? full : null;

        var exe = InstallerAsset(latest);
        SetPrimary(exe is null ? Loc.T("打开发布页") : Loc.T("下载"), enabled: true,
                   tip: exe is null
                       ? Loc.T("该版本没附安装包，只能到发布页手动下载")
                       : Loc.T($"自动选最快的通道下载（{(exe.Size is long sz && sz > 0 ? Humanize.BytesOrDash(sz) : "体积未知")}），") +
                         Loc.T("显示预计剩余时间，下完校验 SHA256"));
        ShowRelease(latest);
        return false;
    }

    /// <summary>下载失败的原因（DTO 里是 JsonElement?，可能为 null）。</summary>
    private static string? DlError(UpdateDownloadDto? dl)
        => dl?.Error is { ValueKind: JsonValueKind.String } e ? e.GetString() : null;

    /// <summary>下载中的悬停详情：用了哪条通道、预计还要多久、包落在哪。</summary>
    private static string DownloadTip(UpdateDownloadDto d)
    {
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(d.Channel)) lines.Add(Loc.T("通道：") + d.Channel);
        if (Humanize.Eta(d.Eta) is { } eta) lines.Add(eta);
        if (!string.IsNullOrEmpty(d.File)) lines.Add(Loc.T("安装包：") + d.File);
        return lines.Count > 0 ? string.Join("\n", lines) : Loc.T("正在下载");
    }

    /// <summary>安装中的悬停详情：当前步骤、多久没进展、安装包位置与日志线索。</summary>
    private static string InstallTip(UpdateDownloadDto d, UpdateDownloadInstallDto? ins)
    {
        var lines = new List<string>();
        if (ins?.Text is { Length: > 0 } t && ins.Waiting != true) lines.Add(t);
        if (ins?.IdleS is long idle && idle >= 60 && ins.Done != true)
            lines.Add(Loc.T($"安装程序已经 {idle} 秒没有更新步骤"));
        lines.Add(Loc.T("装完会自动重新打开控制中心；失败会在这里显示原因，可重新安装"));
        if (!string.IsNullOrEmpty(d.File)) lines.Add(Loc.T("安装包：") + d.File);
        return string.Join("\n", lines);
    }

    /// <summary>发布附件里的安装包：选包规则在 Core（优先 setup，其次第一个 exe）。</summary>
    private static UpdateLatestAssetsItemDto? InstallerAsset(UpdateLatestDto latest)
    {
        var assets = latest.Assets;
        if (assets is not { Count: > 0 }) return null;
        var idx = UpdateCard.PickInstallerIndex(assets.Select(a => a.Name).ToList());
        return idx < 0 ? null : assets[idx];
    }

    private void SetPrimary(string text, bool enabled, string? tip)
    {
        UpdateButton.Content = text;
        UpdateButton.IsEnabled = enabled;
        if (tip is null) UpdateButton.ClearValue(FrameworkElement.ToolTipProperty);
        else UpdateButton.ToolTip = tip;
    }

    /// <summary>显示次按钮（目前只有「发布页」）：地址缺失就整颗藏掉，别留一个点了没反应的控件。</summary>
    private void ShowAlt(string text, string? url)
    {
        var ok = !string.IsNullOrEmpty(url);
        UpdateAltButton.Content = text;
        UpdateAltButton.Tag = ok ? url : null;
        UpdateAltButton.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        UpdateAltButton.IsEnabled = ok;
    }

    private void HideAlt() => UpdateAltButton.Visibility = Visibility.Collapsed;

    /// <summary>
    /// 次按钮：**有公告就打开公告弹窗**，发布本身没写公告才退回「发布页」。
    ///
    /// 为什么不是三颗按钮（下载 / 更新说明 / 发布页）：这一行只占半幅卡，
    /// 三颗并排会把版本号和「有新版本 x.y.z」挤成半行 —— 挤掉的正是用户要看的那句。
    /// 公告弹窗里另有「打开发布页」，去发布页这条路没断。
    /// </summary>
    private void ShowRelease(UpdateLatestDto latest)
    {
        var notes = HasNotes(latest);
        ShowAlt(notes ? Loc.T("更新说明") : Loc.T("发布页"), latest.Url);
        UpdateAltButton.ToolTip = notes
            ? Loc.T("在弹窗里看这一版改了什么（发布说明全文）")
            : Loc.T("在浏览器里打开发布页（看完整说明与校验和）");
    }

    private static bool HasNotes(UpdateLatestDto latest) => latest.Notes is { Length: > 0 };

    /// <summary>
    /// 那一行说明的摘要：取公告里**第一条正文**（跳过 `## 更新内容` / `### 新增` 这类标题），
    /// 没有正文才退回第一块。解析在 Core（<see cref="ReleaseNotes"/>），这里不另写一份。
    /// </summary>
    private static string? NotesSummary(string? notes)
    {
        var blocks = ReleaseNotes.Parse(notes);
        var first = blocks.FirstOrDefault(b => b.Kind is NotesBlockKind.Paragraph or NotesBlockKind.Bullet)
                    ?? blocks.FirstOrDefault();
        if (first is null) return null;
        var text = string.Concat(first.Spans.Select(s => s.Text)).Trim();
        return text.Length > 0 ? text : null;
    }

    /// <summary>
    /// 给这一块上状态色：圆点 + 状态标签字色 +（必要时）行底色/描边 + 按钮等级。
    ///
    /// ⚠️ 一律 <c>SetResourceReference</c> / <c>ClearValue</c>，**不要**直接赋 SolidColorBrush：
    ///    本地写死的画刷在切主题后会停在旧颜色上（CapBox / AutoBox 踩过同一个坑）。
    /// ⚠️ 只有「有新版本」「检查失败」两态才染底色与描边，其余 ClearValue 回样式默认 ——
    ///    本地值会压掉 SetRow 的 hover 描边 Trigger，还回去才有点击反馈。
    /// </summary>
    private void PaintUpdate(string dot, string title,
                             string? border = null, string? background = null,
                             bool accentButton = false)
    {
        UpdateDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, dot);
        UpdateTitle.SetResourceReference(TextBlock.ForegroundProperty, title);

        // 原「正在查」的脉冲呼吸已删（2026-10-28 全部装饰动效下架）：那一态仍然靠
        // AccBrush 亮点 + 「正在检查…」文案区分，只是不再闪。
        UpdateDot.Opacity = dot == "DimBrush" ? 0.45 : 1;

        if (border is null) UpdateRow.ClearValue(Border.BorderBrushProperty);
        else UpdateRow.SetResourceReference(Border.BorderBrushProperty, border);

        UpdateRow.SetResourceReference(Border.BackgroundProperty, background ?? "Panel2Brush");

        UpdateButton.Style = (Style)FindResource(accentButton ? "MiniButtonAccent" : "MiniButton");
    }

    /// <summary>
    /// 点按钮：**有新版时它只负责去下载**（一个控件只表达一件事），
    /// 其余状态都是"查一次"。
    /// </summary>
    private async void Update_Click(object sender, RoutedEventArgs e)
    {
        var u = _update;
        var latest = u?.Latest;

        if (u?.State == "newer" && latest is not null)
        {
            var dl = u.Download;
            var same = dl is not null && latest.Tag is { Length: > 0 } tag
                       && string.Equals(dl.Version, tag, StringComparison.OrdinalIgnoreCase);

            if (same && UpdateCard.CancelApplies(dl!.State))
            {
                await PostUpdateAsync("/api/app/update/cancel", Loc.T("取消下载失败"));
                return;
            }

            if (same && dl!.State is "ready" or "installing")
            {
                // 没有官方校验和的包不自动装（后端也会拒）：直接去发布页手动下载。
                if (dl.State == "ready" && dl.Verified != true)
                {
                    OpenUrl(latest.Url, Loc.T("发布页"));
                    return;
                }
                await InstallAsync(latest, dl);
                return;
            }

            // 发布里没有 exe 附件：只能去发布页（别让用户点一下只收到"没有安装包"的报错）
            if (InstallerAsset(latest) is null)
            {
                OpenUrl(latest.Url, Loc.T("发布页"));
                return;
            }

            await PostUpdateAsync("/api/app/update/download", Loc.T("下载失败"));
            return;
        }

        // 其余状态：查一次
        UpdateButton.IsEnabled = false;
        ActResult result;
        try
        {
            result = await Task.Run(() => _api.Post("/api/app/update/check", new JsonObject()));
        }
        finally
        {
            // 请求抛异常（管道断开）时也得把按钮拨回来，否则检查更新这颗按钮永久置灰。
            UpdateButton.IsEnabled = true;
        }
        if (!result.Ok)
        {
            Toast(result.Why(Loc.T("检查更新失败")), false);
            return;
        }

        _updatePollTicks = 0;
        RenderUpdate(_api.Update());     // 后端已置 checking，立刻切态并开始轮询
    }

    /// <summary>
    /// 次按钮：有公告就弹公告（<see cref="ReleaseNotesDialog"/>），没有才去浏览器打开发布页。
    /// 地址一律从渲染时写进 Tag 的那份取，这里不猜。
    /// </summary>
    private async void UpdateAlt_Click(object sender, RoutedEventArgs e)
    {
        var latest = _update?.Latest;
        if (latest is not null && HasNotes(latest))
        {
            await ReleaseNotesDialog.ShowAsync(
                this, NotesTitle(latest), NotesMeta(latest), NotesSections(latest));
            return;
        }
        OpenUrl(UpdateAltButton.Tag as string ?? latest?.Url, Loc.T("发布页"));
    }

    /// <summary>
    /// 公告弹窗的每一节 = 一个版本。后端从本机版本起把**中间跳过的每一版**都列出来
    /// （按版本号倒序），于是"隔了三个版本没更新"时能看到三段改动，而不是只有最后一版。
    /// 列表没取到就退回只有 latest 一版 —— 与旧行为一致，不留白。
    /// </summary>
    private List<ReleaseNotesDialog.NotesSection> NotesSections(UpdateLatestDto latest)
    {
        var list = _update?.Releases;
        if (list is not { Count: > 0 })
            return [new ReleaseNotesDialog.NotesSection(null, latest.Notes, latest.Url)];

        // 只有一版时不必画版本号分节标题：弹窗顶上已经写着这一版是哪个
        var multi = list.Count > 1;
        return list.Select(r => new ReleaseNotesDialog.NotesSection(
            multi ? VersionLabel(r) : null, r.Notes, r.Url)).ToList();
    }

    /// <summary>多版时分节标题：`0.2.0 · 11-14 发布`。</summary>
    private static string VersionLabel(UpdateReleasesItemDto r)
    {
        var ver = string.IsNullOrEmpty(r.Version) ? r.Tag : r.Version;
        var pre = r.Prerelease == true ? Loc.T("（预发布）") : "";
        var day = Humanize.Day(r.PublishedAt);
        return (string.IsNullOrEmpty(ver) ? Loc.T("新版本") : ver) + pre + (day is null ? "" : " · " + day);
    }

    /// <summary>公告弹窗的标题：`更新内容 · 0.2.0（预发布）`。</summary>
    private static string NotesTitle(UpdateLatestDto latest)
    {
        var ver = string.IsNullOrEmpty(latest.Version) ? latest.Tag : latest.Version;
        var pre = latest.Prerelease == true ? Loc.T("（预发布）") : "";
        return string.IsNullOrEmpty(ver) ? Loc.T("更新内容") : Loc.T($"更新内容 · {ver}{pre}");
    }

    /// <summary>
    /// 标题下那行小字：多版时说明"从哪一版起一共几版"（这才是用户最想知道的信息），
    /// 单版仍写发布日期（精确到秒没意义，见 <see cref="Humanize.Day"/>）。
    /// </summary>
    private string? NotesMeta(UpdateLatestDto latest)
    {
        if (_update?.Releases is { Count: > 1 } list)
        {
            var to = string.IsNullOrEmpty(latest.Version) ? latest.Tag : latest.Version;
            var from = _update?.Current;
            return string.IsNullOrEmpty(from)
                ? Loc.T($"共 {list.Count} 个版本的更新")
                : Loc.T($"从 {from} 到 {to}，共 {list.Count} 个版本的更新");
        }

        return Humanize.Day(latest.PublishedAt) is { } day ? day + Loc.T(" 发布") : null;
    }

    /// <summary>
    /// 起下载 / 取消下载。两者都是"后端只置状态、活儿在后台"，所以发完请求立刻重画状态。
    ///
    /// ⚠️ 后端回 200 也可能是失败（`ok:false` + error）—— 那不是 HTTP 错，是"这下下不了"，
    ///    所以统一从快照的 `download.error` 取人话，而不是只看 HTTP 结果。
    /// </summary>
    private async Task PostUpdateAsync(string path, string failLabel)
    {
        UpdateButton.IsEnabled = false;
        ActResult r;
        try
        {
            r = await Task.Run(() => _api.Post(path, new JsonObject()));
        }
        catch (Exception ex)
        {
            // 请求抛异常（管道断开等）时也得把按钮拨回来，否则下载 / 取消按钮永久置灰。
            UpdateButton.IsEnabled = true;
            Toast(Loc.T(failLabel) + "：" + ex.Message, false);
            return;
        }
        var now = _api.Update();
        RenderUpdate(now);

        var why = DlError(now?.Download);
        if (why is { Length: > 0 }) Toast(why, false);
        else if (!r.Ok) Toast(r.Why(failLabel), false);
    }

    /// <summary>
    /// 点「安装」：先确认，再交给后端提权起安装器。
    ///
    /// 为什么要确认：这一步会弹 UAC，然后**静默覆盖安装**并自动重启控制中心
    /// （安装期间风扇会交回 EC 固件，按它自己的曲线调速）。一句话说清"会发生什么"比让人自己猜强。
    /// </summary>
    private async Task InstallAsync(UpdateLatestDto latest, UpdateDownloadDto dl)
    {
        var ver = string.IsNullOrEmpty(latest.Version) ? Loc.T("新版本") : latest.Version!;
        var lines = new List<string>
        {
            Loc.T("点「安装」后会弹出管理员授权，随后静默覆盖安装；装完控制中心会自动重新打开，")
            + Loc.T("并提示更新结果。\n安装期间风扇交回 EC 固件按它自己的曲线调速，属正常现象。"),
        };
        if (dl.Target is { Length: > 0 } target) lines.Insert(0, Loc.T("安装到：") + target);
        if (dl.Portable == true)
            lines.Insert(1, Loc.T("当前这份不是安装版：装完会在上面的目录里多出一份，当前位置的文件不会被动。"));

        var ok = await UiDialog.ConfirmAsync(
            this,
            Loc.T($"安装 {ver}？"),
            string.Join("\n\n", lines),
            okText: Loc.T("安装"));
        if (!ok) return;

        UpdateButton.IsEnabled = false;
        ActResult r;
        try
        {
            r = await Task.Run(() => _api.Post("/api/app/update/install", new JsonObject()));
        }
        catch (Exception ex)
        {
            // 同上：请求异常也得把按钮拨回来，否则安装入口永久置灰。
            UpdateButton.IsEnabled = true;
            Toast(Loc.T("启动安装程序失败") + "：" + ex.Message, false);
            return;
        }
        var now = _api.Update();
        RenderUpdate(now);

        var why = DlError(now?.Download);
        if (why is { Length: > 0 }) Toast(why, false);
        else if (!r.Ok) Toast(r.Why(Loc.T("启动安装程序失败")), false);
        else Toast(Loc.T("正在静默安装，装完会自动重开控制中心"), true);
    }

    /// <summary>在浏览器里打开一个地址。非 https 一律拦下（更新源被劫持时这是第一道闸）。</summary>
    private void OpenUrl(string? url, string what)
    {
        if (string.IsNullOrEmpty(url))
        {
            Toast(what + Loc.T("地址缺失"), false);
            return;
        }
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https")
        {
            Toast(what + Loc.T("地址不是 https，已拦下：") + url, false);
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.ToString()) { UseShellExecute = true });
            Toast(Loc.T("已在浏览器打开") + what, true);
        }
        catch (Exception ex)
        {
            Toast(Loc.T("打不开浏览器：") + ex.Message, false);
        }
    }

    /// <summary>检查 / 下载期间每 500 ms 看一眼后端状态。快照是内存拼的，不打网络。</summary>
    private void StartUpdatePoll()
    {
        if (!IsLoaded) return;      // 卸载态别起表，切回来由 Loaded 接上
        if (_updatePoll is null)
        {
            _updatePoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _updatePoll.Tick += (_, _) =>
            {
                _updatePollTicks++;
                var now = _api.Update();

                // 下载不设上限：一个包在慢网里要十几分钟，超时判死只会把正在走的进度抹掉
                if (DlBusy(now?.Download))
                {
                    _updatePollTicks = 0;
                    RenderUpdate(now);
                    return;
                }

                // 安装中：同样继续轮询（后端读安装状态文件，失败/超时会自己把状态放回 ready）
                if (now?.Download?.State == "installing")
                {
                    _updatePollTicks = 0;
                    RenderUpdate(now);
                    return;
                }

                if (now?.State != "checking")
                {
                    RenderUpdate(now);   // 出结果了：渲染 + 内部停表
                    return;
                }
                if (_updatePollTicks < 40) return;   // 20 秒还不出结果 = 后端那边卡住了

                StopUpdatePoll();
                SetPrimary(Loc.T("重试"), enabled: true, tip: Loc.T("重新查询 GitHub / Gitee"));
                UpdateDesc.Text = Loc.T("查询超时（网络不通或更新源无响应），请稍后重试");
            };
        }
        if (!_updatePoll.IsEnabled) _updatePoll.Start();
    }

    private void StopUpdatePoll()
    {
        _updatePoll?.Stop();
        _updatePollTicks = 0;
    }

    /// <summary>错误文案：`error` 在 DTO 里是 JsonElement?（采样时可能是 null）。</summary>
    private static string? ErrorText(UpdateDto u)
        => u.Error is { ValueKind: System.Text.Json.JsonValueKind.String } e ? e.GetString() : null;
}
