using QControl.Core.Power;
using QControl.Hal.Msr;

namespace QControl.Hal.Sys;

/// <summary>
/// AMD 外部调校工具守卫：Ryzen Master / RyzenAdj / UXTU / G-Helper 等程序在跑时暂停 AMD CPU 配置写入。
///
/// 这些工具与 Q-Control 争的是同一组旋钮：它们直写 SMU 功耗限值（或改 EC 字段），
/// 与我们的 EC 覆盖不是叠加而是后写者生效；不避让就会出现"改了没生效 / 两边来回覆盖"。
/// 与 Intel 的 <see cref="ThrottleStopGuard"/> / <see cref="XtuGuard"/> 同一条规矩：
/// 只挡写入，读取照旧；查不到进程一律当"没在跑"，不能因为枚举失败把功能锁死。
/// 复用同一份 Toolhelp 快照（&lt;1 ms、不开进程句柄），1 秒缓存。
/// </summary>
public static class AmdTuningGuard
{
    private const int CacheMs = 1000;

    private static readonly object Gate = new();
    private static string? _last;
    private static long _at = long.MinValue / 2;   // 第一次一定真查

    /// <summary>正在运行的已知 AMD 调校工具名；null = 没有。</summary>
    public static string? RunningTool()
    {
        lock (Gate)
        {
            var now = Environment.TickCount64;
            if (now - _at < CacheMs) return _last;

            _at = now;
            _last = Probe();
            return _last;
        }
    }

    public static bool IsRunning() => RunningTool() is not null;

    private static string? Probe()
    {
        try
        {
            foreach (var name in ThrottleStopGuard.ProcessNames())
            {
                if (AmdTuningProcessName.ToolName(name) is { } tool) return tool;
            }
            return null;
        }
        catch
        {
            return null;
        }
    }
}
