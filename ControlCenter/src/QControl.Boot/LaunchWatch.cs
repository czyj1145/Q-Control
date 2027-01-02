using System;
using System.IO;

namespace QControl.Boot;

/// <summary>
/// 「拉起主程序后它真的起来了吗」的判据（纯函数，单测直接覆盖）。
///
/// 2027-01 用户报障：运行时残缺的机器上，主程序（apphost）一出来就死，
/// 引导器 `Process.Start` 不等结果就返回成功——用户只看到"双击没反应"。
///
/// 判据分层（保守优先，宁可少干预）：
///   · 主程序一起来必写运行日志（`cc-*.log`），日志有新增 = 起来了；
///   · 进程在宽限期内退了且**没有任何日志** = 没起来（apphost 阶段就死了）；
///   · 到点还活着但没有日志 = 按可能只是慢处理（hostfxr 弹宿主错误对话框时进程会挂着
///     等用户点，那种情况对话框本身就在用户眼前，不需要我们再弹）。
/// </summary>
internal static class LaunchWatch
{
    /// <summary>确认窗口：冷启动 + 杀软扫描可能很慢，别把慢机器误判成起不来。</summary>
    public const int WaitMs = 10_000;

    /// <summary>轮询间隔。</summary>
    public const int PollMs = 500;

    /// <summary>
    /// 观察一次启动。返回 true = 已确认"起来"或"不该干预"；false = 确认没起来。
    /// <paramref name="alive"/>：主程序进程是否还在；拿不准（查询异常）按 true（活着）处理。
    /// <paramref name="logAppeared"/>：启动时刻之后运行日志有没有新增。
    /// </summary>
    public static bool Watch(Func<bool> alive, Func<bool> logAppeared, int waitMs = WaitMs)
    {
        var deadline = Environment.TickCount + waitMs;
        while (Environment.TickCount < deadline)
        {
            // 日志在涨就别管进程死活（--cli 之类跑完就退的调用也靠这条放行）
            if (Safe(logAppeared, false)) return true;
            if (!Safe(alive, true))
            {
                // 退出后留一拍给日志落盘（tee/缓冲），再确认一次
                if (Safe(logAppeared, false)) return true;
                return false;
            }
            System.Threading.Thread.Sleep(PollMs);
        }
        // 到点还活着：按"只是慢"放行，不干预
        return true;
    }

    /// <summary>
    /// 调观察回调并兜住异常：alive 查询挂了按"活着"（宁可少干预），
    /// 日志查询挂了按"没日志"（由进程存活兜底）。
    /// </summary>
    private static bool Safe(Func<bool> probe, bool onThrow)
    {
        try { return probe(); }
        catch { return onThrow; }
    }

    /// <summary>
    /// <paramref name="dirs"/> 里任何 `cc-*.log` 的最后写入时间晚于 <paramref name="since"/>？
    /// 目录不存在 / 读不了都算 false（判据拿不到就退回"没有"，由进程存活兜底）。
    /// </summary>
    public static bool LogGrewSince(string[] dirs, DateTime since)
    {
        foreach (var dir in dirs)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "cc-*.log"))
                {
                    try { if (File.GetLastWriteTime(f) >= since) return true; }
                    catch { /* 单个文件读不了就算了 */ }
                }
            }
            catch { /* 目录枚举失败换下一个 */ }
        }
        return false;
    }
}
