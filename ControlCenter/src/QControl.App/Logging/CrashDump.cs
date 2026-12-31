using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace QControl.App.Logging;

/// <summary>
/// 崩溃现场独立文件：<c>logs\crash-yyyyMMdd-HHmmss-fff.log</c>。
///
/// <para>
/// 为什么单落一份：主日志按天写、保留 7 天会被清掉，而且崩溃时那一大堆行里要翻到
/// 堆栈不容易。这里把异常全文 + 进程 / 系统 / 运行时长 / 内存 + 最近日志尾部收成
/// 一个文件，报障时只要这一个文件。
/// </para>
///
/// <para>
/// 文件名前缀 <c>crash-</c> 归「日志」一类：占用统计与「清理日志」都算它（见 FileLog.DirStats /
/// ClearLogs / CrashStats），关于页的日志卡在存在崩溃现场时会单列一行并可一键定位。
///  写失败返回 null，绝不影响日志兜底本身。
/// </para>
/// </summary>
internal static class CrashDump
{
    /// <summary>文件尾部带多少行主日志。</summary>
    private const int TailLines = 120;

    public static string? Write(object? exception, bool terminating)
    {
        try
        {
            var dir = FileLog.DirectoryPath;
            Directory.CreateDirectory(dir);
            var now = DateTime.Now;
            var path = Path.Combine(dir, $"crash-{now:yyyyMMdd-HHmmss-fff}.log");

            var sb = new StringBuilder();
            sb.AppendLine($"===== 崩溃现场 {now:yyyy-MM-dd HH:mm:ss} =====");
            sb.AppendLine($"版本     : {Version()}");
            sb.AppendLine($"进程     : pid={Environment.ProcessId}，线程 {Environment.CurrentManagedThreadId}"
                          + $"，IsTerminating={terminating}");
            sb.AppendLine($"系统     : {RuntimeInformation.OSDescription}（{RuntimeInformation.OSArchitecture}）"
                          + $" / {RuntimeInformation.FrameworkDescription}");
            var up = Environment.TickCount64 / 1000;
            sb.AppendLine($"运行     : 已运行 {up / 3600} 小时 {up % 3600 / 60} 分 {up % 60} 秒");
            try
            {
                using var p = Process.GetCurrentProcess();
                sb.AppendLine($"内存     : 工作集 {p.WorkingSet64 / 1024 / 1024} MB");
            }
            catch { /* 拿不到内存信息就略过这一行 */ }
            sb.AppendLine($"参数     : {SafeArguments(Environment.GetCommandLineArgs().Skip(1))}");
            sb.AppendLine($"日志文件 : {Path.GetFileName(FileLog.CurrentPath) ?? "（未启用）"}");
            sb.AppendLine();
            sb.AppendLine("----- 异常 -----");
            sb.AppendLine(exception is null ? "(null)" : exception.ToString());

            var (tail, _) = FileLog.Tail(TailLines);
            if (tail.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"----- 最近日志（末 {tail.Count} 行）-----");
                foreach (var line in tail) sb.AppendLine(line);
            }

            // 异常堆栈与旧版日志尾部也可能含有用户目录和请求头。
            File.WriteAllText(path, LogPrivacy.Redact(sb.ToString()), new UTF8Encoding(false));
            return path;
        }
        catch
        {
            return null;
        }
    }

    // 只保留已知启动开关，避免路径、自定义提示文字和未知参数进入报障文件。
    internal static string SafeArguments(IEnumerable<string> args) =>
        string.Join(" ", args.Select(arg => arg is "--tray" or "--no-open" or "--no-tray"
            or "--window" or "--show" or "--takeover" or "--stub" or "--port" or "--page"
            or "--fixtures" or "--ui-shot" or "--ui-toast" ? arg : "[hidden]"));

    /// <summary>程序版本（去掉 SourceLink 的 +hash 后缀，与关于页同一口径）。</summary>
    private static string Version()
    {
        var asm = typeof(CrashDump).Assembly;
        var ver = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                  ?? asm.GetName().Version?.ToString()
                  ?? "未标注";
        var plus = ver.IndexOf('+');
        return plus > 0 ? ver[..plus] : ver;
    }
}
