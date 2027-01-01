using System.Globalization;
using System.Text.Json.Nodes;
using QControl.Core.Updates;

namespace QControl.App.Updates;

/// <summary>
/// 「检查更新」—— 只做**检测**：查一次最新发布，和本机版本比一比，把结果摆到关于页。
/// 下载与安装是另一件事，见 <see cref="UpdateDownload"/>（它从这里的快照里取附件地址）。
/// 本类不碰 EC、不写文件、不提权。
///
/// 为什么是单例而不是每次检查新建：结果要跨页面留存（切走再切回来还在），
/// 而"有没有新版本"是个进程级事实。所有状态都在 <see cref="_gate"/> 里读写。
///
/// 更新源按 **GitHub → Gitee 回退**：两个仓库同步发布，GitHub 优先拿版本号，
/// 但**两边都查**（并发，最坏 8 秒而不是 16 秒）—— 下载器要用另一边的地址做测速通道。
/// 都没通就把两边的失败原因并排带出来 —— 报障只看"检查失败"是没法查的。
///
/// ⚠️ 自动检查**每天最多一次**（<see cref="AutoCheckInterval"/>），手动点按钮不受限制。
///    失败也算一次，否则网络不通时每开一次窗口都要等 8 秒超时。
/// ⚠️ 出站请求只带 User-Agent（`QControl/版本`），不带机型、不报序列号，
///    更不做任何遥测 —— 这条要守住，不然「检查更新」就成了后门。
/// </summary>
internal sealed class UpdateChecker
{
    public const string DisplayName = "Q-Control";

    /// <summary>仓库主页（与 AboutView 的外链、README 的 badge 同一对地址）。</summary>
    public const string GitHubRepo = "https://github.com/czyj1145/Q-Control";
    public const string GiteeRepo = "https://gitee.com/czyj1145/Q-Control";

    private const string GitHubApi = "https://api.github.com/repos/czyj1145/Q-Control/releases/latest";
    private const string GiteeApi = "https://gitee.com/api/v5/repos/czyj1145/Q-Control/releases/latest";

    /// <summary>
    /// 发布**列表**：只在确认"有新版本"之后再查一次，用来把中间跳过的几版一起拿回来
    /// （更新说明要按版本分节显示，只有 latest 是凑不出来的）。
    /// 30 条足够覆盖任何一次"隔几个版本没更新"；真要跳了 30 版，多出来的也无所谓。
    /// </summary>
    private const string GitHubListApi = "https://api.github.com/repos/czyj1145/Q-Control/releases?per_page=30";
    private const string GiteeListApi = "https://gitee.com/api/v5/repos/czyj1145/Q-Control/releases?per_page=30&page=1";

    /// <summary>
    /// 调试用的源地址覆盖（`--update-source &lt;url&gt;`）。非空时**两个源都指向它**，
    /// 于是本地起一个假 release 源就能把 latest / newer / empty / error 四种态
    /// 挨个渲染出来核对版式 —— 不用等真的发一版。
    ///
    /// ⚠️ 只在命令行显式给出时生效，平时是 null（发布行为与线上完全一致）。
    /// ⚠️ 它会被记进日志与启动横幅：**看到这行说明你现在看的不是真实更新源**。
    /// </summary>
    public static string? SourceOverride { get; set; }

    /// <summary>自动检查的最小间隔。窗口一天开很多次，没必要每次都问一遍。</summary>
    public static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(24);

    public static UpdateChecker Instance { get; } = new();

    // ---------------------------------------------------------------- 状态

    /// <summary>idle / checking / latest / newer / empty / error</summary>
    private string _state = "idle";
    private ReleaseInfo? _latest;

    /// <summary>
    /// 本机这一版之后的所有版本（最新在前）—— 更新说明按它分节显示。
    /// 列表接口取不到时退化成"只有 latest 一条"，界面的行为与以前完全一致。
    /// </summary>
    private IReadOnlyList<ReleaseInfo> _pending = [];
    private IReadOnlyList<(FeedKind Kind, ReleaseInfo Info)> _candidates = [];
    private string? _source;
    private string? _error;
    private DateTime? _checkedAt;     // 最近一次**成功**检查
    private DateTime? _attemptedAt;   // 最近一次尝试（含失败）—— 自动检查的节流依据
    private int _running;

    private readonly object _gate = new();
    internal bool HasUpdate { get { lock (_gate) return _state == "newer"; } }

    // ---------------------------------------------------------------- 网络

    /// <summary>
    /// 复用同一个 HttpClient：每次检查新建一个会重新握手 TLS，白白多几百毫秒；
    /// 常驻的成本只有一个连接池（几十 KB），比反复建划算得多。
    /// </summary>
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            // DNS 变了要能跟上（GitHub 的 IP 会换），所以连接不能永久复用
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = TimeSpan.FromSeconds(8),
        })
        {
            Timeout = TimeSpan.FromSeconds(12),
            MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };
        // GitHub 的 API **必须**带 User-Agent，否则直接 403
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"{DisplayName}/{AppState.AppVersion} (+{GitHubRepo})");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return http;
    }

    // ---------------------------------------------------------------- 对外

    /// <summary>开窗时调用：距上次尝试超过 <see cref="AutoCheckInterval"/> 才真去查。</summary>
    public void AutoCheck()
    {
        lock (_gate)
        {
            if (_attemptedAt is { } at && DateTime.Now - at < AutoCheckInterval) return;
        }
        CheckInBackground();
    }

    /// <summary>
    /// 起一次后台检查，**立刻返回**（HTTP 接口不能陪着等 8 秒超时）。
    /// 已在查就什么也不做 —— 连点两下按钮不该发两轮请求。
    /// </summary>
    public void CheckInBackground()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;

        lock (_gate)
        {
            _state = "checking";
            _error = null;
            _attemptedAt = DateTime.Now;
        }

        _ = Task.Run(async () =>
        {
            try { await CheckOnce().ConfigureAwait(false); }
            catch (Exception e)
            {
                // 兜底：任何没预料到的异常都要变成界面能读的状态，不能留在 "checking" 上
                lock (_gate)
                {
                    _state = "error";
                    _error = "检查更新时出错：" + e.Message;
                }
            }
            finally { Interlocked.Exchange(ref _running, 0); }
        });
    }

    /// <summary>
    /// **同步**跑完一次检查（阻塞到出结果）。只给 `--ui-shot` 的版式演练用：
    /// 界面正常路径是"后台查 + 轮询"，绝不阻塞 UI 线程；截图进程没人等，阻塞几秒无妨。
    /// </summary>
    public void CheckAndWait()
    {
        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0) return;

        lock (_gate)
        {
            _state = "checking";
            _error = null;
            _attemptedAt = DateTime.Now;
        }

        try { CheckOnce().GetAwaiter().GetResult(); }
        catch (Exception e)
        {
            lock (_gate)
            {
                _state = "error";
                _error = "检查更新时出错：" + e.Message;
            }
        }
        finally { Interlocked.Exchange(ref _running, 0); }
    }

    /// <summary>
    /// 最后一份成功解析的发布 —— 下载器从这里取附件地址。
    /// 只读、取不到就是 null（那时候「下载」按钮本来也不该出现）。
    /// </summary>
    public ReleaseInfo? Latest
    {
        get { lock (_gate) return _latest; }
    }

    /// <summary>
    /// 同一版本在各家的发布信息 —— 下载器按附件名从两家各取一个地址来测速。
    /// 只有 <see cref="Latest"/> 能决定"有没有新版"，这里只提供通道，不参与比较。
    /// </summary>
    public IReadOnlyList<(FeedKind Kind, ReleaseInfo Info)> Candidates
    {
        get { lock (_gate) return _candidates; }
    }

    /// <summary>
    /// `GET /api/app/update` 的响应体。界面每秒最多拉几次（只在检查期间），
    /// 所以这里必须便宜：只拼一份内存状态，不发任何请求。
    ///
    /// `download` 段来自 <see cref="UpdateDownload"/> —— 下载进度和"有没有新版"是两份状态，
    /// 但界面只需要一次请求就能把整行画完。
    /// </summary>
    public JsonObject Snapshot(string current)
    {
        lock (_gate)
        {
            var outObj = new JsonObject
            {
                ["ok"] = true,
                ["current"] = current,
                ["state"] = _state,
                ["newer"] = _state == "newer",
                ["checked_at"] = _checkedAt?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
                ["source"] = _source,
                ["error"] = _error,
                ["latest"] = LatestJson(_latest),
                ["releases"] = ReleasesJson(),
                ["download"] = UpdateDownload.Instance.Snapshot(),
            };
            return outObj;
        }
    }

    /// <summary>`releases` 段：只放界面要画的字段（正文是里面最大的一块，别再多塞）。</summary>
    private JsonArray ReleasesJson()
    {
        var arr = new JsonArray();
        foreach (var r in _pending)
        {
            arr.Add(new JsonObject
            {
                ["version"] = r.Version,
                ["tag"] = r.Tag,
                ["notes"] = r.Notes,
                ["url"] = r.Url,
                ["published_at"] = r.PublishedAt,
                ["prerelease"] = r.Prerelease,
            });
        }
        return arr;
    }

    private static JsonNode? LatestJson(ReleaseInfo? r)
    {
        if (r is null) return null;

        var assets = new JsonArray();
        foreach (var a in r.Assets)
        {
            assets.Add(new JsonObject
            {
                ["name"] = a.Name,
                ["size"] = a.Size,
                ["url"] = a.Url,
            });
        }

        return new JsonObject
        {
            ["version"] = r.Version,
            ["tag"] = r.Tag,
            ["name"] = r.Name,
            ["notes"] = r.Notes,
            ["url"] = r.Url,
            ["published_at"] = r.PublishedAt,
            ["prerelease"] = r.Prerelease,
            ["assets"] = assets,
        };
    }

    // ---------------------------------------------------------------- 查询

    private async Task CheckOnce()
    {
        // 两边同时问：原来逐家等（12 秒 + 12 秒）只是为了挑一个版本号，
        // 而下载器现在需要两家的附件地址 —— 顺手把最坏等待时间也砍成一半。
        var kinds = new[] { FeedKind.GitHub, FeedKind.Gitee };
        var results = await Task.WhenAll(kinds.Select(FetchAsync)).ConfigureAwait(false);

        var errors = new List<(string Name, string? Error)>();
        var missing = 0;
        var found = new List<(FeedKind Kind, ReleaseInfo Info)>();

        for (var i = 0; i < kinds.Length; i++)
        {
            var (ok, info, error, notFound) = results[i];
            if (!ok || info is null)
            {
                if (notFound) missing++;
                errors.Add((Name(kinds[i]), error));
                continue;
            }
            found.Add((kinds[i], info));
        }

        if (found.Count > 0)
        {
            // GitHub 优先拿版本号（顺序固定，不靠谁先回）；另一家只作为下载通道留下。
            var (kind, info) = (found[0].Kind, found[0].Info);
            // 已经是最新就没必要为"更新说明"再问一次列表：那份额外的请求只在真要用时发
            var pending = IsNewerThanCurrent(info)
                ? await FetchPendingAsync(kind, info).ConfigureAwait(false)
                : [];
            Settle(kind, info, found, pending);
            return;
        }

        lock (_gate)
        {
            _latest = null;
            _candidates = [];
            _pending = [];
            _source = null;

            if (missing == 2)
            {
                // 两家都是 404：**这不是故障**，是"还没有对外发布过任何一个版本"
                // （私有仓库匿名访问也是 404，两种情况对用户是同一件事）。
                // 单独一个状态，界面才有机会说人话，而不是把作者自己吓一跳。
                _state = "empty";
                _error = null;
            }
            else
            {
                _state = "error";
                _error = JoinFailures(errors);
            }
        }
    }

    /// <summary>
    /// 把两家的失败原因合成一句话。
    ///
    /// 两家原因**完全相同**时只留一份：代理拦截那种情况两条一模一样，
    /// 并排排两遍只会把关于页这一行撑成三行，一个字的额外信息都没有。
    /// 原因不同才逐条列 —— 那时候"哪家挂在哪一步"才是排障的关键。
    /// </summary>
    private static string JoinFailures(List<(string Name, string? Error)> failures)
    {
        if (failures.Count == 0) return "检查失败";

        const string unknown = "未知原因";
        var reasons = failures.Select(f => f.Error ?? unknown).Distinct(StringComparer.Ordinal).ToList();
        if (reasons.Count == 1)
            return string.Join(" / ", failures.Select(f => f.Name)) + "：" + reasons[0];

        return string.Join("；", failures.Select(f => f.Name + "：" + (f.Error ?? unknown)));
    }

    private void Settle(FeedKind kind, ReleaseInfo info,
                        IReadOnlyList<(FeedKind Kind, ReleaseInfo Info)> found,
                        IReadOnlyList<ReleaseInfo> pending)
    {
        var current = AppState.AppVersion;

        // 只留同一 tag 的镜像：发布没同步好时宁可少一条通道，也不能拿别的版本的包来测速。
        var sameTag = found.Where(f => string.Equals(f.Info.Tag, info.Tag, StringComparison.OrdinalIgnoreCase))
                           .DistinctBy(f => f.Kind)
                           .ToList();

        if (!SemVer.TryParse(current, out var cur) || !SemVer.TryParse(info.Tag, out var lat))
        {
            lock (_gate)
            {
                _state = "error";
                _error = $"版本号无法比较（本机 {current} / 远端 {info.Tag}）";
                _latest = info;
                _candidates = sameTag;
                _pending = [];
                _source = Name(kind);
            }
            return;
        }

        Log($"更新检查：{Name(kind)} 最新 {lat} / 本机 {cur}");

        lock (_gate)
        {
            _latest = info;
            _candidates = sameTag;
            _source = Name(kind);
            _checkedAt = DateTime.Now;
            _error = null;
            _state = lat.IsNewerThan(cur) ? "newer" : "latest";
            // 已经是最新时列表没有意义（界面不显示更新说明入口），清干净别让它跟着旧状态留下去
            _pending = _state == "newer" ? pending : [];
        }
    }

    /// <summary>远端这一版是不是比本机新（版本号解析不了 ⇒ false，宁可不显示也不误报）。</summary>
    private static bool IsNewerThanCurrent(ReleaseInfo info)
        => SemVer.TryParse(AppState.AppVersion, out var cur)
           && SemVer.TryParse(info.Tag, out var lat)
           && lat.IsNewerThan(cur);

    /// <summary>
    /// 取发布列表，挑出"本机之后的所有版本"。**任何失败都退化成只有 latest 一条**：
    /// 更新说明少一节是遗憾，把整次检查判成失败才是故障（版本号早就拿到了）。
    /// </summary>
    private static async Task<IReadOnlyList<ReleaseInfo>> FetchPendingAsync(FeedKind kind, ReleaseInfo latest)
    {
        // 调试源（--update-source）只有一个发布对象、没有列表接口：不猜，就用这一版。
        if (SourceOverride is { Length: > 0 }) return [latest];

        var url = kind == FeedKind.GitHub ? GitHubListApi : GiteeListApi;
        var repo = kind == FeedKind.GitHub ? GitHubRepo : GiteeRepo;

        try
        {
            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log($"取发布列表失败（{Name(kind)} HTTP {(int)resp.StatusCode}），更新说明只显示最新一版");
                return [latest];
            }

            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            if (!ReleaseFeed.TryParseList(kind, body, repo, out var list, out var error))
            {
                Log($"发布列表没读出来（{error}），更新说明只显示最新一版");
                return [latest];
            }

            var pending = UpdateCard.Pending(list, AppState.AppVersion, latest.Tag);
            // 列表可能被 per_page 截断、也可能刚发布还没进列表：latest 这一版必须在里面。
            if (!pending.Any(r => string.Equals(r.Tag, latest.Tag, StringComparison.OrdinalIgnoreCase)))
                pending = [latest, .. pending];

            Log($"发布列表：{pending.Count} 个待更新版本（{string.Join(" / ", pending.Select(r => r.Version))}）");
            return pending;
        }
        // ⚠️ 不要过滤 OperationCanceledException：HttpClient 的 12 秒超时抛的就是
        //    TaskCanceledException（它派生自 OperationCanceledException）。这里没有
        //    任何取消令牌，放过它等于让"可选的第二份请求"超时把整次已经成功的
        //    版本检查打成 error —— 界面从"有新版本"变成"检查失败"，用户连下载入口都看不到。
        catch (Exception e)
        {
            Log("取发布列表出错：" + e.Message + "；更新说明只显示最新一版");
            return [latest];
        }
    }

    private static string Name(FeedKind kind) => kind == FeedKind.GitHub ? "github" : "gitee";

    /// <summary>
    /// 查一家。返回 (ok, info, error, notFound)；**任何失败都不抛异常** —— 调用方要用它拼可读的错误链。
    /// 、<c>notFound</c> 单独给出来，是因为 404 与"网络不通 / 被限流"对用户是两件事：
    /// 前者代表"还没有发布过版本"（开发期常态），后者才是真故障。
    /// </summary>
    private static async Task<(bool Ok, ReleaseInfo? Info, string? Error, bool NotFound)> FetchAsync(FeedKind kind)
    {
        var (url, repo) = kind == FeedKind.GitHub
            ? (GitHubApi, GitHubRepo)
            : (GiteeApi, GiteeRepo);

        // 调试源：两家都指过去（假源不需要区分 GitHub / Gitee 两种格式）
        if (SourceOverride is { Length: > 0 } over)
            (url, repo) = (over, GitHubRepo);

        try
        {
            using var resp = await Http.GetAsync(url).ConfigureAwait(false);
            var status = (int)resp.StatusCode;

            // 404 在两家都表示"没有可读的发布"：GitHub 私有仓库匿名访问也是 404，
            // 所以文案要把两种可能都摆出来（否则作者自己会以为是代码写错了）。
            if (status == 404)
                return (false, null, kind == FeedKind.GitHub
                    ? "GitHub 上没有可读的发布（可能仍是私有仓库，或没建过 release）"
                    : "Gitee 上没有这个仓库，或还没建过 release", true);

            if (status is 403 or 429)
                return (false, null, $"更新源限流或拒绝访问（HTTP {status}，稍后再试）", false);

            if (status >= 500)
                return (false, null, $"更新源暂时不可用（HTTP {status}）", false);

            if (status != 200)
                return (false, null, $"更新源返回 HTTP {status}", false);

            var body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
            return ReleaseFeed.TryParse(kind, body, repo, out var info, out var error)
                ? (true, info, null, false)
                : (false, null, error, false);
        }
        catch (TaskCanceledException)
        {
            // HttpClient.Timeout 到点表现为 TaskCanceledException，不是 "取消"
            return (false, null, "连不上更新服务器（8 秒超时：网络不通或被代理拦了）", false);
        }
        catch (HttpRequestException e)
        {
            return (false, null, "连不上更新服务器：" + e.Message, false);
        }
    }

    private static void Log(string line)
    {
        try { Console.WriteLine("[update] " + line); } catch { /* 控制台没了不影响检查 */ }
    }
}
