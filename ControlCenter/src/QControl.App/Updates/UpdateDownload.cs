using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using QControl.Core.Text;
using QControl.Core.Updates;
using QControl.Shared;

namespace QControl.App.Updates;

/// <summary>
/// 「下载更新」—— 把检测到的新版本安装包**下到本机**，校验后交给安装器。
///
/// 与 <see cref="UpdateChecker"/> 分工：那边只回答"有没有新版"，这边只管"把那个包弄下来并装上"。
/// 之所以分成两个类：检查结果是进程级事实（每天一次、跨页留存），而下装是**一次会失败的过程**
/// （进度 / 取消 / 校验 / 提权），两者生命周期完全不同，混在一起状态机会乱。
///
/// 流程：选附件 → 从 GitHub / Gitee 拼出同一文件的多条通道 → 并发测速选最快的 →
///       流式下载（带进度、30 秒无数据超时、断线换通道）→ 核对体积 → 核对 SHA256 →
///       <c>ready</c> → 用户点「安装」→ 提权启动安装包（**向导**，不静默）。
///
/// ⚠️ 测速只借用每条通道开头的一小段（256 KB），**不采信测速结果作为完整性依据**：
///    最终仍以整包体积 + SHA256 为准，换通道也不会绕过校验。
///
/// ⚠️ 为什么用向导而不是 `/silent`：静默装完不会把控制中心拉回来，用户会以为程序没了；
///    向导里点「安装」之后安装器自己会请我们退出（它先 POST /api/app/quit 再写文件），
///    中途点了取消则控制中心原封不动 —— 这比自己算退出时机稳。
/// ⚠️ 为什么必须校验：安装包是从**用户可写的目录**（%LocalAppData%）里提权执行的，
///    不校验就等于"谁改了这个文件谁就拿到管理员"。哈希不符**一律拒绝**并删掉；
///    发布没带校验和时下载仍可完成（只核体积、界面写"未校验"），但**不会自动提权安装**
///    —— 那种情况下"文件是不是官方那份"无法判断，只能让用户去发布页手动核对。
/// ⚠️ `Install()` 在启动安装器**之前**会当场重算一遍 SHA256，并从算哈希起一直持有只读句柄
///    到 `Process.Start` 返回：下载完到用户点安装之间，包一直躺在可写目录里，
///    只信下载那一刻的结论等于留了个 TOCTOU 窗口（2026-12-06 审查 S4）；
///    只在启动前"重新算一次"还留着一段极短的可改写缝，句柄把它也堵上（2026-12-09）。
/// ⚠️ 下载目录用 %LocalAppData% 而不是 ProgramData：提权进程与普通进程写的是同一个用户目录，
///    不会被 ACL 绊住；装完的残留也只是几十 MB，重下会覆盖。
/// </summary>
internal sealed class UpdateDownload
{
    /// <summary>发布里的校验和文件名（`pack-release.ps1` 生成的那份）。</summary>
    private const string HashAssetName = "SHA256.txt";

    /// <summary>多久没收到数据就判"卡住了"。国内直连 GitHub 时这个数不罕见。</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    /// <summary>校验和文件只有两行，10 秒足够，别让取校验和拖住整个下载。</summary>
    private static readonly TimeSpan HashTimeout = TimeSpan.FromSeconds(10);

    /// <summary>建连上限：国内访问 GitHub / Gitee CDN 时 8 秒很容易误判成不可达，放宽到 15 秒。</summary>
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    /// <summary>每条通道借 256 KB 测速；再多就是浪费流量，太少则握手开销会盖过真实速度。</summary>
    private const long ProbeBytes = 256 * 1024;

    /// <summary>测速窗口上限：慢通道不能拖住整个下载，到点就按已收到的字节算。</summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(8);

    /// <summary>两家发布地址模板。只在 API 没给附件地址时兜底，仍按 tag + 文件名拼。</summary>
    private static readonly (string Name, string Template)[] Mirrors =
    [
        ("GitHub", "https://github.com/czyj1145/Q-Control/releases/download/{0}/{1}"),
        ("Gitee", "https://gitee.com/czyj1145/Q-Control/releases/download/{0}/{1}"),
    ];

    /// <summary>
    /// 单个更新包的体积上限。安装包实测 60~120 MB，500 MB 足够宽松；
    /// 没有它时源不报 `Content-Length` 就等于"想写多大写多大"。
    /// </summary>
    private const long MaxBytes = 500L * 1024 * 1024;

    public static UpdateDownload Instance { get; } = new();

    // ---------------------------------------------------------------- 状态
    //
    // idle / probing / downloading / cancelling / verifying / ready / installing / error
    // 只有 probing / downloading / cancelling / verifying 需要界面轮询，其余都是"停下来等用户"。
    private string _state = "idle";
    private string? _tag;          // 这一份属于哪个版本（tag，如 v0.2.0）—— 与 latest.tag 比，避免把旧包当新包
    private string? _file;         // 落盘的安装包完整路径
    private long _received;
    private long _total;
    private double _speed;         // 近期速度（字节/秒），只用于显示与 ETA
    private long? _eta;            // 预计剩余秒数；没有可信速率就是 null（界面不显示）
    private string? _channel;      // 当前/选中的通道名
    private string? _error;
    private string? _expectedSha;  // 发布公布的 SHA256（没公布就是 null）
    private string? _actualSha;    // 本地算出来的
    private bool _verified;        // true = 哈希核对通过；false = 发布没给哈希，只核了体积
    private string? _target;       // 安装器会装到哪（给确认框用）
    private bool _portable;        // 当前这份不是安装版 ⇒ 安装会在别处多出一份
    private DateTime? _installStartedAt;   // 本次静默安装启动时刻（内存；状态文件未出现前靠它算已用时）
    private bool _installLaunching;        // Process.Start 还在等 UAC / 起进程（此时还没有安装器进程可查）
    private CancellationTokenSource? _cts;

    /// <summary>同一时刻只允许一个下载任务（连点两下不该并发写同一个文件）。</summary>
    private int _running;

    private readonly object _gate = new();

    // ---------------------------------------------------------------- 网络

    /// <summary>
    /// 专门给大文件用的客户端：**总超时关掉**（100 MB 的包在慢网里要十几分钟），
    /// 卡死靠每次 ReadAsync 的 <see cref="StallTimeout"/> 看门狗，而不是一个算不准的总时长。
    /// 自动重定向关掉，改由 <see cref="SendTrustedAsync"/> 逐跳校验 https，防止跳到明文地址。
    /// </summary>
    private static readonly HttpClient Http = CreateClient();

    private const int MaxRedirects = 5;

    private static HttpClient CreateClient()
    {
        var http = new HttpClient(new SocketsHttpHandler
        {
            // 短一点便于重试时刷新 DNS（旧 IP 不通时切到新解析），又不至于每次都重新握手
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            ConnectTimeout = ConnectTimeout,
            AllowAutoRedirect = false,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            // 仅校验清单走缓冲模式，测速和安装包均使用 ResponseHeadersRead。
            MaxResponseContentBufferSize = 64 * 1024,
        };
        http.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"{UpdateChecker.DisplayName}/{AppState.AppVersion} (+{UpdateChecker.GitHubRepo})");
        return http;
    }

    /// <summary>手动跟随重定向，每一跳都过 <see cref="AllowedUrl"/>；Range 头一并带过去。</summary>
    internal static async Task<HttpResponseMessage> SendTrustedAsync(
        HttpRequestMessage request, CancellationToken ct,
        HttpCompletionOption completion = HttpCompletionOption.ResponseHeadersRead)
    {
        var req = request;
        var owned = false;
        for (var hop = 0; hop <= MaxRedirects; hop++)
        {
            HttpResponseMessage resp;
            try
            {
                resp = await Http.SendAsync(req, completion, ct).ConfigureAwait(false);
            }
            catch
            {
                if (owned) req.Dispose();
                throw;
            }

            var status = resp.StatusCode;
            if ((int)status is not (301 or 302 or 303 or 307 or 308) || resp.Headers.Location is null)
                return resp;

            var target = resp.Headers.Location.IsAbsoluteUri
                ? resp.Headers.Location
                : new Uri(req.RequestUri!, resp.Headers.Location);
            resp.Dispose();

            // 沿用上一跳的请求头（303 清掉 Range 后不再被首跳的 Range 带回来）。
            var headers = req.Headers.ToList();
            if (owned) req.Dispose();

            if (!AllowedUrl(target))
                throw new HttpRequestException("更新源重定向到了非 https 地址，已拦下");

            var next = new HttpRequestMessage(HttpMethod.Get, target);
            foreach (var header in headers)
                next.Headers.TryAddWithoutValidation(header.Key, header.Value);
            if (status == HttpStatusCode.SeeOther) next.Headers.Range = null;
            req = next;
            owned = true;
        }
        if (owned) req.Dispose();
        throw new HttpRequestException("更新源重定向次数过多");
    }

    // ---------------------------------------------------------------- 对外

    /// <summary>`POST /api/app/update/download`：起一次后台下载，立刻返回当前快照。</summary>
    public JsonObject Start(ReleaseInfo? latest)
    {
        if (latest is null) return Fail("还没查到可用的版本，请先点「检查更新」");

        var asset = PickInstaller(latest);
        if (asset is null) return Fail("这个版本没附安装包，请点「发布页」手动下载");

        if (!Uri.TryCreate(asset.Url, UriKind.Absolute, out var uri) || !AllowedUrl(uri))
            return Fail("安装包地址不是 https，已拦下：" + (asset.Url ?? "（缺失）"));

        // 同一版本已经在跑 / 已经下好：不重复起任务，直接把现状回给界面
        lock (_gate)
        {
            // 安装进行中绝不能让下载把状态改走：装完/失败都靠 installing 态驱动，改掉即失联
            if (_state == "installing")
                return Refuse("正在安装新版本，装完会自动重新打开控制中心；这里不能同时下载");
            if (string.Equals(_tag, latest.Tag, StringComparison.OrdinalIgnoreCase))
            {
                if (_state is "probing" or "downloading" or "cancelling" or "verifying" or "ready")
                    return Reply();
            }
        }

        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
            return Fail("已经有一个下载在跑了");

        var fileName = FileNameOf(asset, latest);
        var path = Path.Combine(VersionDir(latest.Tag), fileName);
        var (target, portable) = DetectTarget();
        var cts = new CancellationTokenSource();
        var candidates = UpdateChecker.Instance.Candidates;
        var channels = BuildChannels(latest, asset, candidates, UpdateChecker.SourceOverride is null);
        // 上次取消 / 中断留下的半截文件：首屏就如实显示断点，而不是先摆 0% 再突跳
        var existing = File.Exists(path) ? new FileInfo(path).Length : 0;
        if (asset.Size > 0 && existing >= asset.Size) existing = 0;

        lock (_gate)
        {
            // 多家可测速时先进 probing：界面如实说"正在挑通道"，不先摆一个 0% 的假进度。
            _state = channels.Count > 1 ? "probing" : "downloading";
            _tag = latest.Tag;
            _file = path;
            _received = existing;
            _total = asset.Size > 0 ? asset.Size : 0;
            _speed = 0;
            _eta = null;
            _channel = channels.Count == 1 ? channels[0].Name : null;
            _error = null;
            _expectedSha = null;
            _actualSha = null;
            _verified = false;
            _target = target;
            _portable = portable;
            _cts = cts;
        }

        Log($"开始下载 {fileName}（{(asset.Size > 0 ? Mb(asset.Size) : "体积未知")}）" +
            (channels.Count > 1 ? $"，{channels.Count} 条通道待选" : $"，通道 {channels[0].Name}") +
            "：" + string.Join(" → ", channels.Select(c => c.Name)));
        _ = Task.Run(() => RunAsync(latest, asset, path, channels, candidates, cts, cts.Token));
        return Reply();
    }

    /// <summary>`POST /api/app/update/cancel`：停下载并删掉半截文件。</summary>
    public JsonObject Cancel()
    {
        lock (_gate)
        {
            if (_state is not ("probing" or "downloading" or "verifying")) return Reply();
            _state = "cancelling";
            _cts?.Cancel();
            return Reply();
        }
    }

    /// <summary>
    /// `POST /api/app/update/install`：把已校验的安装包交给安装器**静默覆盖安装**。
    ///
    /// ⚠️ 这里仍**不主动退出**：安装器写文件前会先 POST /api/app/quit 请我们退，
    ///    由它把风扇交回固件（强杀会跳过 on_quit）。区别只在于传 `/silent` 并把
    ///    交接标记写进 ProgramData —— 装完（成功或失败）由安装器重新拉起控制中心，
    ///    用户不用再点一次向导。
    /// ⚠️ 标记必须在启动安装器**之前**写：主程序一退出，只有这份文件记得"是谁发起的"。
    ///    启动失败时立刻删掉，别留一个会让下次静默安装莫名自动重启的残留。
    /// </summary>
    public JsonObject Install()
    {
        string file;
        string tag;
        string? expected;
        bool verified;
        var staleInstaller = false;
        lock (_gate)
        {
            if (_state is "probing" or "downloading" or "cancelling" or "verifying")
                return Refuse("还在下载，等下载完再安装");
            // 已经在装：**不要再起第二个安装器**（界面按钮会置灰，但脚本/重复点击可能绕过）。
            // 更要紧的是别在这里去算它的哈希 —— 安装器此刻正把文件占着。
            if (_state is "installing") return Reply();
            if (_file is not { Length: > 0 } f || _state is not "ready")
                return Fail("还没下好安装包，先点「下载」");
            // 上一个安装器进程还活着（例如超时后界面已放回可重试）：先记住，等锁放掉再处理 ——
            // 结束卡死进程是慢操作（最多等 10 秒），不能在锁里做，否则界面轮询全被卡住。
            staleInstaller = InstallerProcessAlive(f);
            file = f;
            tag = _tag ?? "";
            expected = _expectedSha;
            verified = _verified;
            // ⚠️ **在锁内就把状态占掉**（2026-12-10 审查）：`_state` 原来要等 `Process.Start`
            //    回来才置 `installing`，而这把锁在那之前早就放了 —— 两个几乎同时到达的请求
            //    （脚本重试 / 界面连点）都看到 `ready`，于是各自写一次交接标记、起一个提权安装器。
            //    下面每条失败路径都会把状态写回去（idle / error / ready），占位不会漏在外面。
            _state = "installing";
            _error = null;
            _installStartedAt = null;
            _installLaunching = false;
        }

        // 上一次的安装器还挂着：超过卡死阈值就由主程序（已是管理员）直接结束它，
        // 用户不用再开任务管理器；还没到阈值说明它可能只是在慢，提示等待。
        if (staleInstaller)
        {
            var killErr = TryEndStuckInstaller();
            if (killErr is not null)
            {
                lock (_gate) { _state = "ready"; }
                return Fail(killErr);
            }
        }

        // ⚠️ 从"确认文件还在"这一刻起就把它锁住，一直握到安装器启动：
        //    FileShare.Read 让别的进程再也拿不到写句柄（本机实测：再开写句柄直接
        //    UnauthorizedAccessException，删除/改名同样会被 sharing violation 挡住），
        //    而 ShellExecute 仍能启动这个 exe（本机实测通过）。
        //    于是"重算哈希 → 提权启动"之间不再有可被掉包的缝（2026-12-09 收尾 S4）。
        //    句柄必须在 Process.Start 返回之后才放：UAC 弹窗等待期间也算在窗口内。
        FileStream locked;
        try
        {
            locked = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            lock (_gate) { _state = "idle"; _file = null; }
            return Fail("安装包不在了（被清理或杀软隔离），请重新下载");
        }
        catch (Exception e)
        {
            lock (_gate) { _state = "error"; _error = "安装前复核失败：" + e.Message; }
            return Reply();
        }

        using var lockGuard = locked;
        // ---- 提权前复核（2026-12-06 审查 S4）----
        // 包躺在**用户可写**的 %LocalAppData% 里，从"下载完 hash 通过"到"用户点安装"
        // 之间有一段谁都能改它的窗口。所以这里必须**当场重算**，不能信下载那一刻的结论；
        // 没拿到官方校验和的一律拒绝自动提权 —— 那种情况下"文件是不是官方那份"根本无从判断。
        if (!verified || expected is not { Length: 64 })
        {
            // 上面已经把状态占成 `installing` 了，这条路必须放回去，否则包再也装不了。
            lock (_gate) { _state = "ready"; }
            return Fail("发布没有提供 SHA256 校验和，已拒绝自动提权安装；"
                        + "请到发布页手动下载并核对 SHA256");
        }

        string actual;
        try
        {
            actual = Sha256Of(locked);
        }
        catch (Exception e)
        {
            lock (_gate) { _state = "error"; _error = "安装前复核失败：" + e.Message; }
            return Reply();
        }

        lock (_gate) { _actualSha = actual; }

        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
        {
            // 下载后被改过（或被下了半截）：删掉，别留一个"看起来能装"的文件在这儿。
            // 先放掉只读句柄 —— FileShare.Read 不允许删除，握着它删不掉。
            locked.Dispose();
            TryDelete(file);
            lock (_gate)
            {
                _state = "error";
                _file = null;
                _verified = false;
                _error = "安装前复核 SHA256 不一致（文件在下载后被改动过），已删除并中止安装";
            }
            Log("安装前复核失败：文件已被改动，已删除");
            return Reply();
        }

        try
        {
            // 清掉上一次安装留下的状态文件：否则它的 done/failed 会被当成这一次的结果
            InstallStatus.Clear();
            UpdateHandoff.WriteMarker(file, tag);
            lock (_gate)
            {
                _installStartedAt = DateTime.Now;
                _installLaunching = true;
            }
            Process.Start(new ProcessStartInfo(file)
            {
                UseShellExecute = true,
                Verb = "runas",            // 安装器清单是 requireAdministrator；已提权时不会再弹
                Arguments = "/silent",
                WorkingDirectory = Path.GetDirectoryName(file)!,
            });
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            // ERROR_CANCELLED：用户点了 UAC 的「否」—— 不是故障，把状态放回去
            UpdateHandoff.DeleteMarker();
            InstallStatus.Clear();
            lock (_gate) { _state = "ready"; _installStartedAt = null; _installLaunching = false; }
            return Fail("你取消了管理员授权，安装没有开始");
        }
        catch (Exception e)
        {
            UpdateHandoff.DeleteMarker();
            InstallStatus.Clear();
            lock (_gate)
            {
                _state = "error";
                _error = "启动安装程序失败：" + e.Message;
                _installStartedAt = null;
                _installLaunching = false;
            }
            return Reply();
        }
        finally
        {
            lock (_gate) { _installLaunching = false; }
        }

        lock (_gate) { _state = "installing"; _error = null; }
        Log($"已启动静默自动更新 {tag}：{file}（装完由安装器自动拉起控制中心）");
        return Reply();
    }

    /// <summary>
    /// `GET /api/app/update` 里的 `download` 段。**只拼内存**（界面在下载期间每 500 ms 读一次），
    /// 一次网络请求都不发；注册表探测也在 <see cref="Start"/> 里做过并缓存下来了。
    /// </summary>
    public JsonObject Snapshot()
    {
        ReconcileInstall();
        lock (_gate)
        {
            return new JsonObject
            {
                ["state"] = _state,
                ["version"] = _tag,
                ["received"] = _received,
                ["total"] = _total,
                ["percent"] = _total > 0 ? (long)Math.Clamp(_received * 100 / _total, 0, 100) : null,
                ["speed"] = (long)_speed,
                ["eta"] = _eta,
                ["channel"] = _channel,
                ["file"] = _file,
                ["verified"] = _verified,
                ["expected_sha256"] = _expectedSha,
                ["actual_sha256"] = _actualSha,
                ["target"] = _target,
                ["portable"] = _portable,
                ["error"] = _error,
                // 安装正在进行时才有内容：界面据此显示真实步骤与已用时
                ["install"] = _state == "installing" ? InstallJsonLocked() : null,
            };
        }
    }

    // ---------------------------------------------------------------- 安装状态

    /// <summary>
    /// 安装器失败 / 意外退出 / 超时后把状态从 `installing` 放回 `ready` 并写清原因 ——
    /// 否则界面永远停在「正在安装…」，安装按钮永久置灰，只能强杀进程（2027-01 现场）。
    /// 安装成功时保持 `installing`：旧进程马上会被安装器停掉。
    /// </summary>
    private void ReconcileInstall()
    {
        lock (_gate)
        {
            if (_state != "installing" || _installLaunching || _installStartedAt is not { } started) return;

            var status = InstallStatus.Read();
            var elapsed = (int)Math.Max(0, (DateTime.Now - started).TotalSeconds);
            bool? alive = null;
            if (status?.Done != true || status.Ok != true)
                alive = InstallerRunning(status);
            var idle = status is { } s && s.Updated != DateTime.MinValue
                ? (int)Math.Max(0, (DateTime.Now - s.Updated).TotalSeconds)
                : (int?)null;

            var failure = InstallWatch.Failure(
                status is not null, status?.Done == true, status?.Ok == true,
                status?.Error, alive, elapsed, idle);
            if (failure is null) return;

            _state = "ready";
            _error = "安装失败：" + failure;
            Log("自动更新未完成，界面已恢复可重试：" + failure);
        }
    }

    /// <summary>同名安装器进程是否还活着（只看当前安装包文件名；判断不了按“不在”处理，交给后续步骤）。</summary>
    private static bool InstallerProcessAlive(string file)
    {
        try
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrEmpty(name)) return false;
            var procs = Process.GetProcessesByName(name);
            try { return procs.Length > 0; }
            finally { foreach (var p in procs) p.Dispose(); }
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 点「重新安装」时上一次的安装器还挂着：闲置超过 <see cref="InstallWatch.KillIdleSeconds"/>
    /// 就由主程序（计划任务提权，与安装器同权限）直接结束它，用户不用再开任务管理器。
    ///
    /// ⚠️ 强杀提权安装器是安全的（2027-01 论证）：每笔文件操作先记事务日志、旧文件先进
    ///    backup，强杀不触发正常回滚，但下一次安装器启动会先自动把旧版本完整恢复再重装，
    ///    不会留下半新半旧的混装目录。它可能只是在慢，所以没到阈值不杀，提示等待。
    /// 返回 null = 已结束（或本来没有）可以继续；非 null = 提示文案。
    /// </summary>
    private string? TryEndStuckInstaller()
    {
        Process[] procs;
        var name = "";
        try
        {
            var file = _file;
            if (string.IsNullOrEmpty(file)) return null;
            name = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrEmpty(name)) return null;
            procs = Process.GetProcessesByName(name);
            if (procs.Length == 0) return null;
        }
        catch
        {
            return null;
        }

        try
        {
            // 闲置时长：有状态文件看它多久没更新；没有就退回看本次安装启动了多久
            var status = InstallStatus.Read();
            var started = _installStartedAt;
            var idle = status is { } s && s.Updated != DateTime.MinValue
                ? (int)Math.Max(0, (DateTime.Now - s.Updated).TotalSeconds)
                : started is { } st
                    ? (int)Math.Max(0, (DateTime.Now - st).TotalSeconds)
                    : (int?)null;
            if (idle is not { } waited || waited <= InstallWatch.KillIdleSeconds)
                return "上一次的安装程序仍在运行（还没到判定卡死的时间），请等它结束，或在任务管理器结束它后再试";

            Log($"上一次的安装程序已 {waited} 秒没有进展，先结束它再重新安装");
            foreach (var p in procs)
            {
                try { p.Kill(entireProcessTree: true); } catch { /* 杀不掉交给下面的等待判断 */ }
            }
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                procs = Process.GetProcessesByName(name);
                if (procs.Length == 0)
                {
                    Log("已结束上一次卡住的安装程序");
                    return null;
                }
                foreach (var p in procs) p.Dispose();
                Thread.Sleep(250);
            }
            return "没能结束上一次的安装程序，请在任务管理器手动结束后再试";
        }
        catch (Exception e)
        {
            return "结束上一次的安装程序时出错：" + e.Message + "，请在任务管理器手动结束后再试";
        }
        finally
        {
            foreach (var p in procs) p.Dispose();
        }
    }

    /// <summary>安装器进程是否还在；null = 判断不了（按“还在”处理，宁可等超时也不误判）。</summary>
    private bool? InstallerRunning(InstallStatusSnapshot? status)
    {
        try
        {
            var file = _file;
            if (string.IsNullOrEmpty(file)) return null;
            var name = Path.GetFileNameWithoutExtension(file);
            if (string.IsNullOrEmpty(name)) return null;

            var procs = Process.GetProcessesByName(name);
            try
            {
                if (procs.Length == 0) return false;
                if (status is { Pid: > 0 } s) return procs.Any(p => p.Id == s.Pid);
                return true;
            }
            finally
            {
                foreach (var p in procs) p.Dispose();
            }
        }
        catch
        {
            return null;
        }
    }

    private JsonObject InstallJsonLocked()
    {
        var status = InstallStatus.Read();
        var now = DateTime.Now;
        var started = _installStartedAt ?? (status?.Started is { } st && st != DateTime.MinValue ? st : null);
        var elapsed = started is { } s0 ? (int)Math.Max(0, (now - s0).TotalSeconds) : (int?)null;
        var idle = status is { } sw && sw.Updated != DateTime.MinValue
            ? (int)Math.Max(0, (now - sw.Updated).TotalSeconds)
            : (int?)null;
        return new JsonObject
        {
            ["step"] = status?.Stage,
            ["text"] = status?.Text,
            ["waiting"] = _installLaunching,
            ["done"] = status?.Done,
            ["ok"] = status?.Ok,
            ["error"] = status?.Error,
            ["elapsed_s"] = elapsed,
            ["idle_s"] = idle,
        };
    }

    // ---------------------------------------------------------------- 下载

    private async Task RunAsync(ReleaseInfo latest, ReleaseAsset asset, string path,
                                IReadOnlyList<DownloadChannel> channels,
                                IReadOnlyList<(FeedKind Kind, ReleaseInfo Info)> candidates,
                                CancellationTokenSource owner, CancellationToken ct)
    {
        try
        {
            var dir = Path.GetDirectoryName(path)!;
            PruneOtherVersions(dir);                       // 旧版本的包没有用，顺手清掉
            Directory.CreateDirectory(dir);
            // 残留文件大小已到 / 超过发布体积却没通过校验：当作坏文件删掉重下，别拿去请求 416
            if (File.Exists(path) && asset.Size > 0 && new FileInfo(path).Length >= asset.Size)
            {
                Log("发现大小已达上限但未校验的旧下载残留，删除后重新下载");
                TryDelete(path);
            }

            var ordered = channels;
            var seedRate = 0.0;
            if (channels.Count > 1)
            {
                SetState("probing");
                var probes = await ProbeAllAsync(channels, ct).ConfigureAwait(false);
                var ranked = DownloadChannelPicker.Rank(probes);
                ordered = ranked.Count > 0 ? ranked : channels;
                // Rank 把全部通道判为不可用时 ordered 退回原列表，其中可能包含
                // 测速失败的通道 —— FirstOrDefault 会拿到 default(ChannelProbe)，
                // 让首屏 ETA 一直停在 0。取一遍实测里最快的那条兜底。
                var winner = probes.FirstOrDefault(p => p.Channel == ordered[0]);
                seedRate = winner.Channel is not null
                    ? winner.BytesPerSecond
                    : probes.Count > 0 ? probes.Max(p => p.BytesPerSecond) : 0;
                Log("通道测速后顺序：" + string.Join(" → ", ordered.Select(c => c.Name)));
            }

            SetState("downloading");

            // 传输失败才换通道；体积 / 哈希校验失败不换 —— 那种情况换源也救不了，还白下一遍。
            // 半截文件留着做 Range 续传：换通道、自动重连、甚至重开程序都能从断点接着下。
            Exception? lastError = null;
            var hadProgress = false;
            DownloadChannel? usedChannel = null;
            ReleaseAsset usedAsset = asset;
            FeedKind? prevSource = null;
            for (var pass = 0; pass < 2; pass++)
            {
                if (pass == 1)
                {
                    // 完全没拿到过一个字节：网络压根不通，别再白等一轮，直接报清楚原因
                    if (!hadProgress) break;
                    Log("全部通道中断，自动重连一次（从断点继续）");
                }

                for (var i = 0; i < ordered.Count; i++)
                {
                    var ch = ordered[i];
                    // 体积、校验和都要取**这条通道所属发布源**的附件：GitHub CI 与 Gitee
                    // 本地构建可能不是同一个产物，拿 A 家的元数据去校验 B 家的包必然失败。
                    var chAsset = AssetForChannel(asset, ch, candidates);
                    var src = SourceOf(ch);
                    if (ShouldDropResumeOnSourceSwitch(prevSource, src)
                        && File.Exists(path) && new FileInfo(path).Length > 0)
                    {
                        // 两家分开构建时，跨源续传会把两个产物拼在一起，SHA256 必失败；
                        // 与其让用户看到"可能被改过"的吓人报错，不如换源就从头下。
                        Log($"更换下载源，放弃上一源的断点重新下载");
                        TryDelete(path);
                    }
                    prevSource = src;
                    var resumeFrom = File.Exists(path) ? new FileInfo(path).Length : 0;
                    lock (_gate)
                    {
                        _channel = ch.Name;
                        _received = resumeFrom;
                        _total = chAsset.Size > 0 ? chAsset.Size : 0;
                        _speed = pass == 0 && i == 0 ? seedRate : 0;
                        _eta = _total > _received && _speed > 0
                            ? (long)Math.Ceiling((_total - _received) / _speed) : null;
                        _error = null;
                    }

                    try
                    {
                        await DownloadAsync(ch, chAsset, path, resumeFrom, ct).ConfigureAwait(false);
                        lastError = null;
                        hadProgress = true;
                        usedChannel = ch;
                        usedAsset = chAsset;
                        break;
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        throw;                              // 用户点了取消：别再自动换一条接着下
                    }
                    catch (Exception e)
                    {
                        lastError = e;
                        hadProgress |= File.Exists(path) && new FileInfo(path).Length > 0;
                        if (i + 1 < ordered.Count)
                            Log($"{ch.Name} 通道失败，改用 {ordered[i + 1].Name}：{e.Message}");
                        else
                            Log($"{ch.Name} 通道失败：{e.Message}");
                    }
                }
                if (lastError is null) break;
            }
            if (lastError is not null) throw lastError;

            SetState("verifying");
            var expected = await ExpectedHashAsync(BuildHashUrls(latest, usedChannel, candidates),
                                                   usedAsset.Name, ct).ConfigureAwait(false);
            lock (_gate) { _expectedSha = expected; }

            if (expected is { Length: 64 })
            {
                var actual = await Sha256Async(path, ct).ConfigureAwait(false);
                lock (_gate) { _actualSha = actual; }
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    TryDelete(path);
                    throw new InvalidDataException(
                        "SHA256 对不上：文件与发布公布的校验和不一致（可能下坏了或被改过），已删除。"
                        + "若两家发布是分开构建的，可换一条通道重试或到发布页手动核对");
                }
                lock (_gate) { _verified = true; }
            }
            else
            {
                lock (_gate) { _verified = false; }
            }

            lock (_gate) { _state = "ready"; _error = null; _speed = 0; _eta = 0; }
            Log($"下载完成（通道 {_channel}）：{path}" + (expected is null
                ? "（发布未提供 SHA256，只核对了体积）"
                : "（SHA256 校验通过）"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 用户主动取消保留半截文件，下次点下载可接着下（坏文件由上面的大小检查 / SHA256 兜底）
            lock (_gate)
            {
                _state = "idle";
                _file = null;
                _tag = null;
                _received = 0;
                _total = 0;
                _speed = 0;
                _eta = null;
                _channel = null;
                _error = null;
            }
            Log("下载已取消");
        }
        catch (Exception e)
        {
            TryDelete(path);
            // HttpClient 的建连超时抛的是 OperationCanceledException（"The operation was canceled."），
            // 不是用户点取消（上面那支只认 ct.IsCancellationRequested）。别把这句英文原样摆给普通用户。
            var why = e is OperationCanceledException && !ct.IsCancellationRequested
                ? $"连接更新源超时（{ConnectTimeout.TotalSeconds:F0} 秒）：请检查网络，或点「发布页」手动下载"
                : e.Message;
            lock (_gate) { _state = "error"; _speed = 0; _eta = null; _error = why; }
            Log("下载失败：" + why);
        }
        finally
        {
            // CTS 只在 _gate 里换手：Cancel() 无论先到后到都拿不到已释放的对象。
            // 不释放的话每次下载都会留一份带内核等待句柄的 CTS 给终结器
            // （Cancel 之后尤其明显），而更新检查是界面每隔一段时间就会做的事。
            lock (_gate)
            {
                if (ReferenceEquals(_cts, owner))
                {
                    _cts = null;
                    owner.Dispose();
                }
            }
            Interlocked.Exchange(ref _running, 0);
        }
    }

    /// <summary>并发探测每条通道开头 256 KB 的实际吞吐；失败 / 超时的通道直接不参与排名。</summary>
    private static async Task<IReadOnlyList<ChannelProbe>> ProbeAllAsync(
        IReadOnlyList<DownloadChannel> channels, CancellationToken ct)
    {
        var results = await Task.WhenAll(channels.Select(c => ProbeAsync(c, ct))).ConfigureAwait(false);
        return results.Where(p => p is not null).Select(p => p!.Value).ToList();
    }

    private static async Task<ChannelProbe?> ProbeAsync(DownloadChannel channel, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProbeTimeout);
        var sw = Stopwatch.StartNew();
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, channel.Url);
            req.Headers.Range = new RangeHeaderValue(0, ProbeBytes - 1);
            using var resp = await SendTrustedAsync(req, timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log($"测速 {channel.Name} 失败：HTTP {(int)resp.StatusCode}");
                return null;
            }

            await using var src = await resp.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            var buffer = new byte[81920];
            long bytes = 0;
            while (bytes < ProbeBytes)
            {
                // 有的镜像不认 Range（直接回 200 整包），读够样本就停，不把整个包拉下来。
                var want = (int)Math.Min(buffer.Length, ProbeBytes - bytes);
                var n = await src.ReadAsync(buffer.AsMemory(0, want), timeout.Token).ConfigureAwait(false);
                if (n == 0) break;
                bytes += n;
            }
            sw.Stop();
            if (bytes == 0) return null;

            var probe = new ChannelProbe(channel, bytes, Math.Max(sw.Elapsed.TotalSeconds, 0.001));
            Log($"测速 {channel.Name}：{Mb(bytes)} / {probe.ElapsedSeconds:F2}s ≈ " +
                Humanize.Rate((long)probe.BytesPerSecond));
            return probe;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;                                          // 真取消要一路抛到 RunAsync
        }
        catch (Exception e)
        {
            Log($"测速 {channel.Name} 失败：{e.Message}");
            return null;
        }
    }

    /// <summary>只有 206 且起点、整包体积都对得上才允许续传，避免把不同文件拼在一起。</summary>
    internal static bool CanResume(HttpStatusCode status, long? rangeFrom, long? rangeLength,
                                   long resumeFrom, long publishedSize)
        => resumeFrom > 0
           && status == HttpStatusCode.PartialContent
           && rangeFrom == resumeFrom
           && (rangeLength is null || publishedSize <= 0 || rangeLength == publishedSize);

    internal static long DownloadSize(long published, long? contentLength)
    {
        if (published > MaxBytes || contentLength > MaxBytes)
            throw new InvalidDataException($"安装包超过 {MaxBytes / 1048576} MB，已中止下载");
        if (contentLength == 0)
            throw new InvalidDataException("安装包为空");
        if (published > 0 && contentLength is long actual && published != actual)
            throw new InvalidDataException($"安装包大小与发布信息不符：{actual} / {published} 字节");
        return published > 0 ? published : contentLength ?? 0;
    }

    /// <summary>
    /// 响应头和每次读取分别限时，慢速下载只要持续有进展即可继续。
    /// 带 <paramref name="resumeFrom"/> 时用 Range 续传：仅当服务器回 206 且 Content-Range
    /// 起点与本地长度一致才追加，否则从头重下；最终仍按整包体积 + SHA256 校验。
    /// </summary>
    internal async Task DownloadAsync(DownloadChannel channel, ReleaseAsset asset,
                                      string path, long resumeFrom, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, channel.Url);
        if (resumeFrom > 0) req.Headers.Range = new RangeHeaderValue(resumeFrom, null);

        HttpResponseMessage resp;
        try
        {
            using var headers = CancellationTokenSource.CreateLinkedTokenSource(ct);
            headers.CancelAfter(StallTimeout);
            resp = await SendTrustedAsync(req, headers.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // 建连超时（ConnectTimeout）在 .NET 里表现为 TaskCanceledException，不是用户取消。
            throw new IOException($"{channel.Name} 通道连接或响应超时：" +
                                  "请检查网络，或点「发布页」手动下载");
        }

        using var response = resp;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{channel.Name} 返回 HTTP {(int)response.StatusCode}（下载地址可能已过期）");

        var range = response.Content.Headers.ContentRange;
        var appending = CanResume(response.StatusCode, range?.From, range?.Length,
                                  resumeFrom, asset.Size);
        if (resumeFrom > 0 && !appending)
            Log($"{channel.Name} 不支持从 {resumeFrom} 字节续传，从头重下");

        var start = appending ? resumeFrom : 0;
        var total = appending
            ? start + (response.Content.Headers.ContentLength ?? 0)
            : DownloadSize(asset.Size, response.Content.Headers.ContentLength);
        if (total > MaxBytes)
            throw new InvalidDataException($"安装包超过 {MaxBytes / 1048576} MB，已中止下载");
        if (appending && asset.Size > 0 && total != asset.Size)
            throw new InvalidDataException($"安装包大小与发布信息不符：{total} / {asset.Size} 字节");
        lock (_gate) { _received = start; _total = total; }

        await using var src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = new FileStream(path, appending ? FileMode.Append : FileMode.Create,
                                             FileAccess.Write, FileShare.None, 81920, useAsync: true);

        var buffer = new byte[81920];
        var sw = Stopwatch.StartNew();
        var sample = Stopwatch.StartNew();
        var sampleBytes = 0L;

        while (true)
        {
            int n;
            using (var stall = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                stall.CancelAfter(StallTimeout);
                try
                {
                    n = await src.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new IOException($"{channel.Name} 通道 {StallTimeout.TotalSeconds:F0} 秒没收到数据，" +
                                          "下载卡住了（网络中断或被限速）");
                }
            }

            if (n == 0) break;

            // 体积上限：源不报 Content-Length（chunked）时没有任何上界，异常/被劫持的源
            // 可以一直写，把 %LocalAppData% 所在盘写满。500 MB 对安装包足够宽松。
            if (_received + n > MaxBytes)
                throw new InvalidDataException($"安装包超过 {MaxBytes / 1048576} MB，已中止下载");

            if (total > 0 && _received + n > total)
                throw new InvalidDataException($"安装包超过预期大小（{total} 字节）");
            await dst.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
            sampleBytes += n;

            lock (_gate) { _received += n; }

            if (sample.Elapsed.TotalSeconds >= 0.8)
            {
                var instant = sampleBytes / sample.Elapsed.TotalSeconds;
                lock (_gate)
                {
                    // 新样本权重更大：网速掉下来时 ETA 要立刻跟着变，而不是被历史数据拖住。
                    _speed = _speed <= 0 ? instant : _speed * 0.4 + instant * 0.6;
                    _eta = EstimateEta(_received, _total, _speed);
                }
                sampleBytes = 0;
                sample.Restart();
            }
        }

        lock (_gate)
        {
            // 速度只算本次实际收到的字节，别把之前续传下来的存量算进网速
            _speed = (_received - start) / Math.Max(sw.Elapsed.TotalSeconds, 0.001);
            _eta = 0;
            if (_total > 0 && _received != _total)
                throw new InvalidDataException($"下载不完整：{_received} / {_total} 字节");
            // 源没报长度且一个字节都没拿到 ⇒ 别把 0 字节的"安装包"交给提权执行
            if (_total == 0 && _received == 0)
                throw new InvalidDataException("更新源返回了 0 字节（下载地址可能已失效）");
        }
    }

    /// <summary>剩余秒数；没有总体积或没有速率时如实返回 null（界面不写"预计 0 秒"骗人）。</summary>
    private static long? EstimateEta(long received, long total, double speed)
    {
        if (total <= 0 || speed <= 0) return null;
        var remain = Math.Max(0, total - received);
        if (remain == 0) return 0;
        return (long)Math.Clamp(Math.Ceiling(remain / speed), 1, int.MaxValue);
    }

    /// <summary>
    /// 从发布附件里找 `SHA256.txt` 并取出**这个文件**那一行。取不到就返回 null（不报错）：
    /// 校验是加分项，不该让"发布忘了传校验和"变成"更新功能不可用"。
    /// </summary>
    private static async Task<string?> ExpectedHashAsync(IReadOnlyList<string> urls,
                                                         string fileName, CancellationToken ct)
    {
        foreach (var url in urls)
        {
            var hash = await HashFromAsync(url, fileName, ct).ConfigureAwait(false);
            if (hash is not null) return hash;
        }
        return null;
    }

    /// <summary>取一处 SHA256.txt 并找出**这个文件**那一行；取不到就返回 null（不报错）。</summary>
    private static async Task<string?> HashFromAsync(string url, string fileName, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !AllowedUrl(uri)) return null;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(HashTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            using var resp = await SendTrustedAsync(req, timeout.Token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                Log($"取校验和失败（HTTP {(int)resp.StatusCode}），继续试下一处");
                return null;
            }

            var text = await resp.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            if (text.Length > 64 * 1024) text = text[..(64 * 1024)];   // 只可能是两行，别被超大响应拖住

            foreach (var line in text.Split('\n'))
            {
                // 形如 `<hash>  <文件名>`；也兼容 `sha256:<hash> *<文件名>`
                var parts = line.Trim().Split([' ', '\t', '*'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                if (!string.Equals(parts[^1], fileName, StringComparison.OrdinalIgnoreCase)) continue;

                var hash = parts[0].Replace("sha256:", "", StringComparison.OrdinalIgnoreCase).Trim();
                if (hash.Length == 64 && hash.All(Uri.IsHexDigit)) return hash.ToLowerInvariant();
            }

            Log("校验和文件里没有 " + fileName + " 那一行");
            return null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Log("取校验和超时，继续试下一处");
            return null;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log("取校验和出错：" + e.Message);
            return null;
        }
    }

    /// <summary>通道属于哪家发布源（镜像模板按 URL 归属）。</summary>
    internal static FeedKind? SourceOf(DownloadChannel channel)
    {
        if (channel.Name == "GitHub") return FeedKind.GitHub;
        if (channel.Name == "Gitee") return FeedKind.Gitee;
        if (channel.Url.Contains("gitee.com", StringComparison.OrdinalIgnoreCase)) return FeedKind.Gitee;
        if (channel.Url.Contains("github.com", StringComparison.OrdinalIgnoreCase)) return FeedKind.GitHub;
        return null;
    }

    /// <summary>
    /// 换发布源就不续传：两家分开构建时断点会把不同产物拼在一起，整包校验必失败。
    /// 本地调试源（未知来源）不参与判断。
    /// </summary>
    internal static bool ShouldDropResumeOnSourceSwitch(FeedKind? prev, FeedKind? next)
        => prev is not null && next is not null && prev != next;

    /// <summary>
    /// 安装包元数据（体积等）必须和最终下载通道同源：GitHub CI 与 Gitee 本地构建可能不是同一个产物。
    /// </summary>
    internal static ReleaseAsset AssetForChannel(ReleaseAsset fallback, DownloadChannel channel,
                                                 IReadOnlyList<(FeedKind Kind, ReleaseInfo Info)> candidates)
    {
        var source = SourceOf(channel);
        var info = source is null ? null : candidates.FirstOrDefault(c => c.Kind == source).Info;
        return info?.Assets.FirstOrDefault(a =>
                   string.Equals(a.Name, fallback.Name, StringComparison.OrdinalIgnoreCase))
               ?? fallback;
    }

    /// <summary>
    /// 校验和来源要与下载通道同源优先：两家发布若各构建一次、哈希不同，拿另一家的哈希校验必然失败。
    /// 同源缺校验和时再试另一家（两边产物一致时仍可通过）。
    /// </summary>
    internal static IReadOnlyList<string> BuildHashUrls(
        ReleaseInfo latest, DownloadChannel? channel,
        IReadOnlyList<(FeedKind Kind, ReleaseInfo Info)> candidates)
    {
        var source = channel is null ? null : SourceOf(channel);
        var infos = new List<ReleaseInfo>();
        if (source is not null)
            infos.AddRange(candidates.Where(c => c.Kind == source).Select(c => c.Info));
        infos.Add(latest);
        infos.AddRange(candidates.Select(c => c.Info));

        var urls = new List<string>();
        foreach (var info in infos)
        {
            var meta = info.Assets.FirstOrDefault(a => string.Equals(a.Name, HashAssetName, StringComparison.OrdinalIgnoreCase))
                       ?? info.Assets.FirstOrDefault(a => a.Name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase)
                                                       || a.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                                                          && a.Name.Contains("SHA256", StringComparison.OrdinalIgnoreCase));
            if (meta?.Url is not { Length: > 0 } url) continue;
            if (!urls.Any(u => string.Equals(u, url, StringComparison.OrdinalIgnoreCase)))
                urls.Add(url);
        }
        return urls;
    }

    private static async Task<string> Sha256Async(string path, CancellationToken ct)
    {
        await using var fs = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>对**已经握在手上的句柄**算哈希：不重开文件，才能把校验与启动锁在同一段里。</summary>
    private static string Sha256Of(Stream stream)
        => Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();

    // ---------------------------------------------------------------- 选择 / 落点

    /// <summary>
    /// 从附件里挑安装包：优先名字带 `setup` 的 exe，其次任意 exe。
    /// **不选 zip**：绿色版包无法在本机"安装"，硬下下来只会给用户一个不知道怎么用的文件。
    /// </summary>
    private static ReleaseAsset? PickInstaller(ReleaseInfo r)
    {
        var exes = r.Assets.Where(a => a.Name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
        return exes.FirstOrDefault(a => a.Name.Contains("setup", StringComparison.OrdinalIgnoreCase))
               ?? exes.FirstOrDefault();
    }

    /// <summary>
    /// 同一安装包的所有下载地址：优先用两家 API 给的附件地址（GitHub 优先，Gitee 作回退）；
    /// 某家没给（Gitee 老接口没 size 但不缺地址）时用 tag + 文件名补一条。调试假源只用
    /// 它自己的地址，否则会莫名其妙去连真仓库。
    /// </summary>
    internal static IReadOnlyList<DownloadChannel> BuildChannels(ReleaseInfo latest, ReleaseAsset asset)
        => BuildChannels(latest, asset, UpdateChecker.Instance.Candidates,
                         UpdateChecker.SourceOverride is null);

    /// <summary>
    /// 纯函数版，便于单测：默认 GitHub 优先、Gitee 作回退；并发测速判定 GitHub 明显不可达
    /// 或明显更慢时才换 Gitee（<see cref="DownloadChannelPicker.Rank"/>）。
    /// </summary>
    internal static IReadOnlyList<DownloadChannel> BuildChannels(
        ReleaseInfo latest, ReleaseAsset asset,
        IReadOnlyList<(FeedKind Kind, ReleaseInfo Info)> found, bool allowMirrors)
    {
        var infos = found.Count > 0
            ? found.Select(f => (f.Kind, f.Info)).ToList()
            : new List<(FeedKind Kind, ReleaseInfo Info)> { (FeedKind.GitHub, latest) };

        var channels = new List<DownloadChannel>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string name, string? url, int priority)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || !AllowedUrl(uri)) return;
            if (!seen.Add(url)) return;
            channels.Add(new DownloadChannel(name, url, priority));
        }

        var priority = 0;
        foreach (var (kind, info) in infos)
        {
            var same = info.Assets.FirstOrDefault(a =>
                string.Equals(a.Name, asset.Name, StringComparison.OrdinalIgnoreCase));
            Add(ChannelName(kind), same?.Url, priority++);
        }

        if (allowMirrors)
        {
            var i = 0;
            foreach (var (name, template) in Mirrors)
            {
                if (channels.Any(c => c.Name == name)) continue;
                Add(name, string.Format(template, Uri.EscapeDataString(latest.Tag),
                                        Uri.EscapeDataString(asset.Name)), 100 + i++);
            }
        }

        // 连 API 都没给地址时至少还有最初校验过的那条（Start 已确认它是合法 https）。
        if (channels.Count == 0) Add("更新源", asset.Url, 0);
        return channels;
    }

    private static string ChannelName(FeedKind kind) => kind == FeedKind.GitHub ? "GitHub" : "Gitee";

    private static string FileNameOf(ReleaseAsset asset, ReleaseInfo latest)
    {
        var name = Path.GetFileName(asset.Name);
        if (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            name = $"QControl-{latest.Version}-setup-win-x64.exe";
        return name;
    }

    /// <summary>下载根目录（按用户，不用 ProgramData：提权进程写的是同一个用户目录，不受 ACL 影响）。</summary>
    private static string Root
    {
        get
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(local)) local = Path.GetTempPath();
            return Path.Combine(local, "Q-Control", "update");
        }
    }

    /// <summary>每个版本一个目录：`…\update\v0.2.0\QControl-0.2.0-setup-win-x64.exe`。</summary>
    private static string VersionDir(string tag)
        => Path.Combine(Root, ReleasePath.SafeVersionSegment(tag));

    /// <summary>清掉别的版本目录（每次开始新一轮下载前做，免得攒下一堆安装包）。</summary>
    private static void PruneOtherVersions(string keepDir)
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            var keep = Path.GetFullPath(keepDir).TrimEnd(Path.DirectorySeparatorChar);
            foreach (var dir in Directory.EnumerateDirectories(Root))
            {
                if (string.Equals(Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar),
                                  keep, StringComparison.OrdinalIgnoreCase)) continue;
                Directory.Delete(dir, recursive: true);
                Log("清掉旧下载：" + dir);
            }
        }
        catch (Exception e)
        {
            Log("清理旧下载失败（不影响本次）：" + e.Message);
        }
    }

    /// <summary>
    /// 清掉 `%LocalAppData%\Q-Control\update\` 下的**全部**安装包（每个版本一个目录）。
    ///
    /// <para>
    /// 时机：软件内更新装完，安装器把新程序拉起 —— 新进程启动时调一次。这时包已经进了安装目录，
    /// 留着只占磁盘（一个 2.4 MB 的 setup 加一层目录）；而它不在安装目录里，用户自己找不到，
    /// 卸载也不会带走。
    /// </para>
    /// <para>
    /// ⚠️ 安装器自己就是从那个目录里运行的：刚拉起主程序时它可能还在收尾，exe 被占用 ⇒
    ///    删不掉就**跳过**，下次启动再清 —— 不能为了删文件卡住启动。
    /// ⚠️ 只清这一个目录：用户从浏览器下载的安装包在「下载」文件夹，不归我们管。
    /// </para>
    /// </summary>
    public static void CleanupLeftoverPackages()
    {
        try
        {
            if (!Directory.Exists(Root)) return;

            var stuck = new List<string>();
            foreach (var dir in Directory.EnumerateDirectories(Root))
                if (!TryDeletePackageDir(dir)) stuck.Add(dir);

            // 安装器刚把本进程拉起来时可能还在收尾、占着自己的 exe：8 秒后补一次。
            // 只补这一轮 —— 不做成定时器，删不掉就等下次启动。
            if (stuck.Count > 0)
                _ = Task.Run(async () =>
                {
                    await Task.Delay(8_000);
                    foreach (var dir in stuck) TryDeletePackageDir(dir);
                });
        }
        catch (Exception e)
        {
            Log("清理更新包残留失败（不影响使用）：" + e.Message);
        }
    }

    /// <summary>删一个版本目录；返回 false = 这次删不掉（被占用），调用方决定要不要重试。</summary>
    private static bool TryDeletePackageDir(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return true;
            Directory.Delete(dir, recursive: true);
            Log("已清掉更新包残留：" + dir);
            return true;
        }
        catch (Exception e)
        {
            Log("更新包残留这次删不掉（稍后 / 下次启动再清）：" + e.Message);
            return false;
        }
    }

    /// <summary>
    /// 安装器会装到哪 —— 读卸载项的 `InstallLocation`（安装器自己写的），没装过就按默认路径。
    /// 顺带判断"当前这份是不是安装版"：不是的话安装会**在别处多出一份**，确认框要说清楚。
    /// </summary>
    private static (string? Dir, bool Portable) DetectTarget()
    {
        try
        {
            var def = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Q-Control");

            string? installed = null;
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\QControl");
                installed = key?.GetValue("InstallLocation") as string;
            }
            catch (Exception e)
            {
                Log("读卸载项失败（按默认路径判断）：" + e.Message);
            }

            var dir = string.IsNullOrWhiteSpace(installed) ? def : installed!.Trim().Trim('"');
            var here = Path.GetFullPath(AppContext.BaseDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var there = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
            return (there, !string.Equals(here, there, StringComparison.OrdinalIgnoreCase));
        }
        catch
        {
            return (null, false);   // 探测失败不该拦住安装：只是确认框少一句提示
        }
    }

    // ---------------------------------------------------------------- 工具

    /// <summary>
    /// 只允许从 https 下载 —— 这个包最后是要**提权执行**的，明文地址等于把提权入口交给链路上的任何人。
    ///
    /// 唯一的例外：`--update-source` 演练时允许本机回环的 http。
    /// 那条参数本来就把两个更新源都指到了假源上（见 <see cref="UpdateChecker.SourceOverride"/>），
    /// 假源只能起在 127.0.0.1 上、没有证书 —— 不放行的话"下载 / 校验 / 安装"整条链路
    /// 就只能等真发一版才能验。回环地址出不了这台机器，风险为零。
    /// </summary>
    private static bool AllowedUrl(Uri uri)
        => uri.Scheme == Uri.UriSchemeHttps
        || (uri.Scheme == Uri.UriSchemeHttp
            && uri.IsLoopback
            && UpdateChecker.SourceOverride is { Length: > 0 });

    private void SetState(string state)
    {
        lock (_gate) { _state = state; }
    }

    /// <summary>
    /// `ok` 与 `error` 必须出自**同一帧**：以前先 `Snapshot()` 再在锁外读 `_error`，
    /// 下载线程插在两步之间就会得到「ok:true 且带 error」的矛盾回包（2026-12-06 审查 B8）。
    /// Snapshot 自己也进这把锁 —— Monitor 可重入，这里拿到的仍是同一份状态。
    /// </summary>
    private JsonObject Reply()
    {
        lock (_gate)
        {
            var o = Snapshot();
            o["ok"] = _error is null;
            if (_error is not null) o["error"] = _error;
            return o;
        }
    }

    /// <summary>失败：把原因写进状态（界面靠它显示一行说明），回 ok:false。</summary>
    private JsonObject Fail(string error)
    {
        lock (_gate) { _error = error; }
        Log(error);
        return Reply();
    }

    /// <summary>
    /// 忙态拒绝：只在本次回包里说明原因，**不改共享状态**。
    ///
    /// 与 <see cref="Fail"/> 的区别：安装中再点下载、下载中再点安装，理由属于这次被拒的
    /// 请求，不属于正在跑的那条流程；写进 `_error` 会让界面轮询把正常的安装 / 下载
    /// 误报成失败（2027-01 审查）。
    /// </summary>
    private JsonObject Refuse(string error)
    {
        Log(error);
        lock (_gate)
        {
            var o = Snapshot();
            o["ok"] = false;
            o["error"] = error;
            return o;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            File.Delete(path);
            // 版本目录只为这一个文件而建：删干净了就把空目录收掉，别在 %LocalAppData% 攒一堆空壳
            if (Path.GetDirectoryName(path) is { Length: > 0 } dir
                && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
        }
        catch (Exception e) { Log("删半截文件失败：" + e.Message); }
    }

    private static string Mb(long bytes)
        => bytes >= 1048576
            ? (bytes / 1048576.0).ToString("F1", System.Globalization.CultureInfo.InvariantCulture) + " MB"
            : (bytes / 1024.0).ToString("F0", System.Globalization.CultureInfo.InvariantCulture) + " KB";

    private static void Log(string line)
    {
        try { Console.WriteLine("[update] " + line); } catch { /* 控制台没了不影响下载 */ }
        try { Logging.FileLog.Note(line); } catch { /* 日志没开也不影响下载 */ }
    }
}
