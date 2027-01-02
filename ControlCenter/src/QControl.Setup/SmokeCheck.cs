using System;
using System.Diagnostics;
using System.IO;
using QControl.Shared;

namespace QControl.Setup;

/// <summary>
/// 安装收尾的「冒烟验证」：文件装完后静默跑一次主程序，确认它**真的能起来**。
///
/// 为什么需要它（2027-01 用户报障）：.NET 下载失败 → 第二次安装报"成功"，装完软件却打不开
/// （管理员也一样）。之前的链路里"运行时检测通过 + 事务提交"就算成功，主程序能不能被
/// 运行时真正拉起来从来没人验证 —— 拉起失败（RestartAfterInstall）只写日志，安装结果照样
/// 是「安装完成」。典型根因（bootstrapper 返回 3010 要重启、hostfxr 查找被别的 dotnet 根
/// 带偏、运行时文件残缺）全都在"检测看起来正常"的盲区里。
///
/// 验证不通过时文件已经装好（事务已提交），所以**不算安装失败、不回滚**；
/// 但要把问题与自救路径讲明白，写进安装结果与日志，不再无声。
///
/// 为什么选 `--cli help`：它走到 Program.Main 最前面就返回（不建后端 / 托盘 / 窗口、
/// 不写日志、退出码 0），但必须先经过 **apphost → hostfxr → 运行时 → 托管程序集加载**
/// 全链路 —— 运行时缺失 / 残缺 / 被带偏时进程带着宿主错误码立即退出，正是要抓的信号。
/// </summary>
public static class SmokeCheck
{
    /// <summary>验证超时：冷启动 + 杀软扫描可能很慢；到点杀掉，按"能跑但慢"放行。</summary>
    public const int TimeoutMs = 15_000;

    /// <summary>
    /// 跑一次验证。<paramref name="exe"/> 不存在或进程起不来时返回失败（ExitCode=null）。
    /// 超时被杀返回 <c>Ok=true, TimedOut=true</c> —— 慢 ≠ 坏，别把慢机器误报成装坏。
    /// </summary>
    public static (bool Ok, bool TimedOut, int? ExitCode) Run(string exe, string args, int timeoutMs = TimeoutMs)
    {
        if (!File.Exists(exe))
            return (false, false, null);

        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            });
            if (p is null) return (false, false, null);

            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { /* 已经退了 */ }
                return (true, true, null);
            }
            return (p.ExitCode == 0, false, p.ExitCode);
        }
        catch
        {
            // 进程没起来（被杀软拦 / 权限问题）：与"退出码非 0"同一档，如实报失败
            return (false, false, null);
        }
    }

    /// <summary>
    /// 验证未通过时的完整说明：先给能自救的两步（重启 / 手动装运行时），再给报障材料。
    /// 纯函数（退出码 → 文案），单测直接覆盖。
    /// </summary>
    public static string Problem(int? exitCode, bool rebootRequired, bool rebootPending)
    {
        var code = exitCode is { } c
            ? $"退出码 0x{unchecked((uint)c):X8}" + (c < 0 ? $"（{c}）" : "")
            : "进程没能启动";

        var text = UiLoc.T($"主程序启动验证未通过（{code}）。程序文件已经装好，但当前环境可能暂时运行不了它。");

        if (rebootRequired || rebootPending)
            text += UiLoc.T("\n\n这次安装的 .NET 运行时（或系统本身）有挂起的重启：先重启一次系统，再打开控制中心。");
        else
            text += UiLoc.T("\n\n若控制中心打不开，请手动安装 .NET 桌面运行时后重试：")
                     + RuntimeDownload.DownloadPageUrl;
        return text;
    }
}
