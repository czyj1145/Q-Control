using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using QControl.App.Http.Contract;

namespace QControl.App.Http;

/// <summary>
/// 在线模式下某一端点暂时读不到数据时，按**该端点的契约**给出的缺测表达。
///
/// 为什么必须有这一层（2026-12-21）：以前 Router 的真数据源取不到就落回
/// `tests/fixtures/*.json` —— 那是 2026-10-18 抓的旧快照，带着当时的温度、转速、
/// 驱动版本。把它当实时数据回出去，界面显示的是一台机器半年前的状态，比"不显示"
/// 更坏。项目规矩是"宁慢不显示错的"：缺测就如实说缺测，绝不拿旧快照冒充。
///
/// 缺测表达的形状**逐字段取自契约 DTO**（反射空实例 + JsonSerializer），
/// 所以字段名与 `--selftest` 冻结的 DTO 一致，多一个、少一个都会被契约自检抓住。
/// 值一律为 null / false / 空数组：调用方照契约解析，界面按 null 整行隐藏。
///
/// 与桩数据的区别：
///   · 桩模式（显式 `--stub` / 无真数据源）：回放 fixtures，X-CC-Stub: 1；
///   · 在线缺测：回这里，X-CC-Stub: 0，值是缺测而不是旧值。
/// </summary>
internal static class MissingContract
{
    /// <summary>GET 端点 → 契约 DTO 类型（与 Program.SelfTest.Cases 同源）。</summary>
    private static readonly Dictionary<string, Type> Dtos = new(StringComparer.Ordinal)
    {
        ["/api/status"] = typeof(StatusDto),
        ["/api/hardware"] = typeof(HardwareDto),
        ["/api/history"] = typeof(HistoryDto),
        ["/api/power/plans"] = typeof(PowerPlansDto),
        ["/api/fancurve"] = typeof(FanCurveStateDto),
        ["/api/gpu/info"] = typeof(GpuInfoDto),
        ["/api/gpu/oc"] = typeof(GpuOcStateDto),
        ["/api/app/settings"] = typeof(AppSettingsDto),
        ["/api/vendor/state"] = typeof(VendorStateDto),
        ["/api/osd"] = typeof(OsdStateDto),
        ["/api/device"] = typeof(DeviceReportDto),
        ["/api/model"] = typeof(ModelViewDto),
        ["/api/app/about"] = typeof(AboutDto),
        ["/api/app/log/usage"] = typeof(LogUsageDto),
        ["/api/app/update"] = typeof(UpdateDto),
        ["/api/automation"] = typeof(AutomationDto),
    };

    /// <summary>
    /// 没有冻结 DTO 的诊断口：按各自契约的顶层键手写缺测表达。
    /// 这些端点原本就带 `ok` / `available` 字段表达可用性，缺测时把该字段置 false。
    /// </summary>
    private static readonly Dictionary<string, string> HandWritten = new(StringComparer.Ordinal)
    {
        ["/api/power/cpu-limit"] = """
            {"ok":true,"pl_available":false,"volt_available":false,"source":"none","cpu_vendor":null,"pl1_w":null,"pl2_w":null,"pl1_enabled":null,"pl2_enabled":null,"locked":false,"tune_reason":"实时数据暂不可用","core_offset_mv":null,"cache_offset_mv":null,"gt_offset_mv":null}
            """,
        ["/api/camera"] = """{"ok":true,"on":false,"found":0,"devices":[]}""",
        ["/api/debug/pawnio"] = """{"ok":false,"available":false,"reason":"实时数据暂不可用"}""",
        ["/api/debug/mem"] = """{"ok":false,"error":"实时数据暂不可用"}""",
        ["/api/debug/acpi"] = """{"ok":false,"dir":null,"bytes":0,"has_dsdt":false,"tables":[],"error":"实时数据暂不可用"}""",
        ["/api/debug/ecram"] = """{"ok":false,"error":"实时数据暂不可用"}""",
        ["/api/guard"] = """{"ok":true,"enabled":true,"level":"unknown","alarms":[],"events":[],"error":"实时数据暂不可用"}""",
    };

    // HTTP 线程并发取缺测响应：普通 Dictionary 的懒写入会互相破坏（丢条目 / 抛异常），
    // 用并发字典让首次构造只发生一次、后续命中无锁读。
    private static readonly ConcurrentDictionary<string, byte[]> Cache = new(StringComparer.Ordinal);

    /// <summary>
    /// 取该端点的缺测表达。返回 null = 这个端点没有注册契约（不该发生，
    /// 真数据源里注册了的路径都在这里有对应项）。
    /// </summary>
    public static byte[]? Body(string path)
    {
        if (Cache.TryGetValue(path, out var cached)) return cached;

        byte[]? body = null;
        if (Dtos.TryGetValue(path, out var dto))
        {
            // 按 DTO 形状递归造一棵"缺测树"：字段名逐字取自契约，标量值 null/false，
            // 对象子段保留嵌套形状（不能是 null —— 界面读 status.gpu.available 会崩），
            // List 给空数组。这样缺测响应既能被 DTO 契约解析，界面按 null 整行隐藏。
            var shape = ShapeOf(dto);
            if (path == "/api/status" && shape is JsonObject status)
            {
                // GPU 取不到：available=false 是明确信号，界面据此收起整块（不是没这个键）。
                if (status["gpu"] is JsonObject gpu) gpu["available"] = false;
                if (status["ec"] is JsonObject ec) ec["link_state"] = "unavailable";
                if (status["env"] is JsonObject env) env["admin"] = false;
                // 空数组比 null 更贴合"没有列表项"的契约语义。
                status["vendor"] = new JsonArray();
                status["disk_info"] = new JsonArray();
            }
            body = System.Text.Encoding.UTF8.GetBytes(
                shape?.ToJsonString(ApiResponse.JsonOptions) ?? "{}");
        }
        else if (HandWritten.TryGetValue(path, out var literal))
        {
            body = System.Text.Encoding.UTF8.GetBytes(literal);
        }

        if (body is not null) Cache[path] = body;
        return body;
    }

    /// <summary>这个端点有没有缺测契约（供自检遍历所有 GET 端点核对覆盖）。</summary>
    public static bool Covers(string path) => Dtos.ContainsKey(path) || HandWritten.ContainsKey(path);

    /// <summary>有 DTO 契约的端点数（自检报告用）。</summary>
    public static int ContractCount => Dtos.Count;

    /// <summary>
    /// 契约自检：每个有 DTO 的端点，缺测表达必须能被该 DTO 无损往返
    /// （字段名集合一致），否则 DTO 加了字段、缺测树却没跟上就会漏字段给界面。
    /// 返回 (端点, 问题描述)；全部通过返回空。
    /// </summary>
    public static IReadOnlyList<(string Path, string Problem)> SelfCheck()
    {
        var problems = new List<(string, string)>();
        foreach (var (path, dto) in Dtos)
        {
            var body = Body(path);
            if (body is null)
            {
                problems.Add((path, "没有缺测表达"));
                continue;
            }
            try
            {
                // 缺测表达 → DTO → JSON：字段名必须集合一致（值 null 允许）。
                var original = JsonNode.Parse(body) as JsonObject;
                var obj = JsonSerializer.Deserialize(body, dto, ApiResponse.JsonOptions);
                var round = JsonSerializer.Serialize(obj, dto, ApiResponse.JsonOptions);
                var back = JsonNode.Parse(round) as JsonObject;
                var a = original?.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal)
                        ?? Enumerable.Empty<string>();
                var b = back?.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal)
                        ?? Enumerable.Empty<string>();
                if (!a.SequenceEqual(b, StringComparer.Ordinal))
                    problems.Add((path, $"缺测字段与 DTO 不一致：{string.Join(",", a.Except(b))} / {string.Join(",", b.Except(a))}"));
            }
            catch (Exception e)
            {
                problems.Add((path, $"{e.GetType().Name}: {e.Message}"));
            }
        }
        return problems;
    }

    /// <summary>
    /// 按 DTO 的 JsonPropertyName 递归造一棵形状齐全、值为缺测的 JsonNode 树。
    /// · 自定义 class → 递归生成其属性（保留嵌套对象，不能是 null）；
    /// · List / 数组 → 空数组（契约里"列表为空"的语义）；
    /// · JsonElement / Nullable / 标量 → null（界面按 null 整行隐藏）；
    /// · 非 nullable 的 bool/int 等 → null 也不违反契约：DTO 属性多为可空，
    ///   反序列化时 null 落到可空字段；个别值类型在缺省时由序列化器处理。
    /// </summary>
    private static JsonNode? ShapeOf(Type type)
    {
        if (type == typeof(string) || type == typeof(JsonElement) || type.IsValueType)
            return null;
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(List<>))
            return new JsonArray();
        if (type.IsArray) return new JsonArray();

        var obj = new JsonObject();
        foreach (var prop in type.GetProperties())
        {
            var name = prop.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonPropertyNameAttribute), false)
                           .OfType<System.Text.Json.Serialization.JsonPropertyNameAttribute>()
                           .FirstOrDefault()?.Name ?? prop.Name;
            obj[name] = ShapeOf(prop.PropertyType);
        }
        // bool 字段在缺测里给 false（契约里它们表达可用性，null 有时会被界面判成异常）。
        // 在 status 顶层几个明确的"可用性"标志上单独覆盖，见 Body() 里对 gpu 的处理。
        return obj;
    }
}
