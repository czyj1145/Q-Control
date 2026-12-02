using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Xml.Linq;

namespace QControl.Core.Safety;

/// <summary>一条"上次运行期间蓝屏过"的证据。</summary>
/// <param name="At">系统记录的崩溃时刻（事件日志墙钟）。</param>
/// <param name="Code">BugcheckCode（0 = 日志没给，多半是 1001 那条）。</param>
/// <param name="Detail">给人看的一句（写进告警正文和日志）。</param>
public readonly record struct BugcheckHit(DateTimeOffset At, long Code, string Detail);

/// <summary>
/// 蓝屏探针：从**系统事件日志**里找"上次运行期间是不是蓝屏结束的"。
///
/// 为什么必须有它：`CpuPowerJournal` 的两阶段提交只管"写入后 60 秒内崩溃"。降压不稳
/// 的典型表现是**跑一阵子才崩**（负载上来才掉压），那时 pending 早就提交了，机制完全瞎。
/// GPU 超频侧的「重启后自动应用」同理 —— 不知道上次是崩的，就会把可疑值原样写回去，
/// 等于自己把地雷重新埋上。
///
/// 判据用两条系统事件（微软官方的"上次没有正常关机"证据）：
///   · `Microsoft-Windows-Kernel-Power` **41**：意外重启，`BugcheckCode ≠ 0` 才是蓝屏，
///     = 0 是断电 / 长按电源 / 硬复位 —— 这类跟超频无关，不该降级；
///   · `Microsoft-Windows-WER-SystemErrorReporting` **1001**：系统记下的 BugCheck 报告。
///
/// ⚠️ 只读事件日志，不写任何东西；读不到（被策略拦住 / 日志被清）返回 null，
///    调用方按"未知"处理 —— **未知绝不等于"崩溃过"**，否则一次权限问题就会把用户的超频关掉。
/// </summary>
public static class BugcheckProbe
{
    /// <summary>
    /// 解析 `wevtutil ... /f:xml` 的输出。**纯函数**，单测直接喂字符串。
    /// 返回 <paramref name="since"/> 之后**最早**的一条蓝屏证据；null = 该区间内没有。
    /// </summary>
    public static BugcheckHit? Parse(string? xml, DateTimeOffset since)
    {
        if (string.IsNullOrWhiteSpace(xml)) return null;

        BugcheckHit? earliest = null;
        foreach (var chunk in xml.Split("</Event>", StringSplitOptions.RemoveEmptyEntries))
        {
            if (!chunk.Contains("<Event", StringComparison.Ordinal)) continue;

            XElement el;
            try { el = XElement.Parse(chunk + "</Event>"); }
            catch { continue; }          // 半截 / 不是事件：跳过，别让一条坏记录毁掉整次探测

            var at = TimeOf(el);
            if (at is null || at.Value < since) continue;

            var id = NumberOf(el, "EventID");
            var code = NumberOf(el, "BugcheckCode");
            var fromWer = ProviderName(el)?.Contains("SystemErrorReporting", StringComparison.OrdinalIgnoreCase) == true;

            BugcheckHit? hit = id switch
            {
                // Kernel-Power 41 且 BugcheckCode 非 0 = 蓝屏；= 0 是断电/硬复位，不算
                41 when code is > 0 => new BugcheckHit(at.Value, code.Value,
                    $"Kernel-Power 41，BugcheckCode {code.Value}"),
                // WER 的 BugCheck 报告：即使没带 code 也是蓝屏
                1001 when fromWer => new BugcheckHit(at.Value, code ?? 0, "BugCheck 1001"),
                _ => null,
            };

            if (hit is { } h && (earliest is null || h.At < earliest.Value.At)) earliest = h;
        }
        return earliest;
    }

    /// <summary>
    /// 真机探测（只在启动路径调一次）。任何失败都回 null —— 读不到就当"没证据"，
    /// 让开机行为退回"照常重放"，而不是凭一个异常把用户的设定关掉。
    /// </summary>
    public static BugcheckHit? FindSince(DateTimeOffset since, int timeoutMs = 3000)
    {
        try
        {
            var psi = new ProcessStartInfo("wevtutil")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
            };
            // 参数按 ArgumentList 逐项传，不经 shell：/q: 里的方括号和星号不能被 cmd 展开
            psi.ArgumentList.Add("qe");
            psi.ArgumentList.Add("System");
            psi.ArgumentList.Add("/q:*[System[(EventID=41 or EventID=1001)]]");
            psi.ArgumentList.Add("/f:xml");
            psi.ArgumentList.Add("/c:20");
            psi.ArgumentList.Add("/rd:true");       // 最新的 20 条（只要区间内的事件，20 条绰绰有余）

            using var p = Process.Start(psi);
            if (p is null) return null;

            // 输出量很小（20 条事件，几 KB），先整段读完再等退出不会撑爆管道
            var text = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(entireProcessTree: true); } catch { /* 退出路径不抛 */ }
                return null;
            }
            return Parse(text, since);
        }
        catch
        {
            return null;    // 没有 wevtutil / 被策略拦住 / 权限不足：一律当"未知"
        }
    }

    // ---------------------------------------------------------------- 解析小工具

    private static DateTimeOffset? TimeOf(XElement el)
    {
        var attr = el.Descendants()
                       .Where(e => e.Name.LocalName == "TimeCreated")
                       .Select(e => (string?)e.Attribute("SystemTime"))
                       .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
        return attr is not null
               && DateTimeOffset.TryParse(attr, CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind, out var at)
            ? at
            : null;
    }

    /// <summary>
    /// 取一个数值：优先按元素名（`&lt;EventID&gt;`），再按 `&lt;Data Name="…"&gt;` 的属性名
    /// （事件日志的 EventData 一律长这样，元素名永远是 `Data`）。
    /// </summary>
    private static long? NumberOf(XElement el, string name)
    {
        var text = el.Descendants()
                     .Where(e => e.Name.LocalName == name
                                 || (e.Name.LocalName == "Data"
                                     && string.Equals((string?)e.Attribute("Name"), name,
                                          StringComparison.OrdinalIgnoreCase)))
                     .Select(e => e.Value)
                     .FirstOrDefault();
        if (string.IsNullOrWhiteSpace(text)) return null;

        text = text.Trim();
        // BugcheckCode 是十进制，但手工 / 别的工具导出的可能是 0x 形式
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(text.AsSpan(2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex))
            return hex;
        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    private static string? ProviderName(XElement el)
        => el.Descendants()
             .Where(e => e.Name.LocalName == "Provider")
             .Select(e => (string?)e.Attribute("Name"))
             .FirstOrDefault(s => !string.IsNullOrWhiteSpace(s));
}
