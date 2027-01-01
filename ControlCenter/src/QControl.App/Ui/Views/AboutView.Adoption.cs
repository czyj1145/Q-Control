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
    // ================================================================ 机型适配
    //
    // 给**别的广达机型**用户留的出口。**一次采集做完两件事**（2026-11-08）：
    //   · 读：多帧采样（偏移按 G16 Pro 标定）→ 本机档案；
    //   · 写：性能档 APMD 逐值写入读回 + 键盘背光换档读回（写前读原值、写完恢复）。
    // 以前这两半分在两次采集里，中间还要求用户自己去设置页开总闸试写 —— 三跳，
    // 绝大多数人走到第二跳就散了，于是采集包里永远只有"读"的证据，那台机器就永远适配不了。
    //
    // 三个入口：
    //   · 一键采集 → POST {adopt:true, save:true, probe:true}，**先过原厂门槛**（没开就提醒打开、
    //     开着但界面关着就提醒打开界面，见 Ui/VendorPrompt），**再弹一次确认**（会写 EC）；
    //   · 只读采集 → 同一条接口 probe:false：一个字节都不写，所以不弹确认（但一样过原厂门槛 ——
    //     引导那一段是性能档 / 分区 / 槽位 / 转速的唯一来源，原厂没开就白采）；
    //   · 复制全文 → 只复制**刚才那一份**采集的人读全文（不再偷偷再采一次：
    //     以前它调 save:false 重新采一份，用户拿到的是"和发给我们的不一样"的另一份）。

    private bool _adoptBusy;
    private UiLanguage _captureLanguage = Loc.Current;
    private string _idleCaptureHint = Loc.TKey("X0087");

    // 页面可能在切换语言前就已创建。只替换静态文案，保留采集进度、错误和结果。
    private void RefreshCaptureLanguage()
    {
        if (_captureLanguage == Loc.Current) return;
        _captureLanguage = Loc.Current;

        if (AdoptHint.Text == _idleCaptureHint)
            AdoptHint.Text = Loc.TKey("X0087");
        _idleCaptureHint = Loc.TKey("X0087");
        if (!_adoptBusy && _adoptText is null)
        {
            var initial = "待采集";
            if (AdoptState.Text == initial || AdoptState.Text == Loc.TranslateIn(UiLanguage.En, initial))
                AdoptState.Text = Loc.T(initial);
        }

        {
            AdoptPrivacy.Text = Loc.T("完整采集会短暂切换性能档和背光并恢复。只读采集不写 EC。报告已脱敏。");
            AdoptPrivacy.ToolTip = Loc.TKey("X0078");
        }

        for (var i = 0; i < _adoptSegs.Length; i++)
            _adoptSegs[i].ToolTip = Loc.TKey($"X{239 + i:D4}");

        SetButton(AdoptSaveButton, "X0096", "X0095");
        SetButton(AdoptReadonlyButton, "X0094", "X0093");
        SetButton(AdoptCopyButton, "X0092", "X0091");
        SetButton(AdoptSubmitButton, "X0090", "X0089");
        AdoptLocateButton.Content = Loc.T("定位采集包");
        AdoptLocateButton.ToolTip = Loc.T("在资源管理器中选中最近一次采集包（logs\\adopt-*.json）");
        if (_adoptRestored) RenderRestoredAdoptState();
        SetButton(AdoptStopButton, "X0037", "X0101");
        SetButton(AdoptRestartButton, "X0100", "X0099");
        SetButton(AdoptEnableButton, "X0098", "X0097");
        SetButton(AdoptVendorButton, "X0080", "X0079");

        static void SetButton(Button button, string label, string tip)
        {
            button.Content = Loc.TKey(label);
            button.ToolTip = Loc.TKey(tip);
        }
    }

    /// <summary>
    /// 这一轮采集里用户按过「结束」。只用来决定**收尾怎么说**：
    /// 前 3 段结束 ⇒ 本轮作废（后端不写档案）；第 4 段结束 ⇒ 已抓到的写帧照常出档案。
    /// 两种都要说清，不能让状态行停在"采集中"。
    /// </summary>
    private bool _adoptStopping;
    private string? _adoptPackPath;
    private string? _adoptText;
    private string? _adoptIssueTitle;
    private string? _adoptIssueBody;
    /// <summary>当前显示的采集包是从磁盘找回的（不是本轮刚采的），切语言时重画状态文案。</summary>
    private bool _adoptRestored;
    private string? _adoptRestoredName;
    private DispatcherTimer? _adoptPoll;

    /// <summary>四段进度的格子（构造时按 XAML 里的顺序填，别在这里 new 一堆 Border）。</summary>
    private Border[] _adoptSegs = [];

    /// <summary>这一轮是否包含「引导原厂」那一段（跳过引导 / 没装原厂时进度条只画 3 段）。</summary>
    private bool _adoptGuideExpected = true;

    /// <summary>跳过引导时的三段进度名（对应后端步号 1 采样 / 2 验证写入 / 4 生成档案）。</summary>
    private static readonly string[] NoGuideStepNames = ["采样", "验证写入", "生成档案"];

    /// <summary>已经启动脉动动画的那一段（-1 = 没有）。见 <see cref="PaintAdoptProgress"/>。</summary>
    private int _pulseStep = -1;

    private static int IntOf(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)d;
        }
        return 0;
    }

    private async void AdoptSave_Click(object sender, RoutedEventArgs e)
        // 引导观察给 150 秒：每一步都要在原厂界面里翻一下，60 秒常常不够。
        // 步骤走完会自己收尾（见 GuideWindow.Mark），所以放宽不会让用户干等。
        => await AdoptAsync(probe: true, observeSeconds: MachineObserve.GuidedSeconds);

    private async void AdoptReadonly_Click(object sender, RoutedEventArgs e)
        // 只读也带引导：引导那一段**一个字节都不写**（只 peek 缓冲区 + 读 status），
        // 但它是风扇分区/槽位/三档 APMD/转速的唯一来源。以前这里 observe:0，
        // 于是"不愿意让程序写 EC"的用户交上来的包永远只有温度偏移 —— 那台机器
        // 就永远差一半。不愿意写的人，恰恰最需要靠引导把语义补上。
        => await AdoptAsync(probe: false, observeSeconds: MachineObserve.GuidedSeconds);

    private async void AdoptEnable_Click(object sender, RoutedEventArgs e)
    {
        if (_adoptBusy) return;      // 采集还在跑：此刻的档案与配置都不完整

        var ok = await UiDialog.ConfirmAsync(
            this,
            Loc.T("按这次引导启用本机？"),
            Loc.T("按这次引导认出的能力打开 EC 写入，并重启加载新档案。\n\n")
            + Loc.T("这是照原厂写命令推出来的，没经作者复核：写错重启即可恢复，")
            + Loc.T("风扇写入仍只观察过、没自己试过。\n\n")
            + Loc.T("随时可在设置页「EC 控制」关掉。"),
            okText: Loc.T("启用并重启"),
            danger: true);
        if (!ok) return;

        // ⚠️ 别在 UI 线程上同步 POST（2026-12-10 审查）：这一条既落盘 model.json、
        //    又要过 EC 写入开关，慢起来就是整窗没反应 —— 与重启那一步同样放后台。
        var r = await Task.Run(() => _api.Post("/api/app/settings", new JsonObject { ["ec_enabled"] = true }));
        if (!r.Ok)
        {
            Toast(r.Why(Text(r.Raw?["error"]) ?? Loc.T("打开 EC 写入失败")), false);
            return;
        }

        // 与「重启生效」同一条路（零 UAC 任务代启），只是不再问第二次
        var restart = UiElevate.RestartElevated("about");
        switch (restart.Status)
        {
            case QControl.Hal.Sys.ElevateStatus.Started:
                Toast(Loc.T("已启用，正在重启加载新档案…"), true);
                break;
            case QControl.Hal.Sys.ElevateStatus.Cancelled:
                Toast(Loc.T("已启用 EC 写入，但重启被取消 —— 手动重开一次控制中心才会用上新档案"), false);
                break;
            default:
                Toast(Loc.T("已启用 EC 写入；重启失败：") + (restart.Detail ?? Loc.T("原因未知")), false);
                break;
        }
    }

    private void AdoptCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_adoptText is not { Length: > 0 })
        {
            Toast(Loc.T("先采集一次，再复制全文"), false);
            return;
        }
        try
        {
            Clipboard.SetText(_adoptText);
            Toast(Loc.T("已复制到剪贴板"), true);
        }
        catch (Exception ex)
        {
            Toast(Loc.T("复制失败：") + ex.Message, false);
        }
    }

    /// <summary>
    /// 「提交采集包」：打开新建 Issue 页，标题与摘要已经按这次采集填好 ——
    /// 采集包本身在资源管理器里已经选中，用户把它拖进正文就交完了。
    ///
    /// 为什么不做成"一键上传"：控制中心没有服务端，也**不该**为收一个文件开一条上行通道
    /// （那会把"只读本地、不外联"这条底线破掉，还得处理鉴权 / 配额 / 隐私）。所以这里
    /// 只做两步能做的事：把该说的话填好、把文件选好。**唯一要用户亲手做的是拖一次文件**
    /// —— 浏览器不允许网页替用户选本地文件，这一步谁也没法省。
    ///
    /// 没有 GitHub 账号 / 打不开浏览器时不要变成死路：正文会落到剪贴板，旁边还有
    /// 「复制全文」和系统日志目录，用户贴到任何渠道都能交（README 里也是这么写的）。
    /// </summary>
    private void AdoptSubmit_Click(object sender, RoutedEventArgs e)
    {
        if (_adoptPackPath is not { Length: > 0 })
        {
            Toast(Loc.T("这次没写出采集包文件，没法提交（看提示行里的原因）"), false);
            return;
        }

        // 正文里写着「已在本机资源管理器中选中」：重启后恢复的采集包还没选中过，
        // 提交时再选一次，顺手把要拖的文件摆到用户面前（已经选着也无害）。
        RevealInExplorer(_adoptPackPath);

        var url = QControl.App.Updates.UpdateChecker.GitHubRepo + "/issues/new"
                  + "?title=" + Uri.EscapeDataString(_adoptIssueTitle ?? Loc.T("[机型适配] 采集包"))
                  + "&body=" + Uri.EscapeDataString(_adoptIssueBody ?? "");

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

            // 顺手把正文留在剪贴板：GitHub 未登录时会跳登录页、预填的正文就丢了 ——
            // 那一步用户没法预防，我们至少让他能粘回来（提示里会说明，不做暗地里的搬运）。
            try { Clipboard.SetText(_adoptIssueBody ?? ""); } catch { /* 剪贴板被占着就算了 */ }

            Toast(Loc.T("已打开提交页：把刚选中的 .json 拖进去 —— 没有附件无法适配（摘要在剪贴板）"), true);
        }
        catch (Exception ex)
        {
            // 打不开浏览器就把该说的话留在剪贴板里（用户去哪都能交，别卡死在一步）
            try { Clipboard.SetText((_adoptIssueTitle ?? "") + "\n\n" + (_adoptIssueBody ?? "")); }
            catch { /* 剪贴板也被占着：至少下面的 toast 说了文件在哪 */ }
            Toast(Loc.T("打不开浏览器：") + ex.Message + Loc.T("（摘要已复制到剪贴板）"), false);
        }
    }

    /// <summary>
    /// 提交页正文。**只写适配需要的、且不含隐私的**：机型名、程序版本、采集结论、
    /// 文件名（不带完整路径 —— 路径里有用户名）。
    ///
    /// 未适配机型额外列三行**硬件实物**（2026-12-13）：风扇几把、键盘之外有没有独立灯珠、
    /// 键盘是不是分区背光。这三项 EC 永远自报不出来 —— 风扇只有"转起来才看得见的计数"，
    /// Logo / 尾灯是否物理存在、分区边界都在机身上。以前正文只问"原厂能不能调风扇"，
    /// 作者接到包仍得回帖追问一轮，或者把一个不存在的灯写进档案（机械师曙光16 那次靠用户
    /// 口头确认）。已适配机型不谈这些：那台机器的档案已经定稿，这一份包只用于回归对照。
    /// </summary>
    private static string IssueBody(JsonObject? raw, bool probe, bool layoutVerified,
                                    QControl.Core.Devices.VendorPresence presence, bool trusted)
    {
        var name = Text(raw?["name"]);
        var samples = raw?["samples"]?.ToJsonString() ?? "?";

        var sb = new System.Text.StringBuilder();
        sb.AppendLine("**机型**：" + (name is { Length: > 0 } n ? n : "（见采集包）"));
        sb.AppendLine("**程序**：Q-Control " + AppState.AppVersion);
        sb.Append(Loc.T("**采集**：")).Append(samples).Append(Loc.T(" 帧采样 · "))
          .Append(layoutVerified ? Loc.T("偏移按隐星 G16 Pro 标定") : Loc.T("偏移没标定（见采集包）"));
        sb.AppendLine();

        if (!probe) sb.AppendLine("**写入**：这次是只读采集，没有验证写入。");
        else
        {
            var perf = raw?["writes_verified"]?["perf"] is JsonNode p && p.GetValue<bool>();
            var light = raw?["writes_verified"]?["backlight"] is JsonNode b && b.GetValue<bool>();
            var skip = Text(raw?["probe_skip"]);
            sb.Append("**写入**：").AppendLine(skip is { Length: > 0 }
                ? Loc.T("没验（") + skip + "）"
                : Loc.T($"性能档 {(perf ? "读回一致" : "没对上")} / 键盘背光 {(light ? "读回一致" : "没对上")} / 风扇按设计未验证"));
        }

        if (!trusted)
        {
            // 先把程序这边认到的路数摆出来（没有就不编），再列机身实物。
            // 2026-12-20：硬件问卷在引导小窗里当场问、答案进采集包。正文只**转述**答案，
            // 没答的才退回旧问句 —— 不再让作者拿到包还得回帖追问一轮（issue #15 就是卡在这）。
            var seen = IntOf(raw?["fan_rpm"]?["count"]);
            var declared = IntOf(raw?["fan_rpm"]?["declared"]);
            var fanLine = seen > 0 ? Loc.T($"EC 采样看到 {seen} 路") : Loc.T("没认出风扇路数");
            if (declared > 0 && declared != seen) fanLine += Loc.T($"、档案声明 {declared} 路");

            var answers = raw?["hardware_answers"] as JsonObject;
            string Answer(string id) => answers?[id] is JsonNode v && v.GetValueKind() == System.Text.Json.JsonValueKind.String
                ? Text(answers[id]) ?? "" : "";

            sb.AppendLine();
            sb.AppendLine("**硬件实物**（EC 不会自报，决定档案怎么写）：");
            var hf = Answer("fans");
            sb.AppendLine("- 风扇：" + (hf.Length > 0
                ? hf + (seen > 0 ? Loc.T($"（EC 采样看到 {seen} 路）") : "")
                : fanLine + Loc.T(" —— 机身实际有几把？含不归 EC 管的那把（电源 / 侧出风）。")));
            var hl = Answer("lights");
            sb.AppendLine("- 灯：" + (hl.Length > 0 ? hl
                : Loc.T("键盘之外有没有 Logo 灯 / 尾灯？（可多选）")));
            var hk = Answer("keyboard");
            sb.AppendLine("- 键盘分区：" + (hk.Length > 0 ? hk
                : Loc.T("背光有没有分区（A/B/C 三区各一色），还是整块同色？")));
            var hkc = Answer("keyboard_color");
            // 只有"没有分区（整块同色）"才需要答单区调色；有分区 / 没背光不适用，别再追问。
            var kbNoZones = hk == QControl.Core.Devices.AdoptGuide.HardwareNoZones;
            sb.AppendLine("- 单区调色：" + (hkc.Length > 0
                ? hkc
                : hk.Length == 0 || kbNoZones
                    ? Loc.T("没分区（单区）的键盘能不能调色？")
                    : Loc.T("不适用（不是单区键盘）")));
            var hv = Answer("vendor_fan");
            sb.AppendLine("- 原厂自定义风扇：" + (hv.Length > 0 ? hv
                : presence == QControl.Core.Devices.VendorPresence.Installed
                    ? Loc.T("ControlCenter 里有没有自定义风扇（手动拉转速 / 自定义曲线）？")
                    : Loc.T("这台机器没装原厂控制中心（或只卸载了一半），自定义风扇 / 分区 / 槽位没法对着原厂确认 —— 以前装过吗？")));
            var hg = Answer("gfx");
            sb.AppendLine("- 显卡模式：" + (hg.Length > 0 ? hg
                : Loc.T("原厂里能切几档显卡模式（混合 / 独显直连 / 集显）？")));
        }

        sb.AppendLine();
        // 这一句是硬要求：没有附件就没有逐帧证据，作者判不了 SKU 与偏移。
        // 别写成"可选"或给兜底渠道 —— 那会让人以为只贴摘要也能适配。
        sb.AppendLine("**采集包（必须上传，否则无法适配）**：`logs\\adopt-*.json` 已在本机资源管理器中选中，"
                      + Loc.T("把它拖到下面 —— 采集结论、逐帧采样、写命令的读回值都在这一个文件里，")
                      + Loc.T("正文里的摘要不足以核对 SKU 与偏移。"));
        return sb.ToString();
    }

    /// <summary>
    /// 采集前的确认现在由 <see cref="VendorPrompt"/> 一处负责（原厂门槛 + 会不会写 EC 合成一屏）。
    /// 分家的老写法留在这里只会变成两份文案，迟早走散。
    /// </summary>
    private async Task AdoptAsync(bool probe, int observeSeconds)
    {
        if (_adoptBusy) return;

        // 对话框期间就锁上：连点两次会叠两个遮罩，而后端只跑得了一个采集任务
        // （用户看到的是"我点了两次，只有一次出了结果"）。
        _adoptBusy = true;
        var restore = AdoptHint.Text;

        try
        {
            // ---- 采集前的那一道确认（2026-11-22 合并成一屏）----
            // 2026-12-06 起语义反过来：**先退出原厂**（EC 通道只能有一个主人），
            // 标定完再请用户打开它做引导。所以这里把"退出原厂"这个动作也交给它做。
            var gate = await VendorPrompt.AskAsync(this, probe, () => _api.VendorUi,
                () => Task.Run(() => _api.Post("/api/vendor/stop", new JsonObject())),
                () => Task.Run(() => _api.VendorInstallState),
                // 退两次还被拉回来时才有用：抑制它的开机自启，再退一次。
                // 只改"下次开机不回来"，不代用户卸载 —— 卸载是不可逆的外部动作。
                () => Task.Run(() => _api.Post("/api/app/settings",
                    new JsonObject { ["vendor_block_autostart"] = true })));
            if (gate == VendorGate.Cancel) return;
            if (gate == VendorGate.Blocked)
            {
                // 环境不允许，不是用户点错了：说清下一步，别让他以为采集失败了。
                Toast(Loc.T("原厂控制中心退不掉，采集没开始 —— 先抑制它的开机自启或结束它的进程，再试一次"), false);
                AdoptHint.Text = restore;
                return;
            }

            SetAdoptBusy(true);
            _adoptRestored = false;
            _adoptStopping = false;
            AdoptStopButton.IsEnabled = true;
            AdoptStopButton.Visibility = Visibility.Visible;
            // 上一轮的产物按钮必须先收掉：它们指向的是**上一次**的采集包/档案，
            // 这一轮还在跑的时候点「提交」「重启」等于拿旧结果当新结果用
            // （2026-11-13 用户实测：采集进行中这两颗按钮还能点）。
            AdoptEnableButton.Visibility = Visibility.Collapsed;
            AdoptSubmitButton.Visibility = Visibility.Collapsed;
            AdoptRestartButton.Visibility = Visibility.Collapsed;

            // 采集期间这行只说"要多久、现在可以做什么"；真正的阶段交给下面的分段进度
            // （一行字既当说明又当进度，用户得盯着它变才看得懂自己等到哪了）。
            AdoptState.Text = probe ? Loc.T("采集中（会写两次 EC）") : Loc.T("采集中（只读，不写 EC）");
            // 没装（或只卸载一半）时"中途会提示你打开原厂"是句空头承诺：那一步会被直接跳过。
            var installed = await Task.Run(() => _api.VendorInstallState)
                            == QControl.Core.Devices.VendorPresence.Installed;
            AdoptHint.Text = gate == VendorGate.SkipGuide || !installed
                ? Loc.T("全程约 2 分钟（不引导原厂，只采本机这一段）")
                : Loc.T("全程约 2 分半；中途会提示你打开原厂控制中心，照小窗点几步");
            // 跳过引导（自己点的或这台没装原厂）⇒ 进度条不出现「引导原厂」那一段。
            _adoptGuideExpected = gate != VendorGate.SkipGuide && installed && observeSeconds > 0;
            AdoptProgressBox.Visibility = Visibility.Visible;
            RenderAdoptProgress(1, Loc.T("读机型信息…"));
            StartAdoptPoll();

            var result = await Task.Run(() => _api.Post("/api/app/machine-report", new JsonObject
            {
                ["save"] = true,
                ["adopt"] = true,
                ["probe"] = probe,
                ["observe"] = gate == VendorGate.SkipGuide ? 0 : observeSeconds,
            }));

            if (!result.Ok)
            {
                var why = Text(result.Raw?["error"]);
                Toast(result.Why(why ?? Loc.T("采集失败")), false);
                // 用户在「结束」上主动停了：状态行要如实说"结束了"，不能停在"采集中"
                // （字还亮着他就以为还要等）；作废不写档案这件事后端已经在 error 里说了。
                AdoptState.Text = _adoptStopping ? Loc.T("已结束 · 本轮没写档案") : Loc.T("采集失败");
                AdoptHint.Text = restore;
                AdoptHint.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
                return;
            }

            var text = Text(result.Raw?["text"]) ?? "";
            if (text.Length == 0)
            {
                Toast(Loc.T("采集结果为空，请重启控制中心后再试"), false);
                AdoptHint.Text = restore;
                return;
            }
            _adoptText = text;

            // ---- 本机档案不一定写了：源码目录 / 已有已验证档案时会拒绝覆盖 ----
            var id = Text(result.Raw?["id"]) ?? Loc.T("档案");
            var verified = result.Raw?["layout_verified"]?.GetValue<bool>() == true;
            // 缺省按「写了」：旧后端没有这个键，别把一次成功的采集说成没写
            var written = true;
            if (result.Raw?["profile_written"] is JsonValue pv && pv.TryGetValue<bool>(out var pw))
                written = pw;
            // 采完要定位到**交付包**（logs\adopt-*.json），不是 devices\ 里那份档案：
            // 用户接下来要做的是"把文件发给我们"，发档案过来没有证据、复核不了。
            _adoptPackPath = Text(result.Raw?["pack"]);
            _adoptIssueTitle = Loc.T("[机型适配] ") + (Text(result.Raw?["name"]) ?? id) + Loc.T(" 采集包");
            _adoptIssueBody = IssueBody(result.Raw, probe, verified,
                                        await Task.Run(() => _api.VendorInstallState),
                                        _api.MachineTrusted);

            // 观察被跳过时一定要明说：用户等了引导弹窗却一次没出现，
            // 只说「已生成档案」会让人以为程序没让他操作就自己适配完了。
            // 四种跳过要分开说：原厂没跑（not_running）/ **这台没装原厂**（not_installed，
            // 去哪儿打开都没有）/ **只卸载了一半**（stale_entry，入口还在但 exe 没了）/
            // 用户自己在门槛上选了「跳过引导」。
            var skipped = Text(result.Raw?["observation"]?["skipped"]);
            var skippedKind = Text(result.Raw?["observation"]?["skipped_kind"]);
            var skipNote = skipped is { Length: > 0 }
                ? skippedKind switch
                {
                    "not_installed" => Loc.T("这台机器没装原厂控制中心，引导已跳过"),
                    "stale_entry" => Loc.T("原厂只卸载了一半（入口还在、程序没了），引导已跳过"),
                    _ => Loc.T("原厂控制中心没在运行，引导已跳过"),
                }
                : gate == VendorGate.SkipGuide ? Loc.T("已跳过引导")
                : null;
            Toast(skipNote is not null
                    // 完整采集的写验证照做了，缺的只是"看原厂怎么发命令"那半张纸：
                    // 一律说"只做了读取适配"会把写过的两次 EC 说成没做。
                    ? skipNote + (probe ? Loc.T("（写入验证已做，缺的是档位 / 分区 / 槽位）")
                                        : Loc.T("（这次只做了读取适配）"))
                    : written ? Loc.T($"已生成机型档案 {id}（重启后生效）")
                              : Loc.T("已生成采集包（本机档案没写，原因见报告）"),
                  skipNote is null);
            AdoptState.Text = skipNote is not null ? Loc.T("已采集 · 引导已跳过")
                : written ? Loc.T("已生成 ") + id : Loc.T("已生成采集包");
            var summary = AdoptSummary(result.Raw, probe, verified, written, _api.EcWritesAllowed);
            // 三种跳过（没跑 / 没装 / 只卸载一半）都在 skipNote 里，摘要都该带一句 ——
            // 以前只认"用户自己点的跳过引导"，后端跳过时摘要里一个字都没有。
            if (skipNote is not null) summary += Loc.T(" · 引导跳过");
            AdoptHint.Text = summary;
            AdoptHint.ToolTip = (result.Raw?["missing"] is JsonArray miss && miss.Count > 0)
                ? string.Join("\n", miss.Select(m => Loc.T(Text(m))))
                : null;
            // 没写档案 ⇒ 重启不会改变任何东西，别摆一颗点了没反应的「重启」按钮
            AdoptRestartButton.Visibility = written ? Visibility.Visible : Visibility.Collapsed;
            AdoptSubmitButton.Visibility = _adoptPackPath is { Length: > 0 }
                ? Visibility.Visible
                : Visibility.Collapsed;
            AdoptLocateButton.Visibility = _adoptPackPath is { Length: > 0 }
                ? Visibility.Visible
                : Visibility.Collapsed;

            // 「启用本机」只在"档案真写进去了、而且引导确认过东西"时才摆：
            // 没确认任何能力就摆一颗"启用"，点下去只会打开一个什么都不多的总闸。
            var confirmed = IntOf(result.Raw?["guide"]?["confirmed"]);
            AdoptEnableButton.Visibility = written && confirmed > 0 && !_api.EcWritesAllowed
                ? Visibility.Visible
                : Visibility.Collapsed;

            // 让用户一眼看到刚生成的**报告**（而不是自己去 logs / ProgramData 里翻）
            RevealInExplorer(_adoptPackPath ?? (result.Raw?["files"] is JsonArray l && l.Count > 0
                ? Text(l[0]) : null));
        }
        catch (Exception ex)
        {
            // 异常路径以前什么都不写：提示行停在"正在采集…"，而 finally 已经把按钮放开了。
            // 结果就是"看着在采、其实早挂了"，还能反复再点（现场连点了三次）。
            Toast(Loc.T("采集中断：") + ex.Message, false);
            AdoptHint.Text = restore;
            AdoptHint.ToolTip = null;
            AdoptState.Text = Loc.T("采集失败");
        }
        finally
        {
            StopAdoptPoll();
            HideAdoptProgress();
            _adoptBusy = false;
            _adoptStopping = false;
            AdoptStopButton.IsEnabled = true;
            SetAdoptBusy(false);
        }
    }

    /// <summary>
    /// 采完那一行。只留四件事：**偏移（G16 Pro 标定）** → **写入验没验成** → **引导拿到几项** → **下一步**。
    /// 抓了几条写命令、风扇归属按 G16 Pro 标定，都在报告里 —— 提示行堆满六段，用户就不看了。
    /// </summary>
    private static string AdoptSummary(JsonObject? raw, bool probe, bool layoutVerified, bool profileWritten,
                                       bool writesOn)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(layoutVerified ? Loc.T("偏移按隐星 G16 Pro 标定") : Loc.T("偏移标定缺失（见报告）"));

        // 风扇转速单独报一句：它只在那一步真把风扇拉起来时才认得出（靠变速的形状），
        // 不说这句，用户会以为顺手做的那个动作没派上用场。
        var fans = IntOf(raw?["fan_rpm"]?["count"]);
        if (fans > 0) sb.Append(Loc.T($" · 风扇 {fans} 路"));

        if (!probe) sb.Append(Loc.T(" · 只读（没验写入）"));
        else
        {
            var perf = raw?["writes_verified"]?["perf"] is JsonNode p && p.GetValue<bool>();
            var light = raw?["writes_verified"]?["backlight"] is JsonNode b && b.GetValue<bool>();
            var skip = Text(raw?["probe_skip"]);
            sb.Append(skip is { Length: > 0 } ? Loc.T(" · 写入没验：") + Loc.T(skip)
                : perf && light ? Loc.T(" · 写入读回一致")
                : perf || light ? Loc.T(" · 只有") + (perf ? Loc.T("性能档") : Loc.T("背光")) + Loc.T("读回一致")
                : Loc.T(" · 写入没对上（见报告）"));
        }

        // 观察跑了、但一步都没标 ⇒ 那 150 秒等于白采（性能档 / 背光 / 风扇全没结论）。
        // 这句必须说，否则用户只会看到"已生成档案"，不知道能力表为什么还是空的。
        if (raw?["observation"]?["skipped"] is JsonValue sv && sv.TryGetValue<string>(out var obsSkip)
            && obsSkip.Length > 0)
            sb.Append(Loc.T(" · 引导跳过"));
        else if (raw?["guide"] is JsonObject gv)
        {
            var confirmed = IntOf(gv["confirmed"]);
            sb.Append(confirmed > 0 ? Loc.T($" · 引导 {confirmed}/{IntOf(gv["total"])}")
                                    : Loc.T(" · 引导没拿到能力"));
        }
        else if (raw?["observation"] is not null)
            sb.Append(Loc.T(" · 引导 0/") + QControl.Core.Devices.AdoptGuide.Steps.Count + Loc.T(" 步"));

        sb.Append(profileWritten
            ? writesOn ? Loc.T(" · 重启后生效") : Loc.T(" · 重启后生效（点「启用本机」）")
            : Loc.T(" · 档案没写（见报告）"));
        return sb.ToString();
    }

    private void SetAdoptBusy(bool busy)
    {
        AdoptSaveButton.IsEnabled = !busy;
        AdoptReadonlyButton.IsEnabled = !busy;
        AdoptCopyButton.IsEnabled = !busy && _adoptText is { Length: > 0 };
        // 结果按钮同理：采集进行中一律不可点（它们指向上一轮的产物）
        AdoptSubmitButton.IsEnabled = !busy;
        AdoptLocateButton.IsEnabled = !busy;
        AdoptRestartButton.IsEnabled = !busy;
        AdoptEnableButton.IsEnabled = !busy;
    }

    /// <summary>
    /// 采集期间每 300 ms 把**真实阶段**画成四段进度（后端在同一进程里报"走到第几段"，
    /// 见 <c>LocalApi.AdoptStep / AdoptStage</c>）。
    /// 为什么不是一根百分比条：总时长取决于机器（引导要用户手点），百分比编不出来，
    /// 编出来就是骗人 —— 项目规矩是宁可不显示，只把**段边界**摆出来。
    /// </summary>
    private void StartAdoptPoll()
    {
        if (!IsLoaded) return;      // 页面卸载后不许回读把计时器重新点着
        StopAdoptPoll();
        _adoptPoll = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        _adoptPoll.Tick += (_, _) =>
        {
            // 后端还没报第一段（刚点下按钮的头几百毫秒）就先亮第 1 格，别让进度条空着
            var step = Math.Max(1, _api.AdoptStep);
            var stage = Loc.T(_api.AdoptStage);   // 后端阶段文本可能是中文，按当前界面语言翻
            var warn = false;

            var gv = _api.GuideView;
            // 引导走完时给一句明确的话，别让文字停在"照小窗做"
            if (gv?["finished"] is JsonValue fv && fv.TryGetValue<bool>(out var done) && done)
            {
                stage = Loc.T("步骤做完了，接着验证写入…");
                RenderAdoptProgress(step, stage);
                return;
            }

            // 观察是**固定窗口**：到点没标的步骤按"没做到"收尾。最后 15 秒必须在主界面上
            // 也说一遍（小窗可能被原厂窗口压住），并告诉他唯一的挽回办法是那颗「再等 60 秒」。
            var remaining = IntOf(gv?["remaining"]);
            if (gv?["phase"] is JsonValue pv && pv.TryGetValue<string>(out var phase)
                && phase == "observe" && remaining is > 0 and <= 15)
            {
                stage = Loc.T($"还剩 {remaining} 秒 —— 没点的按「没做到」算，要延长就点小窗「再等 60 秒」");
                warn = true;
            }

            RenderAdoptProgress(step, stage, warn);
        };
        _adoptPoll.Start();
    }

    /// <summary>
    /// 画四段进度。<paramref name="step"/> 是**后端报的第几段**（1..5），不是算出来的。
    /// 已走过的段压暗铺实色、当前段脉动、还没到的段保持轨道色 —— 一眼就能看出"走到哪、还剩几段"。
    /// </summary>
    private void RenderAdoptProgress(int step, string? stage, bool warn = false)
    {
        if (_adoptSegs.Length == 0) return;

        // 所有调用方传来的阶段文本都可能是后端中文原值（EcTimingProbe 等），统一在这里翻
        stage = Loc.T(stage);
        var names = (_adoptGuideExpected ? QControl.App.MachineAdopt.StepNames : NoGuideStepNames)
            .Select(Loc.T).ToArray();
        // 跳过引导时后端的第 3 步不存在（步号 1/2/4 映射到展示 1/2/3）
        var shownStep = _adoptGuideExpected ? step : Math.Min(step, names.Length);
        var segs = _adoptGuideExpected
            ? _adoptSegs
            : new[] { _adoptSegs[0], _adoptSegs[1], _adoptSegs[3] };

        // 段数跟着这一轮真的会走的步骤变（跳过引导时没有「引导原厂」那一段）
        if (AdoptSegGrid.ColumnDefinitions.Count != segs.Length)
        {
            AdoptSegGrid.ColumnDefinitions.Clear();
            for (var c = 0; c < segs.Length; c++)
                AdoptSegGrid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(1, GridUnitType.Star),
                });
        }
        foreach (var s in _adoptSegs) s.Visibility = Visibility.Collapsed;
        for (var i = 0; i < segs.Length; i++)
        {
            segs[i].Visibility = Visibility.Visible;
            Grid.SetColumn(segs[i], i);
            segs[i].Margin = new Thickness(0, 0, i == segs.Length - 1 ? 0 : 3, 0);
        }

        for (var i = 0; i < segs.Length; i++)
        {
            var seg = segs[i];
            var n = i + 1;

            // ⚠️ 只在"当前段变了"时才清动画。这段进度每 300ms 轮询重画一次，
            //    旧写法每拍 `BeginAnimation(null)` + 新建 720ms `Forever` 动画 ⇒
            //    呼吸被每 300ms 掐断，看到的是 1↔0.85 闪跳（"当前段一直在闪"），
            //    还每秒白建三条动画时钟。
            var keepPulse = n == shownStep && _pulseStep == shownStep;
            if (!keepPulse)
            {
                seg.BeginAnimation(OpacityProperty, null);   // 清掉上一帧的脉动
                seg.Opacity = 1;
            }

            if (n < shownStep)
            {
                seg.SetResourceReference(Border.BackgroundProperty, "AccBrush");
                seg.Opacity = 0.5;                      // 走完的段：压暗，别和"正在做"抢眼
            }
            else if (n == shownStep)
            {
                seg.SetResourceReference(Border.BackgroundProperty, "AccBrush");
                // 脉动只在 0.85~1：当前格必须始终比"已完成"(0.5) 亮一档，
                // 否则慢一拍的时刻看起来就是两段一样的深蓝，分不清走到哪
                if (!keepPulse)
                    seg.BeginAnimation(OpacityProperty,
                        new DoubleAnimation(0.85, 1, TimeSpan.FromMilliseconds(720))
                        {
                            AutoReverse = true,
                            RepeatBehavior = RepeatBehavior.Forever,
                        });
            }
            else
            {
                seg.SetResourceReference(Border.BackgroundProperty, "LineBrush");
            }
        }

        _pulseStep = shownStep;
        var head = shownStep >= 1 && shownStep <= names.Length ? $"{shownStep}/{names.Length} {names[shownStep - 1]}" : "";
        // 引导那一段（第 3 段）把阶段文本挪到下面那行显眼的提示里（它带「还剩 N 秒」倒计时），
        // 进度行只留"3/4 引导原厂"—— 否则同一句倒计时会在两行里各显示一遍。
        var guideStage = _adoptGuideExpected && shownStep == 3;
        var stageGoesToHint = guideStage && stage is { Length: > 0 };
        AdoptProgressText.Visibility = Visibility.Visible;
        AdoptProgressText.Text = stageGoesToHint
            ? head
            : stage is { Length: > 0 }
                ? head.Length > 0 ? head + " · " + stage : stage
                : head;
        AdoptProgressText.SetResourceReference(TextBlock.ForegroundProperty, warn ? "WarnBrush" : "DimBrush");

        // 第 3 段在等用户打开原厂：那一步的提示必须显眼（2026-12-06）。
        // 之前只写在进度行里，用户盯着进度条以为程序卡了 —— 而它正等着他去开原厂。
        // 提示行直接念后端交来的阶段文本：它自带「还剩 N 秒」倒计时（每半秒刷新），
        // 不用在这里解析字符串，也不会出现两行数字对不上。
        // ⚠️ 用户已经按了「结束」就不再改这行：否则"正在结束"会被改回"请打开原厂"。
        if (guideStage && !_adoptStopping)
        {
            AdoptHint.Text = stageGoesToHint
                ? stage!.TrimEnd('…')
                : Loc.T("现在请打开原厂控制中心，打开后自动继续");
            AdoptHint.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
        }

        // 标定阶段（1~2 段）原厂本该是关的：被计划任务/服务拉回来就当场给一颗按钮退掉。
        // 第 3 段反过来要它在跑，所以那时不显示。
        AdoptVendorButton.Visibility = shownStep is >= 1 and <= 2 && _api.VendorEcRunning
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    /// <summary>采集途中把原厂退掉（标定阶段它本不该在跑）。</summary>
    private async void AdoptVendorButton_Click(object sender, RoutedEventArgs e)
    {
        AdoptVendorButton.IsEnabled = false;
        try
        {
            var r = await Task.Run(() => _api.Post("/api/vendor/stop", new JsonObject()));
            Toast(r.Ok ? Loc.T("已退出原厂软件，采集继续") : r.Why(Loc.T("退出原厂软件失败")), r.Ok);
        }
        finally
        {
            AdoptVendorButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 「结束」：提前结束这次采集（与小窗那颗同名同义，**任何阶段**都能按）。
    ///
    /// 只置一个标志 —— 后端在各阶段边界检查它：采样 / 写验证各自会在
    /// 当前这一小步收尾时停；第 4 段（引导原厂）等同于"观察到此为止"，
    /// 已经抓到的写帧照常进档案。前 3 段停下则本轮作废（不写半份档案）。
    /// 这里不做乐观隐藏：真停下之后由 <see cref="AdoptAsync"/> 的收尾统一收进度区。
    /// </summary>
    private void AdoptStop_Click(object sender, RoutedEventArgs e)
    {
        if (!_adoptBusy || _adoptStopping) return;
        _adoptStopping = true;
        AdoptStopButton.IsEnabled = false;
        _api.RequestObserveStop();
        AdoptHint.Text = Loc.T("正在结束：这一段收尾后就停");
        AdoptHint.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
    }

    /// <summary>采集结束（成功/失败）把进度区收掉：那些格子只属于"正在采"这一刻。</summary>
    private void HideAdoptProgress()
    {
        foreach (var seg in _adoptSegs)
        {
            seg.BeginAnimation(OpacityProperty, null);
            seg.Opacity = 1;
        }
        _pulseStep = -1;
        {
            AdoptProgressText.Visibility = Visibility.Collapsed;
            AdoptSegGrid.ColumnDefinitions.Clear();
            for (var i = 0; i < _adoptSegs.Length; i++)
            {
                AdoptSegGrid.ColumnDefinitions.Add(new ColumnDefinition());
                var part = _adoptSegs[i];
                Grid.SetColumn(part,i);
                part.Margin = new Thickness(0,0,i == _adoptSegs.Length-1 ? 0 : 3,0);
                part.Visibility = Visibility.Visible;
                part.SetResourceReference(Border.BackgroundProperty,"LineHoverBrush");
            }
        }
        AdoptVendorButton.Visibility = Visibility.Collapsed;
        // 「结束」在操作行里（不在进度区）：进度区一收就得单独把它收掉，
        // 否则采集结束后这儿还留着一颗点了没反应的「结束」。
        AdoptStopButton.Visibility = Visibility.Collapsed;
        AdoptStopButton.IsEnabled = true;
        // 第 4 段把提示染成了警告色：收进度区时一并还原，否则下一次采集开始前
        // 那行字一直是橙的（用户会以为又出事了）。
        AdoptHint.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
    }

    private void StopAdoptPoll()
    {
        _adoptPoll?.Stop();
        _adoptPoll = null;
    }

    /// <summary>
    /// 「重启生效」：真的按新档案重启控制中心。
    ///
    /// 为什么要重启而不是热切换：当前 Device 已经被 EcHal / FanCurveEngine / HotkeyService
    /// 一路持有（GmWmi 也是照它的 spec 建的），换档案等于重建整条链。那件事在用户点按钮的
    /// 那一刻做，出问题就是"点了下按钮，风扇曲线没了" —— 不如老老实实换一个进程。
    ///
    /// 走的是既有的「零 UAC 任务代启」（`UiElevate`）：新进程会请本进程退出再接管端口，
    /// 本进程**不要**自己抢着退，否则会暴露"新进程还没绑上端口"的空窗。
    /// </summary>
    private async void AdoptRestart_Click(object sender, RoutedEventArgs e)
    {
        var ok = await UiDialog.ConfirmAsync(
            this,
            Loc.T("重启控制中心？"),
            Loc.T("新档案只在启动时读取：重启后这台机器才会按它显示温度与转速。")
            + Loc.T("重启期间风扇曲线会短暂交回 EC 自动控制（约 1 秒），窗口会自动回来。"),
            okText: Loc.T("重启"));
        if (!ok) return;

        var result = UiElevate.RestartElevated("about");
        switch (result.Status)
        {
            case QControl.Hal.Sys.ElevateStatus.Started:
                Toast(Loc.T("正在重启：窗口会自动回来"), true);
                break;

            case QControl.Hal.Sys.ElevateStatus.Cancelled:
                Toast(Loc.T("已取消（UAC 上点了「否」）"), false);
                break;

            default:
                Toast(Loc.T("重启失败：") + (result.Detail ?? Loc.T("原因未知")), false);
                break;
        }
    }

    /// <summary>「定位采集包」：重新在资源管理器中选中本机最近一次采集包。</summary>
    private void AdoptLocate_Click(object sender, RoutedEventArgs e)
    {
        if (_adoptPackPath is { Length: > 0 } && File.Exists(_adoptPackPath))
            RevealInExplorer(_adoptPackPath);
        else
            Toast(Loc.T("找不到采集包文件，请重新采集一次"), false);
    }

    private bool IsIdleAdoptState()
    {
        var cur = AdoptState.Text;
        return cur == Loc.T("待采集")
               || cur == Loc.TranslateIn(UiLanguage.En, "待采集")
               || cur == Loc.TranslateIn(UiLanguage.Zh, "待采集");
    }

    /// <summary>取日志目录里最新一份采集包（.json 才是交付物，.txt 只是人读版）。</summary>
    internal static string? NewestPack(string dir, IEnumerable<string>? names)
    {
        IEnumerable<string> files = names is not null
            ? names.Where(n => n.StartsWith("adopt-", StringComparison.OrdinalIgnoreCase)
                               && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                   .Select(n => Path.Combine(dir, n))
            : Directory.EnumerateFiles(dir, "adopt-*.json");
        try
        {
            return files.Where(File.Exists)
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .ThenByDescending(f => f, StringComparer.OrdinalIgnoreCase)
                        .FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>
    /// 把落盘的采集包还原成提交页读的字段形状（与 MachineAdopt 的 outObj 对应字段同义）。
    /// 包里本来就有 profile_draft / samples / write_test / fan_rpm / hardware_answers，
    /// 不必再采一次就能重建提交正文。
    /// </summary>
    internal static JsonObject AdoptResponseFromPack(JsonObject pack)
    {
        var draft = pack["profile_draft"] as JsonObject;
        var wt = pack["write_test"] as JsonObject;
        return new JsonObject
        {
            ["name"] = draft?["name"]?.DeepClone(),
            ["samples"] = (pack["samples"] as JsonArray)?.Count ?? 0,
            ["layout_verified"] = draft?["ec"]?["layout_verified"]?.DeepClone(),
            ["probe"] = Text(wt?["mode"]) ?? "manual",
            ["probe_skip"] = wt?["skip"]?.DeepClone(),
            ["writes_verified"] = new JsonObject
            {
                ["perf"] = wt?["perf"]?["effective"]?.DeepClone() ?? false,
                ["backlight"] = wt?["backlight"]?["effective"]?.DeepClone() ?? false,
            },
            ["fan_rpm"] = pack["fan_rpm"]?.DeepClone(),
            ["hardware_answers"] = pack["hardware_answers"]?.DeepClone(),
        };
    }

    /// <summary>
    /// 采集包已不在磁盘上（内部清理 / 手动删掉）：把提交、定位、复制全文入口一起收掉，
    /// 状态回到「待采集」，避免按钮指向不存在的文件。
    /// </summary>
    private void ClearAdoptPackState(string? hint = null)
    {
        var wasRestored = _adoptRestored;
        _adoptPackPath = null;
        _adoptText = null;
        _adoptIssueTitle = null;
        _adoptIssueBody = null;
        _adoptRestored = false;
        _adoptRestoredName = null;
        AdoptSubmitButton.Visibility = Visibility.Collapsed;
        AdoptLocateButton.Visibility = Visibility.Collapsed;
        AdoptCopyButton.IsEnabled = false;
        AdoptHint.ToolTip = null;
        if (wasRestored || hint is not null)
        {
            if (wasRestored) AdoptState.Text = Loc.T("待采集");
            AdoptHint.Text = hint ?? Loc.TKey("X0087");
            AdoptHint.SetResourceReference(TextBlock.ForegroundProperty, "DimBrush");
        }
    }

    /// <summary>
    /// 按日志目录现状对齐采集包入口：有包就恢复，包被清掉/删掉就收掉按钮。
    /// </summary>
    private void SyncAdoptPack(LogUsageDto? u)
    {
        if (_adoptBusy) return;
        var dir = u?.Ok == true ? u.Dir : null;
        var newest = !string.IsNullOrWhiteSpace(dir) ? NewestPack(dir!, u!.PackNames) : null;

        if (_adoptRestored
            && (newest is null || !string.Equals(newest, _adoptPackPath, StringComparison.OrdinalIgnoreCase)))
            ClearAdoptPackState();
        else if (!_adoptRestored && _adoptPackPath is { Length: > 0 } && !File.Exists(_adoptPackPath))
            ClearAdoptPackState();

        RestoreAdoptPack(u);
    }

    /// <summary>
    /// 退出 / 重启后把磁盘上最近一份采集包找回来。
    ///
    /// 以前采集结果只存在 AboutView 的实例字段里，程序一退出就退回「待采集」，
    /// 「提交采集包」按钮也跟着消失 —— 用户明明采完了却交不出去，还不知道文件在哪。
    /// 采集包本身一直躺在 logs\ 里（不在日志清理范围内），这里按它重建提交入口，
    /// 并给出「定位采集包」按钮；不重采、不碰 EC、不改任何档案。
    /// </summary>
    private void RestoreAdoptPack(LogUsageDto? u)
    {
        if (_adoptBusy || _adoptPackPath is not null || !IsIdleAdoptState()) return;
        var dir = u?.Dir;
        if (string.IsNullOrWhiteSpace(dir)) return;
        var packPath = NewestPack(dir, u?.PackNames);
        if (packPath is null) return;

        Offload<(string PackPath, string? Text, JsonObject Response, QControl.Core.Devices.VendorPresence Presence)?>(() =>
        {
            try
            {
                if (JsonNode.Parse(File.ReadAllText(packPath)) is not JsonObject pack) return null;
                var txt = Path.ChangeExtension(packPath, ".txt");
                var text = File.Exists(txt) ? File.ReadAllText(txt) : null;
                return (PackPath: packPath, Text: text, Response: AdoptResponseFromPack(pack),
                        Presence: _api.VendorInstallState);
            }
            catch { return null; }
        }, data =>
        {
            if (data is null || _adoptBusy || _adoptPackPath is not null || !IsIdleAdoptState()) return;
            ApplyRestoredPack(data.Value.PackPath, data.Value.Text, data.Value.Response, data.Value.Presence);
        });
    }

    private void ApplyRestoredPack(string packPath, string? text, JsonObject response,
                                   QControl.Core.Devices.VendorPresence presence)
    {
        _adoptPackPath = packPath;
        _adoptText = text;
        _adoptRestored = true;
        _adoptRestoredName = Path.GetFileName(packPath);
        var name = Text(response["name"]);
        _adoptIssueTitle = Loc.T("[机型适配] ")
            + (name is { Length: > 0 } ? name : Path.GetFileNameWithoutExtension(packPath))
            + Loc.T(" 采集包");
        var probe = Text(response["probe"]) != "readonly";
        var layoutVerified = response["layout_verified"] is JsonValue lv
                             && lv.TryGetValue<bool>(out var v) && v;
        _adoptIssueBody = IssueBody(response, probe, layoutVerified, presence, _api.MachineTrusted);
        RenderRestoredAdoptState();
    }

    private void RenderRestoredAdoptState()
    {
        if (_adoptPackPath is null || _adoptRestoredName is null) return;
        AdoptState.Text = Loc.T("已找到上次采集包");
        var at = File.GetLastWriteTime(_adoptPackPath).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        AdoptHint.Text = Loc.T("上次采集：") + _adoptRestoredName + $" ({at})"
                         + Loc.T("；可直接提交或定位文件，重新采集会生成新包");
        AdoptHint.ToolTip = _adoptPackPath;
        AdoptSubmitButton.Visibility = Visibility.Visible;
        AdoptLocateButton.Visibility = Visibility.Visible;
        AdoptCopyButton.IsEnabled = _adoptText is { Length: > 0 };
    }

    /// <summary>在资源管理器里选中刚导出那份文件（打开目录 ≠ 让人一眼看到文件）。</summary>
    private void RevealInExplorer(string? path)
    {
        if (string.IsNullOrEmpty(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\""));
        }
        catch
        {
            // 打不开资源管理器不影响导出本身，文件已经在磁盘上了
        }
    }

    /// <summary>
    /// 卡头 tag 与说明文案。
    ///
    /// ⚠️ 判据是**本机**是否可信（`MachineTrusted`），不是档案的 `verified`（2026-12-09）：
    ///    档案 verified 只说明"这份档案在作者机器上标定过"，本机型号没命中 `calibrated_for` 时
    ///    EC 一个字节都不发（顶栏胶囊写着「未适配机型 · EC 已停用」）。以前这里按 verified 画，
    ///    于是同一台机器上出现"关于页说本机已标定、胶囊说未适配"——两个界面互相打脸。
    ///    三种状态分开说，别把"档案验过但本机没命中"混成"已适配"或"完全没适配"。
    /// </summary>
    /// <param name="odm">综合模具厂判定（SMBIOS 整机厂 + 显卡 ODM）。只用于提示：
    /// 明确不是广达时说明本机模具与本程序的支持范围；识别不出（Unknown）时不下结论，
    /// 仍按普通"未适配"处理 —— 宁可不提，也不能把广达机误说成别的模具。</param>
    private void RenderAdopt(bool trusted, bool verified, QControl.Core.Devices.MachineOdmInfo odm)
    {
        RefreshCaptureLanguage();
        AdoptTagBox.Style = (Style)FindResource(trusted ? "CardTag" : "CardTagWarn");
        AdoptTag.Style = (Style)FindResource(trusted ? "CardTagText" : "CardTagTextWarn");
        {
            ConsoleLayout.SetStatus(AdoptTagBox,AdoptTag,trusted);
            var unsupported = !trusted && !verified && odm.IsNonQuanta;
            AdoptTag.Text = trusted ? Loc.T("已验证") : unsupported ? Loc.T("不支持") : Loc.T("未适配");
            AdoptDesc.Text = trusted ? Loc.T("本机已标定，可采集报告用于对照。")
                : unsupported ? Loc.T($"{odm.Name} 模具不支持适配，无需采集。EC 已停用。")
                : Loc.T("EC 已停用。采集后启用本机档案，重启生效。");
        }
    }
}
