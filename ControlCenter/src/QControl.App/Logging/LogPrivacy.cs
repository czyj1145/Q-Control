using System.Text.RegularExpressions;

namespace QControl.App.Logging;

internal static partial class LogPrivacy
{
    // 仅在写入文本日志时处理，保留目录以下的文件名、堆栈行号和后续日志行。
    internal static string Redact(string text)
    {
        if (text.Contains("Users", StringComparison.OrdinalIgnoreCase))
            text = ProfilePath().Replace(text, "%USERPROFILE%");
        if (text.Contains("X-QC-Token", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Authorization", StringComparison.OrdinalIgnoreCase))
            text = CredentialHeader().Replace(text, "$1 [hidden]");
        return text;
    }

    [GeneratedRegex("""[a-z]:[\\/]+Users[\\/]+[^\\/\r\n"<>|:*?]+""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProfilePath();

    [GeneratedRegex(@"(\b(?:X-QC-Token|Authorization)[ \t]*[:=])[^\r\n]*",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CredentialHeader();
}
