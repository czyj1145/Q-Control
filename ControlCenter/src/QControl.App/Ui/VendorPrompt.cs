using System.Windows;
using QControl.Core.Devices;

namespace QControl.App.Ui;

/// <summary>用户在「采集前先打开原厂」那道门槛上的选择。</summary>
internal enum VendorGate
{
    /// <summary>照引导采（原厂界面已就绪，或者程序状态读不到、不拦）。</summary>
    Guide,

    /// <summary>用户明确选了跳过引导：观察窗口传 0，只采本机这一半。</summary>
    SkipGuide,

    /// <summary>这次不采了。</summary>
    Cancel,

    /// <summary>
    /// 原厂退不掉（守护进程被计划任务 / 服务反复拉回来），采集没法独占 EC。
    ///
    /// 与 <see cref="Cancel"/> 分开：那是"用户不想采了"，这是"环境不允许采" ——
    /// 调用方要说清下一步（抑制开机自启 / 结束进程），不能让用户以为是自己点错了。
    /// </summary>
    Blocked,
}

/// <summary>
/// 「一键采集 / 只读采集」开始前的**唯一一道确认框**。
///
/// <para>
/// ⚠️ 2026-12-06 起语义**反过来了**：以前是"先打开原厂"，现在是"先退出原厂"。
/// 原因是 EC 通道只能有一个主人 —— 原厂一在跑，我们就整个让出去（`EcContention`，
/// 读也不发）。而采集的前半段（读机型 / 多帧采样 / 写验证 / 加负载 / 时序自检）
/// 全要读写 EC，所以必须先独占；标定完再请用户打开原厂，抓它真实下发的写命令
/// （那一段只用 PeekBuffer 读共享缓冲区，不抢通道，见 MachineAdopt 的 3.9 段）。
/// </para>
///
/// <para>
/// 为什么还要弹：用户点「一键采集」时并不知道接下来会发生什么 ——
/// 会写两次 EC、会热会响、会先把他正在用的原厂控制中心退掉、中途还要他再打开一次。
/// 这些一次说清；"会写 EC"与"要退出原厂"合成一屏，分两屏连着弹才是真烦。
/// </para>
/// </summary>
internal static class VendorPrompt
{
    /// <param name="writes">这一轮会不会写 EC（完整采集 = true，只读采集 = false）。</param>
    /// <param name="probe">取一次原厂界面状态。每次判定/复核都现问，不用缓存。</param>
    /// <param name="quit">把原厂退掉（`POST /api/vendor/stop`）。为 null 时不做这件事（截图/自测）。</param>
    /// <param name="installed">
    /// 这台机器上原厂的存在形态（`AppState.VendorInstallState`）。null = 读不到，按"装了"处理。
    /// 卸载了原厂（或只卸载了一半）的机器上不该承诺"标定完提示你打开原厂"—— 那一步走不了。
    /// 返回值是 Task：查询走计划任务 COM，调用方负责放到后台线程，别卡住 UI。
    /// </param>
    /// <param name="suppress">
    /// 抑制原厂**开机自启**（`POST /api/app/settings { vendor_block_autostart: true }`）。
    /// 退不掉时唯一的出路：守护进程是被计划任务 / 服务拉回来的，不掐掉自启，
    /// "退出→900ms→又被拉起"会一直循环。为 null 时退两次就返回 <see cref="VendorGate.Blocked"/>。
    /// </param>
    public static async Task<VendorGate> AskAsync(FrameworkElement ctx, bool writes,
                                                  Func<VendorUiState> probe, Func<Task>? quit = null,
                                                  Func<Task<VendorPresence>>? installed = null,
                                                  Func<Task>? suppress = null)
    {
        var retry = "";
        // ⚠️ 这里必须有次数上限（2026-12-09）：原厂守护进程被计划任务/服务拉回来时，
        //    "退出 → 900 ms → 还在 → 再弹同一个框"会无限重复 —— 用户点几次都回到原点，
        //    表现就是"点了采集一直没动静"。退两次还在，就换成"掐自启"这条真正有出路的路。
        var quitTries = 0;
        while (true)
        {
            var state = probe();
            // 每次现问：用户可能就在对话框前面把原厂卸了 / 装了 / 清了残留。
            // 存在形态要现查，但它走计划任务 COM（TaskScheduler.QueryTarget）——
            // 让调用方在后台线程算，UI 线程只 await，别让 COM 卡顿把采集页冻住。
            var presence = installed is null ? VendorPresence.Installed : await installed();
            var picked = await ShowAsync(ctx, state, writes, retry, presence);

            if (picked is null or "cancel") return VendorGate.Cancel;
            var gate = picked == "skip" ? VendorGate.SkipGuide : VendorGate.Guide;

            // 本来就没在跑（或读不到状态）：直接开
            if (state is VendorUiState.NotRunning or VendorUiState.Unknown) return gate;

            // 还在跑 ⇒ 先退出去。退完再探一次：`sc stop` / TerminateProcess 都要一点时间，
            // 不能"点了就假设它没了"—— 真没退掉的话采集一开就被闸门挡回来。
            if (quit is null) return gate;
            try { await quit(); } catch { /* 失败交给下面的复核说话 */ }
            await Task.Delay(900);
            if (probe() is VendorUiState.NotRunning or VendorUiState.Unknown) return gate;

            quitTries++;
            if (quitTries >= 2)
            {
                // 两次都拉回来 ⇒ 再点"退出并开始采集"只是重复同一轮。
                if (suppress is null) return VendorGate.Blocked;

                var choice = await ShowStuckAsync(ctx);
                if (choice != "suppress") return VendorGate.Cancel;

                try { await suppress(); } catch { /* 失败交给下面复核说话 */ }
                // 抑制只改"下次开机不回来"，当前这个进程还在跑 ⇒ 再退一次。
                try { await quit(); } catch { /* 同上 */ }
                await Task.Delay(1200);
                return probe() is VendorUiState.NotRunning or VendorUiState.Unknown
                    ? gate
                    : VendorGate.Blocked;
            }

            retry = Loc.T("原厂还在运行。\n\n")
                    + Loc.T("可能是它的守护进程被计划任务/服务拉回来了 —— 到设置 ›「原厂软件」里")
                    + Loc.T("点「立即退出」，或先「抑制原厂开机自启」再试。\n\n");
        }
    }

    /// <summary>
    /// 退两次都被拉回来时的那一屏：不再给"再试一次"，只给"掐自启"和"算了"。
    ///
    /// 单拎出来是为了 `--ui-dialog vendor-stuck` 能拍**同一份文案**（与 <see cref="ShowAsync"/> 同一条规矩）。
    /// </summary>
    internal static Task<string?> ShowStuckAsync(FrameworkElement ctx)
        => UiDialog.ChooseAsync(ctx,
            Loc.T("原厂控制中心退不掉"),
            Loc.T("它的守护进程被计划任务或服务反复拉回来，而采集必须独占 EC 通道")
            + Loc.T("（两边同时访问会把对方的命令顶掉，严重时 EC 卡在半条命令上）。\n\n")
            + Loc.T("「抑制原厂开机自启」只会让它下次开机不自动回来，当前这个进程可能还在跑 —— ")
            + Loc.T("所以抑制后还会再退一次。\n\n")
            + Loc.T("抑制后它仍然回来，说明是服务而不是计划任务在拉：到任务管理器结束它，")
            + Loc.T("或用 Windows「设置 › 应用」把原厂控制中心卸掉，再回来采集。"),
            [
                ("suppress", Loc.T("抑制开机自启并重试"), true, false),
                ("cancel", Loc.T("取消采集"), false, false),
            ]);

    /// <summary>
    /// 把对话框摆出来，返回选中的 key（`start` / `skip` / `cancel`）。
    /// 单拎出来是为了 `--ui-dialog vendor-*` 能拍**同一份文案** —— 截图专用的副本迟早走散。
    /// </summary>
    internal static Task<string?> ShowAsync(FrameworkElement ctx, VendorUiState state, bool writes,
                                            string retry = "",
                                            VendorPresence presence = VendorPresence.Installed)
    {
        var running = state is VendorUiState.WindowReady or VendorUiState.NoWindow;

        var title = state switch
        {
            VendorUiState.WindowReady => Loc.T("先退出原厂控制中心"),
            VendorUiState.NoWindow => Loc.T("原厂在后台，采集前要先退出它"),
            _ => writes ? Loc.T("开始采集？") : Loc.T("开始只读采集？"),
        };
        // 只读采集也要先说"退出"（它同样要独占 EC 才读得准），按钮上的"只读"不能丢：
        // 两个入口并排摆着，用户点的是哪一颗，框里就该写哪一颗的名字。
        var okText = running
            ? writes ? Loc.T("退出并开始采集") : Loc.T("退出并开始只读采集")
            : writes ? Loc.T("开始采集") : Loc.T("开始只读采集");

        // "跳过引导"是给"能引导"的机器准备的选择：原厂此刻在跑（绿色版也算 —— 进程在不在
        // 与装没装是两回事），或者装了没起 —— 两种都有得跳。只有"没装 / 只卸载一半"才没有可跳的东西。
        var present = running || presence == VendorPresence.Installed;
        var body = VendorPart(state, presence);
        // 跳过引导的代价照旧说清：那颗按钮就在下面，别让它显得没成本。
        // 没装 / 只卸载一半时整段引导本来就走不了，这句（"跳过也能采完"）没有可跳的东西。
        if (present)
            body += Loc.T("\n\n跳过引导也能采完，但性能档 / 背光 / 风扇只能靠猜。");
        body += "\n\n" + (writes ? WritePart : ReadOnlyPart);

        // "跳过引导"是给装了原厂的人准备的选择；没装的机器没有可跳的东西，摆出来只会多一屏疑问。
        IReadOnlyList<(string Key, string Label, bool Primary, bool Danger)> buttons = present
            ?
            [
                ("start", okText, true, false),
                ("skip", Loc.T("跳过引导"), false, false),
                ("cancel", Loc.T("取消采集"), false, false),
            ]
            :
            [
                ("start", okText, true, false),
                ("cancel", Loc.T("取消采集"), false, false),
            ];

        return UiDialog.ChooseAsync(ctx, title, retry + body, buttons);
    }

    /// <summary>原厂那一段（三种进程状态 × 装没装 / 是否残留，各一句）。</summary>
    private static string VendorPart(VendorUiState state, VendorPresence presence) => state switch
    {
        // 卸载没删干净（入口还在、exe 没了）：别让用户去设置页找那个"还在"的原厂。
        VendorUiState.NotRunning when presence == VendorPresence.Stale =>
            VendorGuidePlan.StaleNote + "。\n\n"
            + Loc.T("所以采集不会提示你打开原厂（那两条残留入口拉不起任何东西），")
            + Loc.T("采完仍是一份可用档案（读数、写入验证、风扇归属按 G16 Pro 标定）。"),

        // 没装 ⇒ 采集会跳过引导：别承诺一个用户完不成的动作，直接把少哪三项说清。
        VendorUiState.NotRunning when presence == VendorPresence.Absent =>
            VendorGuidePlan.NotInstalledNote + "。\n\n"
            + Loc.T("所以采集不会提示你打开原厂，采完仍是一份可用档案（读数、写入验证、风扇归属按 G16 Pro 标定）。"),

        VendorUiState.NotRunning =>
            Loc.T("采集要先独占 EC 做偏移标定（约 1 分钟，这期间原厂不能同时访问）。\n\n")
            + Loc.T("标定结束后程序会提示你打开原厂控制中心，照小窗点几步，抓它真实下发的写命令。"),

        VendorUiState.NoWindow =>
            Loc.T("原厂的后台进程（Daemon）正在跑，它和我们抢同一条 EC 通道 —— 采集会先把它退掉。\n\n")
            + Loc.T("标定完会提示你重新打开原厂界面做引导（这一步抓的是它的写命令，不是我们的）。"),

        _ => Loc.T("原厂界面正开着。采集会先把它退掉：两者共用同一条 EC 通道，同时访问会把对方的命令顶掉，")
             + Loc.T("严重时 EC 卡在半条命令上（关机/重启只能长按电源键）。\n\n")
             + Loc.T("标定完会提示你重新打开它做引导 —— 那时候它才是主角。"),
    };

    /// <summary>完整采集那一段：写什么、写几次、会响会热，一次说清（"可能修改设置"等于没说）。</summary>
    private static string WritePart =>
        Loc.T("会写两次 EC：性能档、背光，各读回后恢复（约 15 秒，不碰风扇）。")
        + Loc.T("只想读就取消，改点「只读采集」。");

    /// <summary>只读采集那一段：不写、但照样花时间。</summary>
    /// <remarks>
    /// ⚠️ "不写"有一处例外必须说清：采集前会先把自定义风扇交回固件（`Stop(release:true)`，
    ///    那一次是写 UFA=0），否则整段采样看到的转速全是我们自己的曲线写出来的。
    ///    不写这句，用户开着曲线来采、回头在采集包里看到一条写记录，会觉得被忽悠了。
    /// </remarks>
    private static string ReadOnlyPart =>
        Loc.T("全程不写 EC：只读数据、只抓原厂下发的写命令（唯一例外：你开着自定义风扇时，")
        + Loc.T("采集前会先把它交回固件，那一次是写）。");
}
