using System.Text;
using QControl.Core.Startup;

namespace QControl.App.Logging;

/// <summary>
/// 运行标记的读写与日志：启动成功写、正常退出删，启动时发现残留就打一行 WARN。
///
/// <para>
/// 文件格式与路径在 <see cref="QControl.Core.Startup.RunMarker"/>。这里只做磁盘读写与日志，
/// 读写失败都不影响启动 / 退出（标记是诊断辅料，不是功能依赖）。
/// </para>
/// </summary>
internal static class ProcessRunMarker
{
    /// <summary>
    /// 在成功监听端口之后调用：先查上一次有没有留下标记（有 ⇒ 上次没走到正常退出），
    /// 再把本次标记写进去。
    /// </summary>
    public static void Arm(string? configDir, int port, string version)
    {
        var path = RunMarker.PathFor(configDir, port);
        if (path is null) return;

        try
        {
            if (File.Exists(path))
            {
                var prev = RunMarker.Parse(File.ReadAllText(path));
                // 走标准输出而不是标准错误：这是提示性 WARN，不该带 ERR 标记、不该被
                // 自动记录当成"出现错误"去触发一段录制。
                Console.WriteLine(prev is null
                    ? Loc.T("[WARN] 上次进程未正常退出（运行标记残留但读不出内容：崩溃 / 被强杀 / 断电）")
                    : Loc.T($"[WARN] 上次进程未正常退出（{prev.Describe()}：崩溃 / 被强杀 / 断电）"));
            }
        }
        catch { /* 读不出按"没有残留"继续，别挡启动 */ }

        TryWrite(path, version);
    }

    /// <summary>
    /// 重新写入本次标记（不查残留、不打日志）：关机被取消 / 睡眠唤醒后调用 ——
    /// <see cref="Clear"/> 在系统关机让路时摘过标记，进程其实还活着，得补回来。
    /// </summary>
    public static void Keep(string? configDir, int port, string version)
    {
        var path = RunMarker.PathFor(configDir, port);
        if (path is null) return;
        TryWrite(path, version);
    }

    private static void TryWrite(string path, string version)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path,
                RunMarker.Serialize(Environment.ProcessId, version, DateTimeOffset.Now),
                new UTF8Encoding(false));
        }
        catch { /* 写不了标记只影响下次诊断，不影响运行 */ }
    }

    /// <summary>正常退出路径上删掉本次标记；只删自己这次写的（pid 对不上不碰）。</summary>
    public static void Clear(string? configDir, int port)
    {
        var path = RunMarker.PathFor(configDir, port);
        if (path is null) return;
        try
        {
            if (!File.Exists(path)) return;
            var prev = RunMarker.Parse(File.ReadAllText(path));
            if (prev is not null && prev.Pid > 0 && prev.Pid != Environment.ProcessId) return;
            File.Delete(path);
        }
        catch { /* 删不掉不影响退出 */ }
    }
}
