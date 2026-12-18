using System.Globalization;
using System.Text.Json.Nodes;

namespace QControl.Core.Startup;

/// <summary>残留的运行标记：上一次进程写下的记录（pid / 版本 / 启动时间）。</summary>
/// <param name="Pid">上一次进程的 pid；读不出时为 0。</param>
/// <param name="Version">上一次进程的程序版本；读不出时为空串。</param>
/// <param name="Started">上一次进程的启动时间（本地时间带时区，原样字符串）；读不出时为空串。</param>
public sealed record PreviousRun(long Pid, string Version, string Started)
{
    /// <summary>写进日志的一句话：缺的字段说"未知"，不硬编。</summary>
    public string Describe()
    {
        var who = Pid > 0 ? $"pid={Pid}" : "pid 未知";
        var ver = string.IsNullOrEmpty(Version) ? "版本未知" : $"版本 {Version}";
        var at = string.IsNullOrEmpty(Started) ? "启动时间未知" : $"启动于 {Started}";
        return $"{who}，{ver}，{at}";
    }
}

/// <summary>
/// 进程运行标记（<c>&lt;配置目录&gt;\state\running-&lt;port&gt;.json</c>）：进程成功监听端口后写入，
/// 走到正常退出时删除。
///
/// <para>
/// 为什么需要：托管异常兜底（AppDomain.UnhandledException）只覆盖能被 CLR 接住的异常。
/// 栈溢出、原生代码访问冲突、内存不足、断电或被强杀都不经过它，日志会断在最后一行，
/// 看不出是崩溃还是正常结束。下次启动时发现标记还在，就说明上一次没走到正常退出。
/// </para>
///
/// <para>
/// 按端口分文件：同一台机器上并行跑两个端口（调试用）互不影响。文件读不出内容时
/// 调用方要按"有残留但细节未知"处理，不能因为文件坏了就当它不存在。
/// </para>
/// </summary>
public static class RunMarker
{
    /// <summary>标记文件名：按端口区分。</summary>
    public static string FileName(int port) => $"running-{port}.json";

    /// <summary>标记文件位置；拿不到配置目录时返回 null（没有可写的地方）。</summary>
    public static string? PathFor(string? configDir, int port)
        => string.IsNullOrEmpty(configDir) ? null : Path.Combine(configDir, "state", FileName(port));

    /// <summary>本次启动要写进去的内容（本地时间带时区，与其它状态文件一致）。</summary>
    public static string Serialize(int pid, string version, DateTimeOffset started) =>
        new JsonObject
        {
            ["pid"] = pid,
            ["version"] = version,
            ["started"] = started.ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
        }.ToJsonString();

    /// <summary>
    /// 解析残留标记；空 / 坏 / 认不出返回 null —— 调用方据此区分"没有残留"（文件不存在）
    /// 与"有残留但读不出"（文件在、解析失败）。
    /// </summary>
    public static PreviousRun? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return null;
            var pid = o["pid"] is JsonValue pv && pv.TryGetValue<long>(out var p) ? p : 0;
            var version = o["version"] is JsonValue vv && vv.TryGetValue<string>(out var v) ? v : "";
            var started = o["started"] is JsonValue sv && sv.TryGetValue<string>(out var s) ? s : "";
            if (pid <= 0 && version.Length == 0 && started.Length == 0) return null;
            return new PreviousRun(pid, version, started);
        }
        catch
        {
            return null;
        }
    }
}
