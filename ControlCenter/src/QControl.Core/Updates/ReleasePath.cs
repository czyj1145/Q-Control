namespace QControl.Core.Updates;

/// <summary>
/// 把上游 release 的 tag 变成可安全用作**单级目录名**的段。
/// </summary>
/// <para>
/// 更新包落在 `%LocalAppData%\Q-Control\update\&lt;tag&gt;\`。这里的 tag 来自网络响应，
/// 不能直接用 Path.GetInvalidFileNameChars 过滤：Windows 上句点不是非法字符，
/// `..` / `release/../evil` 这类 tag 会拼出逃出 update 目录的路径。
/// Git 的 tag 本来也允许斜杠，所以必须按白名单重写，不能只replace非法字符。
/// </para>
/// <remarks>
/// 只保留 ASCII 字母数字、短横线与下划线，其余一律换成下划线；
/// 全空（比如 tag 就是 `..`）退回 `latest`。目录名只是内部暂存位置，
/// 换个写法不影响版本号显示与下载链接。
/// </remarks>
public static class ReleasePath
{
    public static string SafeVersionSegment(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return "latest";

        var chars = tag.Trim().Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray();
        var safe = new string(chars).Trim('_');
        return safe.Length == 0 ? "latest" : safe;
    }
}
