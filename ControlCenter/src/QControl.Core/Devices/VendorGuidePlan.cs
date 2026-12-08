namespace QControl.Core.Devices;

/// <summary>
/// 机器上原厂控制中心的"存在形态" —— 判据只看它自己的两个自启入口，不看进程。
/// </summary>
public enum VendorPresence
{
    /// <summary>两个自启入口都没有：这台机器没装过原厂（或卸载得很干净）。</summary>
    Absent,

    /// <summary>至少一个入口还活着（目标程序文件在，或路径读不到 —— 按"活着"算）。</summary>
    Installed,

    /// <summary>
    /// 入口还在、**目标程序文件已经不在了**：卸载没删干净。
    /// </summary>
    /// <remarks>
    /// 这是卸载原厂最常见的收尾状态：文件被删了，计划任务 `<c>\ControlCenter\ControlCenter</c>`
    /// 或服务 `hkosdservice` 的注册项没被清掉。它们在系统里"存在"，但**永远拉不起任何东西** ——
    /// 拿它当"装了"会让采集对着一个打不开的界面等满 90 秒。
    /// </remarks>
    Stale,
}

/// <summary>「引导原厂」那一段（`MachineAdopt` 3.9）该怎么走。</summary>
public enum VendorGuideStep
{
    /// <summary>原厂已经在跑：不等，直接开始抓它下发的写命令。</summary>
    Observe,

    /// <summary>装了但没在跑：请用户打开，等一段（90 秒）再抓。</summary>
    WaitForUser,

    /// <summary>
    /// 这台机器压根没装原厂控制中心：**不等**，直接跳过。
    /// </summary>
    /// <remarks>
    /// 等也没有可等的对象 —— 那一段唯一的作用是抓原厂自己下发的写帧，
    /// 卸载了原厂的机器上永远抓不到。让人对着「请现在打开原厂控制中心」干等 90 秒，
    /// 只会让一次本来能用的采集看起来像卡住了。
    /// </remarks>
    SkipNotInstalled,

    /// <summary>入口还在、程序文件没了（卸载没删干净）：同样不等，但原因要另说一句。</summary>
    SkipStaleEntry,
}

/// <summary>
/// 「要不要等原厂出现」的纯判定 —— 不枚举进程、不碰注册表，只吃几个已经问出来的事实。
///
/// <para>
/// 输入怎么来（都在 `AppState.VendorInstallState`）：计划任务的存在性与它的目标 exe、
/// 服务 `hkosdservice` 的存在性与它的 `ImagePath`，加上一个 `fileExists`（生产传 `File.Exists`，
/// 单测传字典）。「在跑」那一路来自 `VendorEcAlive`。
/// </para>
/// <para>
/// ⚠️ 判「在跑」必须用 `VendorEcAlive` 而不是"有进程"：提示条 OSD 那两只常驻服务
///    不算原厂在跑，把它们算进来，"请打开原厂"这句话永远弹不出来。
/// </para>
/// <para>
/// ⚠️ 判「装了」不能看进程：卸载了原厂的机器上进程当然没有，而"没跑"与"没装"
///    要给出完全不同的动作 —— 前者请用户打开，后者直接跳过并说清缺哪几项结论。
///    抑制自启只改 Enabled / Start、**不删入口**，所以被抑制的机器仍然算「装了」。
/// </para>
/// <para>
/// ⚠️ **宁可多等，不可误跳过**（2026-12-08）：只有"入口存在 **且** 明确读到目标路径
///    **且** 那个文件确实不存在"才算 Stale。路径读不到（`Definition` 需要任务安全描述符，
///    普通权限可能被拒）、路径是相对路径、目标是个不在盘上的网络位置……一律按 Installed。
///    判错的代价不对称：多等 90 秒只是慢；把装着的机器判成残留，会白丢一次引导
///    （档位 / 分区 / 槽位再也拿不到）。
/// </para>
/// </summary>
public static class VendorGuidePlan
{
    public static VendorGuideStep Decide(bool ecAlive, VendorPresence presence)
    {
        // 已经在跑 ⇒ 无论装没装（绿色版 / 手工起的 / 残留的 daemon 又活了）都直接观察：
        // 这一段要的是"它写的帧"，只要有进程在写就有得抓。
        if (ecAlive) return VendorGuideStep.Observe;

        return presence switch
        {
            VendorPresence.Installed => VendorGuideStep.WaitForUser,
            VendorPresence.Stale => VendorGuideStep.SkipStaleEntry,
            _ => VendorGuideStep.SkipNotInstalled,
        };
    }

    /// <summary>把两个入口的事实折成三态（规则见类注释里那条"宁可多等"）。</summary>
    /// <param name="taskExists">计划任务 `\ControlCenter\ControlCenter` 在不在。</param>
    /// <param name="taskTarget">它的第一条动作的 exe 路径；读不到传 null。</param>
    /// <param name="serviceExists">服务 `hkosdservice` 在不在。</param>
    /// <param name="serviceTarget">服务的 `ImagePath`；读不到传 null。</param>
    public static VendorPresence Presence(bool taskExists, string? taskTarget,
                                          bool serviceExists, string? serviceTarget,
                                          Func<string, bool> fileExists)
    {
        var entries = 0;
        var alive = false;

        if (taskExists)
        {
            entries++;
            alive |= EntryAlive(taskTarget, fileExists);
        }

        if (serviceExists)
        {
            entries++;
            alive |= EntryAlive(serviceTarget, fileExists);
        }

        if (entries == 0) return VendorPresence.Absent;
        return alive ? VendorPresence.Installed : VendorPresence.Stale;
    }

    /// <summary>一个入口"还活着"：路径读不到（未知）算活；读到了就看文件在不在。</summary>
    private static bool EntryAlive(string? target, Func<string, bool> fileExists)
    {
        if (CleanExePath(target) is not { } exe) return true;   // 读不到路径 = 不知道 = 按活
        try { return fileExists(exe); }
        catch { return true; }                                  // 查询本身出错也不许判死
    }

    /// <summary>
    /// 把"动作 exe + 工作目录"拼成完整路径 —— 计划任务的动作经常只写文件名
    /// （本机实测 `ControlCenterDaemon.exe` + `WorkingDirectory=C:\Program Files (x86)\NL5\ControlCenter`）。
    ///
    /// <para>
    /// 拼不出来（工作目录为空 / 非法字符）就原样返回 exe，后续由 <see cref="CleanExePath"/>
    /// 判成"不知道"（按活处理）。**不猜** System32 之类的默认目录 —— 猜错就是误判残留。
    /// </para>
    /// </summary>
    public static string? CombinePath(string? exe, string? workDir)
    {
        if (string.IsNullOrWhiteSpace(exe)) return null;
        if (string.IsNullOrWhiteSpace(workDir)) return exe;
        try
        {
            return System.IO.Path.IsPathFullyQualified(exe)
                ? exe
                : System.IO.Path.Combine(workDir, exe);
        }
        catch { return exe; }
    }

    /// <summary>
    /// 从注册表 `ImagePath` / 任务动作里取出可执行文件路径。
    ///
    /// <para>
    /// 三种真实写法都要认（本机与采集包里的样例）：
    /// <c>"C:\Program Files\X\hkosdservice.exe"</c>、
    /// <c>C:\Windows\System32\hkosdservice.exe -k netsvcs</c>、
    /// <c>%SystemRoot%\System32\hkosdservice.exe</c>（环境变量得先展开，否则 `File.Exists` 永远假，
    /// 一台装着的机器会被判成残留）。
    /// </para>
    /// <para>
    /// 取不出**完整路径**就回 null —— 只写文件名的相对路径（计划任务的常见写法）、
    /// 空串、非法字符都算。调用方按"不知道"处理，绝不据此判死。
    /// </para>
    /// </summary>
    public static string? CleanExePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;

        var s = raw.Trim();
        try { s = System.Environment.ExpandEnvironmentVariables(s); }
        catch { /* 展开失败就用原串，后续照样能取出路径 */ }

        if (s.StartsWith('"'))
        {
            var end = s.IndexOf('"', 1);
            return end > 1 ? FullyQualified(s[1..end].Trim()) : null;
        }

        // 没引号：截到 ".exe" 为止（路径里带空格时这是唯一的边界 —— 参数从空格开始）
        var exe = s.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        if (exe > 0) return FullyQualified(s[..(exe + 4)].Trim());

        var sp = s.IndexOf(' ');
        return FullyQualified(((sp > 0 ? s[..sp] : s).Trim()));
    }

    /// <summary>
    /// 只有**完整路径**才能拿去判"文件在不在"。
    ///
    /// <para>
    /// ⚠️ 计划任务的动作经常只写文件名（本机实测就是 `ControlCenterDaemon.exe` + `/1` +
    ///    `WorkingDirectory=C:\Program Files (x86)\NL5\ControlCenter`）：拿它直接 `File.Exists`
    ///    永远假，一台装着的机器立刻被判成"卸载残留"。我们不去拼 `WorkingDirectory`
    ///    （它可能是默认值、可能指向 System32），也不猜 —— 相对路径一律回 null = 不知道，
    ///    调用方按"还活着"处理。代价是那种机器会多等 90 秒，这正是宁可多等的那一头。
    /// </para>
    /// </summary>
    private static string? FullyQualified(string path)
    {
        if (path.Length == 0) return null;
        try { return System.IO.Path.IsPathFullyQualified(path) ? path : null; }
        catch { return null; }   // 非法字符之类：同样是"不知道"
    }

    /// <summary>跳过引导时的"为什么"（提示条、确认框、报告共用，别各写一份）。</summary>
    public static string SkipNote(VendorGuideStep step) => step switch
    {
        VendorGuideStep.SkipStaleEntry => StaleNote,
        _ => NotInstalledNote,
    };

    /// <summary>
    /// 按"存在形态"取说明 —— 驱动真正开始观察之后才发现没在跑时用它（`MachineObserve`）。
    /// Installed 那一档只可能是"装了、但用户没打开"，和另外两种原因完全不是一回事。
    /// </summary>
    public static string SkipNoteFor(VendorPresence presence) => presence switch
    {
        VendorPresence.Stale => StaleNote,
        VendorPresence.Installed => "原厂控制中心没在运行（ControlCenter / daemon 都没找到）",
        _ => NotInstalledNote,
    };

    /// <summary>写进报告/回执的机器可读原因（界面按它选措辞）。</summary>
    public static string SkipKind(VendorPresence presence) => presence switch
    {
        VendorPresence.Installed => "not_running",
        VendorPresence.Stale => "stale_entry",
        _ => "not_installed",
    };

    /// <summary>
    /// 没装（或卸载得很干净）时该说清的三项结论 —— 一次都没装过原厂的机器，这三项是采集
    /// 唯一拿不到的东西。
    /// </summary>
    /// <remarks>
    /// 不带判据（"没找到计划任务和服务"）：没装就是没装，用户自己知道；把判据写在外面
    /// 只会让人以为程序在质问"你是不是骗我"。残留那一句必须带，因为"半个"需要解释。
    /// </remarks>
    public const string NotInstalledNote =
        "这台机器没装原厂控制中心：性能档 / 键盘分区 / 风扇槽位只能取档案默认";

    /// <summary>
    /// 卸载没删干净（入口还在、程序文件没了）时的说明。
    /// 和"没装"分开说：用户会去设置页找那个"还在"的原厂，结果什么也找不到。
    /// </summary>
    public const string StaleNote =
        "这台机器上的原厂控制中心只卸载了一半（计划任务 / 服务还在，程序文件已经没了）："
        + "性能档 / 键盘分区 / 风扇槽位只能取档案默认";
}
