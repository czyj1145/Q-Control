using QControl.Shared;

namespace QControl.Tests;

/// <summary>
/// 安装器写入 / 主程序读取的静默安装状态文件。字段写错或过期判断失效，
/// 界面要么看不到真实步骤，要么被上一次安装的失败结果误伤。
/// </summary>
[Collection("update-handoff")]
public class InstallStatusTests : IDisposable
{
    private readonly string _dir;

    public InstallStatusTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "qc-install-status-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
        UpdateHandoff.DirectoryOverride = _dir;
    }

    public void Dispose()
    {
        UpdateHandoff.DirectoryOverride = null;
        try { Directory.Delete(_dir, recursive: true); }
        catch { /* 临时目录删不掉不影响测试结论 */ }
    }

    [Fact]
    public void 步骤与最终结果能读回来_含多行失败原因()
    {
        InstallStatus.Start(4321, "0.5.3", "正在启动安装程序…");
        InstallStatus.Step(75, "正在停止已运行的控制中心…");
        InstallStatus.Finish(false, "安装失败", "控制中心正在运行：\n\n本次安装没有改动现有版本");

        var s = InstallStatus.Read();
        Assert.NotNull(s);
        Assert.Equal(4321, s!.Pid);
        Assert.Equal(75, s.Stage);
        Assert.Equal("安装失败", s.Text);
        Assert.Equal("0.5.3", s.Version);
        Assert.True(s.Done);
        Assert.False(s.Ok);
        Assert.Equal("控制中心正在运行：\n\n本次安装没有改动现有版本", s.Error);
        Assert.NotEqual(DateTime.MinValue, s.Started);
        Assert.NotEqual(DateTime.MinValue, s.Updated);
    }

    [Fact]
    public void 新一次安装会覆盖上一次的失败结果()
    {
        InstallStatus.Start(1, "0.5.3", "开始");
        InstallStatus.Finish(false, "安装失败", "上一次失败");

        InstallStatus.Start(2, "0.5.4", "开始");
        var s = InstallStatus.Read();
        Assert.NotNull(s);
        Assert.Equal(2, s!.Pid);
        Assert.Equal("0.5.4", s.Version);
        Assert.False(s.Done);
        Assert.Null(s.Error);
    }

    [Fact]
    public void 成功后Done为真且无错误()
    {
        InstallStatus.Start(7, "0.5.3", "开始");
        InstallStatus.Step(100, "正在写入卸载程序…");
        InstallStatus.Finish(true, "安装完成", null);

        var s = InstallStatus.Read();
        Assert.NotNull(s);
        Assert.True(s!.Done);
        Assert.True(s.Ok);
        Assert.Null(s.Error);
    }

    [Fact]
    public void Clear删掉状态文件后再读返回空()
    {
        InstallStatus.Start(1, "0.5.3", "开始");
        Assert.NotNull(InstallStatus.Read());

        InstallStatus.Clear();
        Assert.Null(InstallStatus.Read());
    }

    [Fact]
    public void 超过两小时的旧状态当作没有()
    {
        InstallStatus.Start(1, "0.5.3", "开始");
        var path = InstallStatus.FilePath;
        var lines = File.ReadAllLines(path)
            .Select(l => l.StartsWith("started=", StringComparison.Ordinal)
                         || l.StartsWith("updated=", StringComparison.Ordinal)
                ? l[..l.IndexOf('=')] + "=" + DateTime.Now.AddHours(-3).ToString("o")
                : l)
            .ToArray();
        File.WriteAllLines(path, lines);

        Assert.Null(InstallStatus.Read());
    }
}
