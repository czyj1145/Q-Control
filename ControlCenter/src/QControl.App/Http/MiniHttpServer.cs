using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace QControl.App.Http;

/// <summary>
/// 极简 HTTP/1.1 服务器（短连接）。
///
/// 为什么不用 `HttpListener`：
///   Windows 上监听端口需要 URL ACL，非管理员会话直接 `Access is denied`，
///   开发和自检都跑不起来（还得 netsh http add urlacl，多一步部署负担）。
///   `TcpListener` 绑 127.0.0.1 没这个问题。
///
/// 为什么短连接就够：
///   每个请求一个连接就够：调用方只有脚本和自检工具，界面走进程内直读、
///   不产生 HTTP 流量。不必为了 keep-alive 引入半成品状态机，
///   开销可忽略。
///
/// 请求只解析到够用的程度：请求行 + Content-Length + body。
/// 不实现 chunked / 分块上传 / 100-continue —— 本机自用，调用方都是自家脚本。
/// </summary>
internal sealed class MiniHttpServer
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan IoTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// 同时在处理的请求上限。原来每条连接都无条件 <c>Task.Run</c>，半截请求头能占 15 秒；
    /// 本机任意进程开几千条连接（无需权限）就能把内存和线程池吃光，连带界面轮询失效。
    /// 超出的连接直接关掉：调用方会立刻看到连接被拒，而不是所有请求一起变慢。
    /// </summary>
    private const int MaxConcurrentRequests = 32;

    /// <summary>慢请求阈值：单次请求总耗时达到这个毫秒数就记一行 `[http] 慢请求`。</summary>
    private const int SlowRequestMs = 1000;

    /// <summary>启动后的预热时间：这段时间里的首次快照 / 资源初始化本来就慢，不算卡顿。</summary>
    private const int SlowWarmupMs = 15_000;

    private readonly long _startedTick = Environment.TickCount64;

    private readonly TcpListener _listener;
    private readonly SemaphoreSlim _slots = new(MaxConcurrentRequests);
    private readonly Func<ApiRequest, ApiResponse> _handler;

    /// <summary>
    /// 写入口的管理员凭据取值器（null = 纯桩模式 / 自检，不做校验）。见 <see cref="ApiAuth"/>。
    /// 惰性取值是为了让调用方先绑端口、再创建凭据文件：绑定失败时不能把正在运行的实例的令牌换掉。
    /// </summary>
    private readonly Func<ApiAuth?>? _auth;

    public int Port { get; }

    /// <summary>
    /// 已经发出停机请求。Stop 之后监听器上的待接连接会以
    /// <see cref="SocketError.OperationAborted"/> 结束，后续 Accept 则抛
    /// <c>InvalidOperationException</c>；没有这一位，接连接循环会一直重进异常分支
    /// （实测每秒两行），直到进程退出（2026-12-15 审查）。
    /// </summary>
    private volatile bool _stopping;

    /// <summary>监听器是否已绑端口。绑定与开始接客分开，端口占用要早于初始化副作用暴露。</summary>
    private bool _bound;

    public MiniHttpServer(int port, Func<ApiRequest, ApiResponse> handler, Func<ApiAuth?>? auth = null)
    {
        Port = port;
        _handler = handler;
        _auth = auth;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    /// <summary>
    /// 只绑端口，不开始接客。启动路径用它把“端口被占”提前到 AppState 之前暴露；
    /// 绑上之后 <see cref="StartAccepting"/> 不能再重复调用 <c>TcpListener.Start</c>。
    /// </summary>
    public void Bind()
    {
        if (_bound) return;
        _listener.Start();
        _bound = true;
    }

    /// <summary>开始接客。必须在 <see cref="Bind"/> 成功之后调用。</summary>
    public void StartAccepting()
    {
        Bind();
        _ = Task.Run(AcceptLoopAsync);
    }

    /// <summary>兼容旧调用点：绑定 + 接客一步到位。</summary>
    public void Start() => StartAccepting();

    private async Task AcceptLoopAsync()
    {
        while (true)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
            }
            catch (ObjectDisposedException) { return; }          // 正常停机
            catch (SocketException e) when (IsShutdown(e))
            {
                // TcpListener.Stop() 关闭底层 socket 时，正在等的 Accept 抛的是
                // SocketException(OperationAborted)，不是 ObjectDisposedException。
                // 旧代码把它当瞬时错误 continue：下一次 Accept 因监听器已停抛
                // InvalidOperationException，再落进下面的通用分支每秒记一行，
                // 直到进程退出（本机实测）。停机就是停机，两条都不重试。
                return;
            }
            catch (SocketException)
            {
                // 瞬时错误继续接，但必须退避：监听器真废了（或一直报错）时，
                // 无延迟的 continue 会把一条后台线程钉在 100% CPU 上。
                if (_stopping) return;
                try { await Task.Delay(200).ConfigureAwait(false); }
                catch { return; }
                continue;
            }
            catch (Exception ex)
            {
                // 别的异常（名额信号量被释放、监听器状态异常）以前是**直接 return** ——
                // 循环静默死掉：端口还开着、进程还活着，但再也不接连接，界面只说
                // 「后端未响应」，日志里只剩一行。现在退一步：记一行、等一秒再接着接。
                // Stop 之后抛的 InvalidOperationException 也是停机，不该在这里刷日志。
                if (_stopping) return;
                Console.Error.WriteLine(Loc.T("[http] 接连接循环异常（1 秒后继续接）：") + ex);
                try { await Task.Delay(1000).ConfigureAwait(false); }
                catch { return; }
                continue;
            }

            // 先占处理名额再接下一条：名额满了就让连接留在 OS 的 listen backlog 里，
            // 不能无限起任务 —— 每条最多占 15 秒，几千条足以拖垮本进程。
            if (!await _slots.WaitAsync(0).ConfigureAwait(false))
            {
                client.Dispose();
                continue;
            }
            _ = Task.Run(async () =>
            {
                try { await HandleAsync(client).ConfigureAwait(false); }
                catch (Exception ex) { Console.WriteLine(Loc.T("[http] 处理连接时出错：") + ex); }
                finally { _slots.Release(); }
            });
        }
    }

    /// <summary>Stop 引发的 Accept 错误（含监听器已关 / 连接被取消）不再重试。</summary>
    private static bool IsShutdown(SocketException e)
        => e.SocketErrorCode is SocketError.OperationAborted
                            or SocketError.Interrupted
                            or SocketError.NotSocket
                            or SocketError.Disconnecting;

    /// <summary>
    /// 请求形状不合法（头超长 / 体过大 / 头不完整）。与 <see cref="IOException"/> 分开：
    /// 前者要回 400，后者才是"客户端真的断了、什么都不用回"。
    /// </summary>
    internal sealed class BadRequestException(string message) : Exception(message);

    /// <summary>
    /// 请求**来源**不可信（跨站 Origin / 可疑 Host / 非 JSON 的 POST）。回 403。
    /// 与 400 分开是为了让"被拒的调用方是谁"一眼能看出来（浏览器页面 vs 写错脚本）。
    /// </summary>
    internal sealed class ForbiddenException(string message) : Exception(message);

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            NetworkStream stream;
            try { stream = client.GetStream(); }
            catch { return; }                                  // 连接已经废了

            client.ReceiveTimeout = (int)IoTimeout.TotalMilliseconds;
            client.SendTimeout = (int)IoTimeout.TotalMilliseconds;

            // ---- 读请求：只有这一段的 IOException 才是「客户端断了」 ----
            ApiRequest? req;
            try
            {
                // ⚠️ ReceiveTimeout 只管同步 Socket.Receive，ReadAsync 不认它：
                //    半截请求头 / 声明了 Content-Length 却不发完 body 的连接会永久挂着。
                req = await ReadRequestAsync(stream).WaitAsync(IoTimeout).ConfigureAwait(false);
            }
            catch (BadRequestException ex)
            {
                // 这几处是**我们自己**校验失败（头太长 / 体太大 / 头不完整），
                // 不属于"客户端断线"：必须回 400，不能让连接裸关。
                // 裸关的症状是 curl `(52) Empty reply from server`、界面判"后端未响应"。
                await TryWriteAsync(stream, ApiResponse.BadRequest(ex.Message)).ConfigureAwait(false);
                return;
            }
            catch (ForbiddenException ex)
            {
                // 跨站页面 / 可疑 Host / 非 JSON 的 POST：如实回 403，别让它看起来"服务挂了"。
                await TryWriteAsync(stream, ApiResponse.Forbidden(ex.Message)).ConfigureAwait(false);
                return;
            }
            catch (IOException) { return; }
            catch (SocketException) { return; }
            catch (TimeoutException) { return; }   // 半开连接：15 秒没读完就放掉
            catch (Exception ex) { await TryWrite500(stream, ex); return; }
            if (req is null) return;                           // 空连接 / 坏请求

            // ---- 执行 handler：它自己抛的 IOException **绝不等于**客户端断线 ----
            // 早先把读请求、handler、写响应全包在一个 try 里，catch(IOException) 直接
            // 吞掉：于是历史文件被占、配置写失败、JsonNode 复用这类**后端**异常
            // 都变成空 body，界面只说「后端未响应」，日志里一条线索都没有
            //（2026-11-08 之前只给 /api/app/machine-report 单独打过补丁，根因没动）。
            var t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            ApiResponse res;
            try
            {
                res = _handler(req);
            }
            catch (Exception ex)
            {
                res = InternalError(ex);
            }
            var t1 = System.Diagnostics.Stopwatch.GetTimestamp();

            // ---- 写响应：只有这里的 IOException 才算客户端关页面 ----
            try
            {
                await WriteResponseAsync(stream, res, req.Method).WaitAsync(IoTimeout).ConfigureAwait(false);
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (TimeoutException) { }           // 对方不收了：别再占着连接
            catch (Exception ex) { await TryWrite500(stream, ex); }

            // 慢请求留一行（超过 1 秒）：界面「卡一下」「点了没反应」能直接对到具体接口，
            // 处理耗时与回写耗时分开记 —— 分得清是后端算得慢还是客户端收得慢。
            var totalMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            if (totalMs >= SlowRequestMs && Environment.TickCount64 - _startedTick >= SlowWarmupMs)
            {
                var handleMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(t0, t1).TotalMilliseconds;
                var query = string.IsNullOrEmpty(req.Query) ? "" : "?" + req.Query;
                try
                {
                    Console.WriteLine(Loc.T($"[http] 慢请求 {totalMs} ms（处理 {handleMs} / 回写 {totalMs - handleMs}）：")
                                      + $"{req.Method} {req.Path}{query} → {res.Status}");
                }
                catch { /* 控制台没了不影响响应 */ }
            }
        }
    }

    private static Task TryWrite500(NetworkStream stream, Exception ex)
        // 内部错误也要回 500，绝不让连接裸死 —— 否则界面 fetch reject，
        // 轮询连失两次就弹「后端未响应」，而后端其实活着。
        => TryWriteAsync(stream, InternalError(ex));

    /// <summary>尽力写一条错误响应；对方已经走了 / 写不出去就放弃（错误响应不再套错误响应）。</summary>
    private static async Task TryWriteAsync(NetworkStream stream, ApiResponse res)
    {
        try { await WriteResponseAsync(stream, res, "GET").ConfigureAwait(false); }
        catch { /* 连响应都写不出去，只能放弃 */ }
    }

    private static ApiResponse InternalError(Exception ex)
    {
        // ⚠️ 500 不能只出现在响应里：以前这条路径一条日志都不留，界面只说"内部错误"，
        //    而堆栈没人见过。现在每次都落一行（FileLog 的 tee 包着 Console.Out）。
        try { Console.WriteLine(Loc.T("[http] 内部错误：") + ex); } catch { /* 控制台没了不影响回包 */ }

        // ⚠️ 用序列化器拼，别手插字符串：ex.Message 里的引号 / 反斜杠 / 换行
        //    会把 JSON 拼坏，客户端拿到的是解析失败而不是一条能读的错误。
        return ApiResponse.Error(500, "内部错误：" + ex.GetType().Name + ": " + ex.Message);
    }

    // ---------------------------------------------------------------- 读请求

    internal async Task<ApiRequest?> ReadRequestAsync(Stream stream)
    {
        // 小请求只租一页以内的缓冲，长头按需扩容。归还时仍清零整个租用区。
        var buffer = ArrayPool<byte>.Shared.Rent(1024);
        try
        {
            int used = 0;
            while (used < MaxHeaderBytes)
            {
                if (used == buffer.Length)
                {
                    var larger = ArrayPool<byte>.Shared.Rent(Math.Min(MaxHeaderBytes, used * 2));
                    buffer.AsSpan(0, used).CopyTo(larger);
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                    buffer = larger;
                }
                int available = Math.Min(buffer.Length, MaxHeaderBytes) - used;
                int n = await stream.ReadAsync(buffer.AsMemory(used, available)).ConfigureAwait(false);
                if (n == 0) return used == 0 ? null : throw new BadRequestException("请求头不完整");
                // 分隔符可能横跨两次读取，最多只需回看三个字节。
                int start = Math.Max(0, used - 3);
                used += n;
                int match = buffer.AsSpan(start, used - start).IndexOf("\r\n\r\n"u8);
                if (match < 0) continue;
                int headerLength = start + match + 4;
                var (method, path, query, length) = ParseHeader(buffer.AsSpan(0, headerLength));
                // 每条连接只处理一次。即使读到了后续数据，也只解码声明长度内的正文。
                int read = Math.Min(length, used - headerLength);
                if (read == length)
                    return new(method, path, query, Encoding.UTF8.GetString(buffer, headerLength, length));

                var body = buffer;
                if (length > buffer.Length)
                    body = length <= MaxHeaderBytes ? ArrayPool<byte>.Shared.Rent(length) : new byte[length];
                buffer.AsSpan(headerLength, read).CopyTo(body);
                if (body != buffer && length <= MaxHeaderBytes)
                {
                    ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                    buffer = body;
                }
                while (read < length)
                {
                    n = await stream.ReadAsync(body.AsMemory(read, length - read)).ConfigureAwait(false);
                    if (n == 0) throw new BadRequestException($"请求体不完整（收到 {read} / {length} 字节）");
                    read += n;
                }
                return new(method, path, query, Encoding.UTF8.GetString(body, 0, length));
            }
            throw new BadRequestException("请求头超长或格式错误");
        }
        finally
        {
            // 头部可能包含认证信息，异常、断线时也应清零。
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private (string Method, string Path, string Query, int Length) ParseHeader(ReadOnlySpan<byte> bytes)
    {
        var head = Encoding.Latin1.GetString(bytes).AsSpan();
        int end = head.IndexOf("\r\n");
        var first = head[..end];
        int space = first.IndexOf(' ');
        // 请求行不合法（连"方法 路径"两段都没有）也要回 400：以前这里 `return null`，
        // 调用方直接关 socket，客户端拿到的是 `curl: (52) Empty reply` —— 而这个文件
        // 92-93 行的注释明确说了"必须回 400，不能让连接裸关"（2026-11-23 审查）。
        if (space < 0) throw new BadRequestException("请求行不合法");
        var method = first[..space].ToString().ToUpperInvariant();
        var target = first[(space + 1)..];
        int version = target.IndexOf(' ');
        if (version >= 0) target = target[..version];
        var q = target.IndexOf('?');
        var path = (q < 0 ? target : target[..q]).ToString();
        var query = q < 0 ? "" : target[(q + 1)..].ToString();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var rest = head[(end + 2)..];
        foreach (var range in rest.Split("\r\n"))
        {
            var line = rest[range];
            var c = line.IndexOf(':');
            if (c <= 0) continue;
            // 同名头只留第一份：我们只用 Content-Length / Origin 这类单值头，
            // 重复出现（请求走私的手法之一）没有合法用途。
            headers.TryAdd(line[..c].Trim().ToString(), line[(c + 1)..].Trim().ToString());
        }

        var contentLength = 0;
        // ⚠️ 只认 Content-Length。带 Transfer-Encoding 的请求一律 400：我们不解析分块体，
        //    放行的话它会走"没有 Content-Length ⇒ 空体"那条路，把一个带体的 POST
        //    当成空 body 交给写接口（与下面 Content-Length 非法同一类问题）。
        if (headers.ContainsKey("Transfer-Encoding"))
            throw new BadRequestException("不支持 Transfer-Encoding");
        if (headers.TryGetValue("Content-Length", out var clText))
        {
            // ⚠️ 非法 / 负数一律拒绝，不能静默按 0 处理：那会把"声明了 500 字节"的请求
            //    当成空体交给 handler —— 它按默认值执行硬件动作（2026-12-06 审查 B9）。
            if (!int.TryParse(clText, out contentLength) || contentLength < 0)
                throw new BadRequestException("Content-Length 非法");
        }

        GuardSource(headers, method, path, contentLength);
        GuardAuth(headers, method, path);

        if (contentLength > MaxBodyBytes) throw new BadRequestException("请求体过大（上限 4 MiB）");
        return (method, path, query, contentLength);
    }

    /// <summary>
    /// 来源校验（2026-12-06 审查 S2）。本服务以**管理员**身份常驻，而 127.0.0.1:8765
    /// 对本机任何进程、以及用户在浏览器里打开的任何页面都是可达的 —— 没有这一层，
    /// 一个第三方网页发个表单 POST 就能触发 <c>/api/ec/raw</c>、重启、装包。
    ///
    /// 挡的是**浏览器**（脚本 / 自家命令行工具本来就能以当前用户身份直接干这些事，
    /// 拦在这里只是让排障更难，所以不做 token / 令牌）：
    /// <list type="number">
    /// <item><b>Host</b> 必须是回环名 —— 防 DNS rebinding（`evil.com` 解析到 127.0.0.1
    ///   后浏览器仍会带 `Host: evil.com`）；</item>
    /// <item><b>Origin</b> 必须是本服务自己的源；浏览器对跨站 POST 一定会带它，
    ///   带 `null`（沙箱 iframe）同样拒；</item>
    /// <item><b>Sec-Fetch-Site</b> 只放行 <c>none</c>（地址栏直开）/ <c>same-origin</c>；</item>
    /// <item>带 body 的 POST 只收 <c>application/json</c>：HTML 表单只能发
    ///   urlencoded / text/plain / multipart，改不成 JSON（不需要预检的"简单请求"就此断掉）。</item>
    /// </list>
    /// 不认到的头一律按"没带"处理 —— curl / PowerShell / 安装器发的请求本来就不带这些。
    /// </summary>
    private void GuardSource(IReadOnlyDictionary<string, string> headers, string method,
                             string path, int contentLength)
    {
        // ① Host：HTTP/1.1 必带；缺了（HTTP/1.0 风格）就跳过这一条，不做硬性要求。
        if (headers.TryGetValue("Host", out var host) && !IsLoopbackAuthority(host, allowAnyPort: true))
            throw new ForbiddenException(
                $"Host 只接受 127.0.0.1 / localhost / [::1]（当前端口 {Port}）。"
                + "用网卡 IP 或域名访问一律拒绝：那是 DNS rebinding 的入口。");

        // ② Origin：存在就必须是本服务自己的源（含端口）。
        if (headers.TryGetValue("Origin", out var origin) && !IsOwnOrigin(origin))
            throw new ForbiddenException(
                $"拒绝跨站请求：Origin 不是本机控制中心（http://127.0.0.1:{Port}）。"
                + "浏览器页面不得直接调用控制接口。");

        // ③ Sec-Fetch-Site：现代浏览器会带；cross-site / same-site 都不该出现在合法调用里。
        if (headers.TryGetValue("Sec-Fetch-Site", out var site)
            && !site.Equals("none", StringComparison.OrdinalIgnoreCase)
            && !site.Equals("same-origin", StringComparison.OrdinalIgnoreCase))
            throw new ForbiddenException("拒绝跨站请求（Sec-Fetch-Site 不是 none / same-origin）");

        // ④ 带体的 POST 必须是 JSON。
        if (method == "POST" && contentLength > 0)
        {
            var ct = headers.TryGetValue("Content-Type", out var v) ? v : "";
            var semi = ct.IndexOf(';');
            var media = (semi < 0 ? ct : ct[..semi]).Trim();
            if (!media.Equals("application/json", StringComparison.OrdinalIgnoreCase))
                throw new ForbiddenException(
                    $"{path} 的请求体必须是 JSON（Content-Type: application/json），"
                    + $"收到 {(media.Length == 0 ? "（未声明）" : media)}");
        }
    }

    /// <summary>
    /// 写入口的管理员凭据校验（2026-12-06 审查 S2 的收尾）。
    ///
    /// 前面的来源校验只拦浏览器 —— 本机任意进程往 loopback 发 POST 时既没有 Origin，
    /// 也可以自己把 Content-Type 写成 JSON。真正把这条门关上的是这里：写入口要求
    /// 一个只有管理员读得到的随机令牌（见 <see cref="ApiAuth"/>）。接口清单与豁免
    /// （退出、GET 排障口）都在 <see cref="ApiAuth.RequiresToken"/> 里，别在这里另立一套。
    /// </summary>
    private void GuardAuth(IReadOnlyDictionary<string, string> headers, string method, string path)
    {
        var auth = _auth?.Invoke();
        if (auth is null) return;                                    // 纯桩 / 自检实例：不起服务也给不了硬件
        if (!ApiAuth.RequiresToken(method, path)) return;

        var given = ApiAuth.TokenOf(headers);
        if (auth.Matches(given)) return;

        throw new ForbiddenException(auth.RejectHint(path, given));
    }

    /// <summary>
    /// 这个 authority（`host[:port]`）是不是回环。`allowAnyPort` = 不关心端口
    /// （Host 头允许省略端口；Origin 则必须与本机端口一致）。
    /// `defaultPort` = 省略端口时该协议隐含的端口（http 80 / https 443）——
    /// 只在 `allowAnyPort == false` 时参与比对：`Origin: http://localhost`（省略端口）
    /// 隐含的是 80，不等于本机 8765，不能算同源（2026-12-07 审查 #3）。
    /// </summary>
    private bool IsLoopbackAuthority(string authority, bool allowAnyPort, int defaultPort = 0)
    {
        var a = authority.Trim();
        if (a.Length == 0) return false;

        string hostPart;
        string? portPart = null;
        if (a.StartsWith('['))                       // IPv6 字面量：[::1] 或 [::1]:8765
        {
            var end = a.IndexOf(']');
            if (end < 0) return false;
            hostPart = a[..(end + 1)];
            var rest = a[(end + 1)..];
            if (rest.StartsWith(':')) portPart = rest[1..];
            else if (rest.Length > 0) return false;
        }
        else
        {
            var colon = a.LastIndexOf(':');
            if (colon >= 0 && a.IndexOf(':') == colon)   // 只有一个冒号才算 host:port
            {
                hostPart = a[..colon];
                portPart = a[(colon + 1)..];
            }
            else hostPart = a;
        }

        if (portPart is { Length: > 0 })
        {
            if (!int.TryParse(portPart, out var p) || p <= 0 || p > 65535) return false;
            if (!allowAnyPort && p != Port) return false;
        }
        else if (!allowAnyPort && defaultPort != Port)
        {
            // 没写端口：按协议隐含端口比对（省略端口的 Origin 指向 80/443，不是本服务）
            return false;
        }

        return hostPart.Equals("127.0.0.1", StringComparison.OrdinalIgnoreCase)
               || hostPart.Equals("localhost", StringComparison.OrdinalIgnoreCase)
               || hostPart.Equals("[::1]", StringComparison.OrdinalIgnoreCase)
               || hostPart.Equals("::1", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Origin 是不是本服务自己的源（`http://127.0.0.1:8765` / `http://localhost:8765`）。</summary>
    private bool IsOwnOrigin(string origin)
    {
        var o = origin.Trim();
        const string http = "http://";
        const string https = "https://";
        string rest;
        int defaultPort;
        if (o.StartsWith(http, StringComparison.OrdinalIgnoreCase))
        {
            rest = o[http.Length..];
            defaultPort = 80;
        }
        else if (o.StartsWith(https, StringComparison.OrdinalIgnoreCase))
        {
            rest = o[https.Length..];
            defaultPort = 443;
        }
        else return false;                            // "null" 等一律拒

        if (rest.Contains('/')) return false;         // 带路径的 Origin 不是合法 Origin
        return IsLoopbackAuthority(rest, allowAnyPort: false, defaultPort);
    }

    // ---------------------------------------------------------------- 写响应

    private static async Task WriteResponseAsync(NetworkStream stream, ApiResponse res, string method)
    {
        var head = new StringBuilder();
        head.Append("HTTP/1.1 ").Append(res.Status).Append(' ').Append(Reason(res.Status)).Append("\r\n");
        head.Append("Content-Type: ").Append(res.ContentType).Append("\r\n");
        head.Append("Content-Length: ").Append(res.Body.Length).Append("\r\n");
        head.Append("Cache-Control: no-store\r\n");
        head.Append("Connection: close\r\n");
        // 让「这是桩」一眼可辨：curl -I 或浏览器 Network 面板都能看到
        head.Append("X-CC-Server: QControl/0.1 (P1)\r\n");
        // 只有真正回桩样本时才说"这是桩"：无条件写 1 会让真机模式下的真数据
        // 也被标注成桩（`/api/gpu/info` 以前正是这样，消费者没法分辨新旧）。
        head.Append(res.IsStub ? "X-CC-Stub: 1\r\n" : "X-CC-Stub: 0\r\n");
        // 405 必须带 Allow：只回状态码的话，调用方分不清"方法不对"和"路由没注册"。
        if (res.Allow is { Length: > 0 } allow) head.Append("Allow: ").Append(allow).Append("\r\n");
        head.Append("\r\n");

        var headBytes = Encoding.Latin1.GetBytes(head.ToString());
        await stream.WriteAsync(headBytes).ConfigureAwait(false);
        if (method != "HEAD" && res.Body.Length > 0)
            await stream.WriteAsync(res.Body).ConfigureAwait(false);
        await stream.FlushAsync().ConfigureAwait(false);
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK",
        400 => "Bad Request",
        403 => "Forbidden",
        404 => "Not Found",
        405 => "Method Not Allowed",
        // 409 是真实在用的（PostHandlers.Conflict：同一时刻只允许一个的动作），
        // 漏了它状态行会输出 `HTTP/1.1 409 Status`（2026-12-06 审查 B9）。
        409 => "Conflict",
        500 => "Internal Server Error",
        501 => "Not Implemented",
        _ => "Status",
    };

    public void Stop()
    {
        _stopping = true;
        if (_bound) _listener.Stop();
        _bound = false;
    }
}
