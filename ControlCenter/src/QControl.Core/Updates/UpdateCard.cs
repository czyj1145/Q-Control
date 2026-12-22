namespace QControl.Core.Updates;

/// <summary>「有新版本」这一态的子状态。</summary>
public enum UpdateCardStage
{
    /// <summary>还没下载（正常的新版本提示）。</summary>
    Newer,

    /// <summary>正在并发测速、挑最快的下载通道。</summary>
    Probing,

    Downloading,
    Cancelling,
    Verifying,

    /// <summary>包已下载完、校验过，等用户点安装。</summary>
    Ready,

    /// <summary>安装向导已拉起（按钮变成"再次打开"）。</summary>
    Installing,

    DownloadFailed,
}

/// <summary>
/// 「关于 › 检查更新」卡片的**判定**部分：这份下载属不属于当前新版本、停在哪个子状态、
/// 发布附件里该拿哪个 exe、就绪态的悬停详情怎么拼。文案正文仍留在界面层。
///
/// ⚠️ 判定"这份下载是不是属于当前这个新版本"必须比 **tag** 而不是版本号：
///    用户可能先下过 v0.2.0，之后更新源又发了 v0.3.0 —— 拿旧包去装就是把版本装回去。
/// ⚠️ 比 tag 时忽略大小写（Gitee 的 tag 大小写不一定与 GitHub 一致）。
/// </summary>
public static class UpdateCard
{
    /// <summary>下载记录是不是针对 `latestTag` 这一版。tag 缺失一律视为"不是"。</summary>
    public static bool SameRelease(string? downloadVersion, string? latestTag)
        => !string.IsNullOrWhiteSpace(latestTag)
           && string.Equals(downloadVersion, latestTag, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 按钮摆成「取消」时，这一种下载状态该不该真的走取消接口。
    /// 测速段也算：界面那几秒写着「取消」，后端同样支持取消 probing；
    /// 漏掉它就会变成「点了没反应，测完照旧下载」。
    /// </summary>
    public static bool CancelApplies(string? downloadState)
        => downloadState is "probing" or "downloading" or "verifying";

    /// <summary>
    /// 子状态。`sameRelease` 为 false（下载记录属于别的版本）时一律回到「还没下」——
    /// 未知的 state 字符串同理（后端以后加了状态也不至于把卡片卡住）。
    /// </summary>
    public static UpdateCardStage Stage(bool sameRelease, string? downloadState)
    {
        if (!sameRelease) return UpdateCardStage.Newer;
        return downloadState switch
        {
            "probing" => UpdateCardStage.Probing,
            "downloading" => UpdateCardStage.Downloading,
            "cancelling" => UpdateCardStage.Cancelling,
            "verifying" => UpdateCardStage.Verifying,
            "ready" => UpdateCardStage.Ready,
            "installing" => UpdateCardStage.Installing,
            "error" => UpdateCardStage.DownloadFailed,
            _ => UpdateCardStage.Newer,
        };
    }

    /// <summary>
    /// 从发布列表里挑出「本机这一版之后的所有版本」，最新的排在最前 —— 更新说明要按它们分节显示。
    ///
    /// 为什么不是只显示 latest：用户可能跳过了好几个版本，中间那几版的改动同样是他要读的，
    /// 只给最后一版等于让他自己去发布页翻历史。
    ///
    /// 规则：
    ///   · 只留 **版本号比本机新** 的（版本号解析不了一律不留 —— 宁可少一节，也不能把旧版说成新的）；
    ///   · **预发布**只在它就是这次要装的那一版时留下（别的 beta 用户不会装，列出来只会造成误解）；
    ///   · 比 latest 还新的条目丢掉（那是列表和 latest 不一致，装不到就别在说明里出现）；
    ///   · 按版本号**倒序**（不信任源的排序：GitHub 按创建时间、Gitee 按 id，都和版本号无关）；
    ///   · 同一个版本号只留一条（两家镜像 / 重复发布），最多 <paramref name="max"/> 节。
    /// </summary>
    /// <param name="all">发布列表（可以来自任意一家，顺序不限）。</param>
    /// <param name="current">本机版本（`0.2.0`）。</param>
    /// <param name="settledTag">这次要装的 tag（`latest` 那一版）；null = 没有可比的版本，只留正式版。</param>
    public static IReadOnlyList<ReleaseInfo> Pending(
        IReadOnlyList<ReleaseInfo>? all, string? current, string? settledTag, int max = 8)
    {
        if (all is not { Count: > 0 }) return [];
        if (!SemVer.TryParse(current, out var cur)) return [];

        SemVer? settled = SemVer.TryParse(settledTag, out var s) ? s : null;

        return all
            .Select(r => (Release: r, Ok: SemVer.TryParse(r.Version, out var v), Version: v))
            .Where(x => x.Ok && x.Version.IsNewerThan(cur))
            .Where(x => settled is not { } top || x.Version <= top)
            .Where(x => !x.Release.Prerelease
                        || string.Equals(x.Release.Tag, settledTag, StringComparison.OrdinalIgnoreCase))
            // 按**解析后的版本号**去重，不是按 tag 字符串：v0.3 / 0.3.0 / 0.3 都归到同一个
            // SemVer，否则同一版会在「更新内容」里出现两三节，看起来像发了好几次。
            .GroupBy(x => x.Version)
            // 同一版的镜像条目优先留"这次真要装的那个 tag"：界面上的发布链接、
            // 安装按钮都按它走，留成另一个镜像的 tag 会让用户点开不是将要安装的那条。
            .Select(g => g.OrderByDescending(
                             x => string.Equals(x.Release.Tag, settledTag, StringComparison.OrdinalIgnoreCase))
                          .First())
            .OrderByDescending(x => x.Version)
            .Take(Math.Max(1, max))
            .Select(x => x.Release)
            .ToList();
    }

    /// <summary>
    /// 发布附件里该拿哪个 exe：**优先名字带 setup 的**（与后端选包规则一致），
    /// 否则取第一个 .exe；没有 .exe 返回 -1。非 exe（zip / SHA256.txt）一律跳过。
    /// </summary>
    public static int PickInstallerIndex(IReadOnlyList<string?> names)
    {
        var firstExe = -1;
        for (var i = 0; i < names.Count; i++)
        {
            var n = names[i];
            if (string.IsNullOrEmpty(n)) continue;
            if (!n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) continue;
            if (n.Contains("setup", StringComparison.OrdinalIgnoreCase)) return i;
            if (firstExe < 0) firstExe = i;
        }
        return firstExe;
    }

    /// <summary>
    /// 就绪态的悬停详情：装到哪 / 是不是安装版 / 包在哪 / 校验和。
    /// 一条都不成立时退回"发布 &lt;tag&gt;"，**不留空悬停**。
    /// </summary>
    public static string ReadyTip(
        string? target, bool portable, string? file, string? sha256, string? tag, string? version)
    {
        var lines = new List<string>();
        if (!string.IsNullOrEmpty(target)) lines.Add("安装到：" + target);
        if (portable)
            lines.Add("当前这份不是安装版：装完会在上面的目录多出一份，当前位置的文件不会被动");
        if (!string.IsNullOrEmpty(file)) lines.Add("安装包：" + file);
        if (!string.IsNullOrEmpty(sha256)) lines.Add("SHA256：" + sha256);
        if (lines.Count == 0) lines.Add("发布 " + (tag ?? version ?? ""));
        return string.Join("\n", lines);
    }
}
