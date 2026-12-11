using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace QControl.App.Http;

/// <summary>
/// 进来的一个请求。
/// <param name="InProcess">
/// 这个请求是**进程内**直接调 <c>PostHandlers</c> 造出来的（WPF 界面 / 自检），
/// 不是从 127.0.0.1 的 socket 上收来的。差别只在"调用方身份可信不可信"：
/// 界面已经握在用户手里、能自己做另存为对话框，而任何本机进程都能往 HTTP 口发同样的 JSON。
/// 需要区分来源的端点（如历史导出允许任意路径）必须以它为准，别拿请求体来自证清白。
/// </param>
internal sealed record ApiRequest(string Method, string Path, string Query, string Body,
                                 bool InProcess = false);

/// <summary>要回出去的响应。Body 是已经编码好的字节，避免每处重复处理编码。</summary>
/// <param name="IsStub">
/// 这份 body 是不是 `tests/fixtures` 里的桩样本。只影响响应头 `X-CC-Stub` ——
/// ⚠️ 以前这个头**无条件写 1**，于是真机模式下拿到的真数据（`/api/status`、
/// `/api/gpu/info` …）也被标成"桩"，谁拿它判断数据真伪就会全信错。
/// </param>
/// <param name="Allow">405 的 `Allow` 响应头（这条路径到底支持哪些方法）。其余状态用不到。</param>
internal sealed record ApiResponse(int Status, string ContentType, byte[] Body, bool IsStub = false,
                                   string? Allow = null)
{
    public const string JsonContentType = "application/json; charset=utf-8";

    /// <summary>
    /// JSON 响应的序列化选项。
    ///
    /// ⚠️ `UnsafeRelaxedJsonEscaping` **必须**加：默认编码器会把中文转成 `\u4E2D`，
    ///    这里也是原样输出中文，不转义成 \uXXXX。
    ///    不加这行，A/B 逐字节对比会满屏差异，虽然界面能解析，但"契约一致"无从验证。
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.Never,
        WriteIndented = false,
    };

    public static ApiResponse Json(string json, int status = 200)
        => new(status, JsonContentType, Encoding.UTF8.GetBytes(json));

    public static ApiResponse Json<T>(T value, int status = 200)
        => Json(JsonSerializer.Serialize(value, JsonOptions), status);

    /// <summary>
    /// 「这个端点存在，但还没接上实现」。
    ///
    /// 为什么用 501 而不是先回个假的 `{ok:true}`：
    ///   界面写操作一律判 `r.get("ok")`，回 true 等于告诉用户"已生效"，
    ///   而实际上什么都没做 —— 那正是本项目最忌讳的"显示错的东西"。
    ///   501 + 明确文案，谁看都不会误会。
    /// </summary>
    public static ApiResponse Unimplemented(string method, string path)
        => Json(JsonSerializer.Serialize(new
        {
            ok = false,
            error = $"{method} {path} 尚未实现（端点已冻结，但没有接上实现）",
        }, JsonOptions), 501);

    /// <summary>
    /// POST 未知接口的 404。
    ///
    /// ⚠️ GET 和 POST 的 404 **形状不同**，这是既有契约，不能统一：
    ///   POST 回 {"ok":false,"error":"未知接口"} + 404；
    ///   GET  回一张 **HTML** 错误页。
    ///   统一成 JSON 会让 GET 的 404 与契约不一致（P7 逐字节 diff 时会冒出来）。
    /// </summary>
    public static ApiResponse NotFoundJson()
        => Json("""{"ok":false,"error":"未知接口"}""", 404);

    /// <summary>GET 非 /api/ 路径的 404：HTML（契约要求，别改成 JSON）。</summary>
    public static ApiResponse NotFoundHtml()
        => new(404, "text/html; charset=utf-8", Encoding.UTF8.GetBytes(NotFoundHtmlBody));

    private const string NotFoundHtmlBody =
        "<!DOCTYPE HTML><html><head><title>404 Not Found</title></head>"
        + "<body><h1>Not Found</h1>"
        + "<p>The requested URL was not found on this server.</p>"
        + "</body></html>";

    public static ApiResponse BadRequest(string error)
        => Json(JsonSerializer.Serialize(new { ok = false, error }, JsonOptions), 400);

    /// <summary>
    /// 路径注册了、但方法不对（405）。`Allow` 头必须一起给 —— 只回状态码的话，
    /// 调用方只能靠猜"是不是路由没注册"，排障会跑偏。
    /// </summary>
    public static ApiResponse MethodNotAllowed(string method, string path, string allow)
        => new(405, JsonContentType,
               Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
               {
                   ok = false,
                   error = $"{method} {path} 不支持这个方法（可用：{allow}）",
               }, JsonOptions)),
               Allow: allow);

    /// <summary>
    /// 请求来源不可信（跨站 `Origin` / 可疑 `Host` / 非 JSON 的 POST）。
    ///
    /// 用 403 而不是 400：这是「我不给这条请求办事」，不是「请求形状看不懂」。
    /// 错误文案里**不复述**收到的 Origin / Host —— 那些是调用方给的字符串，
    /// 只说明允许什么，别把不可信内容原样弹回去。
    /// </summary>
    public static ApiResponse Forbidden(string error)
        => Json(JsonSerializer.Serialize(new { ok = false, error }, JsonOptions), 403);
}

/// <summary>一个被冻结的端点（用于自检与文档，不参与分发）。</summary>
internal sealed record EndpointSpec(string Method, string Path, string Notes);
