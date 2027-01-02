using System;
using System.IO;
using QControl.Setup;
using Xunit;

namespace QControl.Tests;

/// <summary>
/// 安装收尾冒烟验证（SmokeCheck）：
///   · Run 对真进程的行为（退出码 0 / 非 0 / 不存在的 exe）—— 用 cmd.exe 喂固定退出码；
///   · Problem 的文案分岔（带退出码、要不要提示重启、要不要提示手动装运行时）。
/// 2027-01 用户报障「.NET 下载失败 → 第二次安装成功 → 装完打不开」：装完从不验证
/// 程序能不能起来，失败全无声 —— 这组用例锁住验证行为与失败说明。
/// </summary>
public class SmokeCheckTests
{
    // ================================================================ Run

    /// <summary>cmd.exe 绝对路径（.NET 的 UseShellExecute=false 不搜 PATH，必须给全）。</summary>
    private static string Cmd => Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public void 退出码非0按失败处理并带回退出码()
    {
        var (ok, timedOut, code, output) = SmokeCheck.Run(Cmd, "/c exit 7", 30_000);
        Assert.False(ok);
        Assert.False(timedOut);
        Assert.Equal(7, code);
        Assert.NotNull(output);
    }

    [Fact]
    public void 退出码0返回成功()
    {
        var (ok, timedOut, code, output) = SmokeCheck.Run(Cmd, "/c exit 0", 30_000);
        Assert.True(ok);
        Assert.False(timedOut);
        Assert.Equal(0, code);
    }

    [Fact]
    public void 主程序不存在时如实报失败()
    {
        var (ok, timedOut, code, output) = SmokeCheck.Run(
            Path.Combine(Path.GetTempPath(), "cc-smoke-不存在-" + Guid.NewGuid().ToString("N") + ".exe"),
            "--cli help");
        Assert.False(ok);
        Assert.False(timedOut);
        Assert.Null(code);
        Assert.Null(output);
    }

    // ================================================================ LooksLikeRuntimeFailure

    [Theory]
    [InlineData("Failed to locate hostfxr library")]
    [InlineData("The required framework version 10.0.0 (x64) was not found")]
    [InlineData("Failed to load \\hostfxr.dll")]
    [InlineData("Exiting with code 0x80008083")]
    [InlineData("Microsoft.WindowsDesktop.App 10.x not found")]
    public void 宿主错误文本判为运行时类故障(string output)
        => Assert.True(SmokeCheck.LooksLikeRuntimeFailure(-2147450749, output));

    [Theory]
    [InlineData("Unhandled exception. System.IO.FileNotFoundException: xxx")]
    [InlineData("")]
    public void 程序自身崩溃或无输出不算运行时故障(string output)
        => Assert.False(SmokeCheck.LooksLikeRuntimeFailure(1, output));

    [Fact]
    public void 输出拿不到时按判断不了处理()
        => Assert.False(SmokeCheck.LooksLikeRuntimeFailure(3, null));

    // ================================================================ Problem

    [Fact]
    public void 失败说明带十六进制退出码()
    {
        var text = SmokeCheck.Problem(-2147450749, rebootRequired: false, rebootPending: false);
        Assert.Contains("0x80008083", text);          // -2147450749 = 0x80008083
        Assert.Contains("主程序启动验证未通过", text);
        Assert.Contains("程序文件已经装好", text);
    }

    [Fact]
    public void 负退出码同时带十进制()
    {
        var text = SmokeCheck.Problem(-1, rebootRequired: false, rebootPending: false);
        Assert.Contains("0xFFFFFFFF", text);
        Assert.Contains("（-1）", text);
    }

    [Fact]
    public void 进程没起来时说明启动失败()
    {
        var text = SmokeCheck.Problem(null, rebootRequired: false, rebootPending: false);
        Assert.Contains("进程没能启动", text);
    }

    [Fact]
    public void 有挂起重启时优先提示重启()
    {
        var text = SmokeCheck.Problem(1, rebootRequired: true, rebootPending: false);
        Assert.Contains("重启一次系统", text);
        Assert.DoesNotContain("手动安装", text);
    }

    [Fact]
    public void 系统本来就有挂起重启也提示重启()
    {
        var text = SmokeCheck.Problem(1, rebootRequired: false, rebootPending: true);
        Assert.Contains("重启一次系统", text);
    }

    [Fact]
    public void 无挂起重启时提示手动装运行时()
    {
        var text = SmokeCheck.Problem(1, rebootRequired: false, rebootPending: false);
        Assert.Contains("手动安装", text);
        Assert.Contains(".NET", text);
        // 官网下载页链接必须带过去，否则用户不知道去哪装
        Assert.Contains("http", text);
    }
}
