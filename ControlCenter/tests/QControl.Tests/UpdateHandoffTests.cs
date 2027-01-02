using QControl.Shared;

namespace QControl.Tests;

/// <summary>
/// 主程序与安装器之间的自动更新交接文件。这个文件写错格式或过期判断失效，
/// 用户点完安装要么程序不回来，要么几天后被一条陈旧的"更新成功"烦到。
/// </summary>
[Collection("update-handoff")]
public class UpdateHandoffTests : IDisposable
{
    private readonly string _dir;

    public UpdateHandoffTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "qc-handoff-" + Guid.NewGuid().ToString("N"));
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
    public void 标记写完能读回来_再删就没了()
    {
        UpdateHandoff.WriteMarker(@"C:\Users\me\AppData\Local\Q-Control\update\setup.exe", "v0.2.3");
        var m = UpdateHandoff.ReadMarker();

        Assert.NotNull(m);
        Assert.Equal("v0.2.3", m!.Version);
        Assert.EndsWith("setup.exe", m.Installer);

        UpdateHandoff.DeleteMarker();
        Assert.Null(UpdateHandoff.ReadMarker());
    }

    [Fact]
    public void 路径里带等号也不会被截断()
    {
        UpdateHandoff.WriteMarker(@"D:\a=b\setup.exe", "v1");
        var read = UpdateHandoff.ReadMarker();
        Assert.Equal(@"D:\a=b\setup.exe", read!.Installer);
    }

    [Fact]
    public void 结果只提示一次()
    {
        UpdateHandoff.WriteResult(true, "v0.2.3", null);
        var r = UpdateHandoff.ConsumeResult();

        Assert.NotNull(r);
        Assert.True(r!.Ok);
        Assert.Equal("v0.2.3", r.Version);
        Assert.Null(r.Error);
        Assert.Null(UpdateHandoff.ConsumeResult());
    }

    [Fact]
    public void 失败原因原文带回来()
    {
        UpdateHandoff.WriteResult(false, "v0.2.3", "SHA256 对不上");
        var r = UpdateHandoff.ConsumeResult();
        Assert.False(r!.Ok);
        Assert.Equal("SHA256 对不上", r.Error);
    }

    [Fact]
    public void 装前版本写进结果能读回来()
    {
        UpdateHandoff.WriteResult(true, "v0.3.3", null, "0.3.2");
        var r = UpdateHandoff.ConsumeResult();

        Assert.Equal("0.3.2", r!.FromVersion);
        Assert.True(UpdateHandoff.IsNewer(r.Version, r.FromVersion!));
    }

    [Fact]
    public void 降级与同版重装都不算更新()
    {
        Assert.False(UpdateHandoff.IsNewer("0.3.2", "0.3.3"));
        Assert.False(UpdateHandoff.IsNewer("0.3.2", "0.3.2"));
        Assert.True(UpdateHandoff.IsNewer("v0.3.3", "0.3.2"));
        Assert.True(UpdateHandoff.IsNewer("0.3.3+abc123", "0.3.2"));
        // 读不出版本号时宁可不弹，也不能把降级说成成功
        Assert.False(UpdateHandoff.IsNewer("bad", "0.3.2"));
        Assert.False(UpdateHandoff.IsNewer("0.3.3", ""));
    }

    [Fact]
    public void 半小时前的标记当过期并清掉()
    {
        UpdateHandoff.WriteMarker("setup.exe", "v0.2.3");
        var path = Path.Combine(_dir, "silent-install.marker");
        Expire(path, -31);

        Assert.Null(UpdateHandoff.ReadMarker());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void 昨天的结果不再弹给用户()
    {
        UpdateHandoff.WriteResult(true, "v0.2.3", null);
        var path = Path.Combine(_dir, "silent-install.result");
        Expire(path, -25 * 60);

        Assert.Null(UpdateHandoff.ConsumeResult());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void 没有时间或时间写坏的标记按过期清掉()
    {
        var path = Path.Combine(_dir, "silent-install.marker");

        File.WriteAllLines(path, ["installer=setup.exe", "version=v0.2.3"]);
        Assert.Null(UpdateHandoff.ReadMarker());
        Assert.False(File.Exists(path));

        File.WriteAllLines(path, ["installer=setup.exe", "version=v0.2.3", "at=坏时间"]);
        Assert.Null(UpdateHandoff.ReadMarker());
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void 没有时间的结果不会弹给用户()
    {
        UpdateHandoff.WriteResult(true, "v0.2.3", null);
        var path = Path.Combine(_dir, "silent-install.result");
        File.WriteAllLines(path, ["ok=true", "version=v0.2.3"]);

        Assert.Null(UpdateHandoff.ConsumeResult());
        Assert.False(File.Exists(path));
    }

    private static void Expire(string path, int minutes)
    {
        var lines = File.ReadAllLines(path);
        for (var i = 0; i < lines.Length; i++)
            if (lines[i].StartsWith("at=", StringComparison.Ordinal))
                lines[i] = "at=" + DateTime.Now.AddMinutes(minutes)
                                            .ToString("o", System.Globalization.CultureInfo.InvariantCulture);
        File.WriteAllLines(path, lines);
    }
}
