using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using QControl.Shared;

namespace QControl.Boot;

/// <summary>
/// 把控制权交给主程序：找 exe、拼命令行、起进程。
///
/// 只有一个入口 `app\QControl.exe`（WinExe）：托盘图标一起，全程没有黑框。
///
/// 参数**原样透传**：引导器自己认的开关都以 `--boot-` 打头并被提前摘掉了，
/// 剩下的（`--elevate`、`--port` 之类）统统是主程序的。
/// </summary>
internal static class Launcher
{
    public static bool TryLaunch(AppLayout layout, IReadOnlyList<string> args, out string error)
    {
        if (!layout.Found)
        {
            error = UiLoc.T("找不到主程序（QControl.exe）。\n") +
                    UiLoc.T("请把整个 zip 重新解压到一个新目录，不要只挑其中几个文件拷出来。");
            return false;
        }

        var exe = layout.MainExe!;
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = layout.AppDir,
            Arguments = JoinArguments(args),
        };

        try
        {
            Process.Start(psi);
            Log.Info(UiLoc.T("已启动主程序：") + exe + (args.Count > 0 ? " " + psi.Arguments : ""));
            error = "";
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(UiLoc.T("启动主程序失败：") + exe, ex);
            error = UiLoc.T("启动主程序失败：") + ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 观察式拉起（2027-01，普通双击才走）：等主程序写出第一份运行日志再算成功。
    ///
    /// 为什么不能只靠 <see cref="TryLaunch"/>：`Process.Start` 不等结果，运行时残缺的机器上
    /// apphost 一出来就死，引导器照样报成功——用户只看到"双击没反应"。判据见
    /// <see cref="LaunchWatch"/>（日志新增 = 起来了；秒退且零日志 = 没起来；到点还活着 = 按慢处理）。
    ///
    /// 只对**无参数**的普通启动启用：带参数的调用（`--cli`、`--elevate`、自检脚本）有自己
    /// 的退出语义，等日志反而会把 `--cli help` 这类"跑完就退、不写日志"的合法调用判成失败。
    /// </summary>
    public static bool TryLaunchWatched(AppLayout layout, out string error)
    {
        if (!layout.Found)
        {
            error = UiLoc.T("找不到主程序（QControl.exe）。\n") +
                    UiLoc.T("请把整个 zip 重新解压到一个新目录，不要只挑其中几个文件拷出来。");
            return false;
        }

        var exe = layout.MainExe!;
        var since = DateTime.Now;
        Process? p;
        try
        {
            p = Process.Start(new ProcessStartInfo(exe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = layout.AppDir,
            });
        }
        catch (Exception ex)
        {
            Log.Error(UiLoc.T("启动主程序失败：") + exe, ex);
            error = UiLoc.T("启动主程序失败：") + ex.Message;
            return false;
        }
        if (p is null)
        {
            error = UiLoc.T("启动主程序失败：") + UiLoc.T("拿不到进程句柄");
            return false;
        }

        var verdict = LaunchWatch.Watch(
            () => { try { p.Refresh(); return !p.HasExited; } catch { return true; } },
            () => LaunchWatch.LogGrewSince(LogDirs(layout), since));

        if (verdict)
        {
            Log.Info(UiLoc.T("已启动主程序（已确认运行日志在写）：") + exe);
            error = "";
            return true;
        }

        string code;
        try { code = p.HasExited ? $"退出码 {p.ExitCode}" : "进程已不在"; }
        catch { code = UiLoc.T("进程已不在"); }
        finally { try { p.Dispose(); } catch { /* 已释放 */ } }

        error = UiLoc.T($"程序启动后立即退出，没有留下任何运行日志（{code}）。");
        Log.Error(error);
        return false;
    }

    /// <summary>主程序运行日志可能在的目录（绿色版 / 安装版布局 + ProgramData）。</summary>
    internal static string[] LogDirs(AppLayout layout)
    {
        var list = new List<string>(3);
        try
        {
            if (!string.IsNullOrEmpty(layout.RootDir)) list.Add(Path.Combine(layout.RootDir, "logs"));
            if (!string.IsNullOrEmpty(layout.AppDir)) list.Add(Path.Combine(layout.AppDir, "logs"));
        }
        catch { /* 布局路径异常就用剩下的候选 */ }
        try
        {
            var common = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            if (!string.IsNullOrEmpty(common)) list.Add(Path.Combine(common, "Q-Control", "logs"));
        }
        catch { /* 拿不到 ProgramData 就只看本目录 */ }
        return list.ToArray();
    }

    /// <summary>
    /// 拼命令行。net48 的 <see cref="ProcessStartInfo"/> **没有** ArgumentList
    /// （那是 .NET Core 才有的），所以参数得自己按 Windows 的规则加引号 ——
    /// 路径里有空格时不加引号会直接当成两个参数，主程序会去读一个不存在的开关。
    /// </summary>
    private static string JoinArguments(IReadOnlyList<string> args)
    {
        if (args.Count == 0) return "";

        var sb = new StringBuilder();
        for (var i = 0; i < args.Count; i++)
        {
            if (i > 0) sb.Append(' ');
            sb.Append(Quote(args[i]));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 按 `CommandLineToArgvW` 的反解析规则加引号：反斜杠只在「后面紧跟引号」或
    /// 「位于结尾」时才需要翻倍。照抄那份规则而不是简单 `\"` 转义，
    /// 是因为参数里真可能出现 `C:\a b\` 这种以反斜杠结尾的路径。
    /// </summary>
    private static string Quote(string arg)
    {
        if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '"', '\n', '\v' }) < 0) return arg;

        var sb = new StringBuilder();
        sb.Append('"');

        for (var i = 0; i < arg.Length; i++)
        {
            var backslashes = 0;
            while (i < arg.Length && arg[i] == '\\')
            {
                i++;
                backslashes++;
            }

            if (i == arg.Length)
            {
                // 结尾的反斜杠会去转义我们刚加的收尾引号 ⇒ 全部翻倍
                sb.Append('\\', backslashes * 2);
                break;
            }

            if (arg[i] == '"')
            {
                sb.Append('\\', backslashes * 2 + 1);
                sb.Append('"');
            }
            else
            {
                sb.Append('\\', backslashes);
                sb.Append(arg[i]);
            }
        }

        sb.Append('"');
        return sb.ToString();
    }
}
