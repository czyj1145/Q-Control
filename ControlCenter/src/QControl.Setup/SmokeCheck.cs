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
/// 2027-01 起还会把 stderr 带回来分类：是**运行时类**故障（hostfxr / 缺框架）就交给
/// 调用方自动修复运行时再验一次；程序自身的崩溃不归运行时管，不要乱修。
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
    /// <paramref name="output"/> 是 stdout+stderr 的合流（hostfxr 的宿主错误写在 stderr 上，
    /// 分类靠它）；拿不到时为 null。
    /// </summary>
    public static (bool Ok, bool TimedOut, int? ExitCode, string? Output) Run(
        string exe, string args, int timeoutMs = TimeoutMs)
    {
        if (!File.Exists(exe))
            return (false, false, null, null);

        try
        {
            var psi = new ProcessStartInfo(exe, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                // 合流重定向：宿主（apphost/hostfxr）的错误只写 stderr，分类要看内容
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return (false, false, null, null);

            // 先异步把两根管道读起来再等退出：管道缓冲塞满会把子进程卡死在写上
            var stdOut = p.StandardOutput.ReadToEndAsync();
            var stdErr = p.StandardError.ReadToEndAsync();

            if (!p.WaitForExit(timeoutMs))
            {
                try { p.Kill(); } catch { /* 已经退了 */ }
                return (true, true, null, null);
            }
            string? output;
            try { output = stdOut.Result + stdErr.Result; }
            catch { output = null; }
            return (p.ExitCode == 0, false, p.ExitCode, output);
        }
        catch
        {
            // 进程没起来（被杀软拦 / 权限问题）：与"退出码非 0"同一档，如实报失败
            return (false, false, null, null);
        }
    }

    /// <summary>
    /// 这份失败**像不像运行时类故障**（缺框架 / hostfxr 定位失败 / 运行时残缺）？
    ///
    /// 只认输出文本，不硬编码宿主退出码：hostfxr / apphost 的宿主错误一定带可读文本
    /// （"Failed to locate hostfxr"、"The required framework version … not found"、
    /// "Exiting with code 0x8000808x"……），而托管代码自己的未处理异常
    /// （"Unhandled exception" + 堆栈）不属于运行时 —— 那种修运行时没用。
    /// 输出拿不到（进程没起来 / 管道读挂了）时按"判断不了"处理，返回 false：
    /// 宁可少修一次，也不要把程序自身的崩溃归到运行时头上。
    /// </summary>
    public static bool LooksLikeRuntimeFailure(int? exitCode, string? output)
    {
        var text = output ?? "";
        if (text.Length == 0) return false;

        foreach (var marker in new[]
        {
            "hostfxr", "host_policy", "corehost",
            "failed to locate", "failed to load",
            "required framework", "framework version",
            "microsoft.windowsdesktop.app", "microsoft.netcore.app",
            "did not find any compatible framework",
            "exiting with code",
        })
        {
            if (text.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }
        return false;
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
