using System.Reflection;
using System.Text.Json.Nodes;
using QControl.App.Updates;
using QControl.Core.Updates;

namespace QControl.App.Tests;

/// <summary>
/// 忙态拒绝请求时不能污染另一条正在进行的更新流程的快照。
/// </summary>
public sealed class UpdateDownloadStateGuardTests
{
    private static void SetField(UpdateDownload download, string name, object? value)
    {
        var field = typeof(UpdateDownload).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException($"找不到字段 {name}");
        field.SetValue(download, value);
    }

    private static string? ErrorOf(JsonObject reply)
        => reply["error"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static ReleaseInfo Latest() => new(
        "v0.5.3", "Q-Control 0.5.3", "notes", "https://example.com/release", "2026-12-31", false,
        [new ReleaseAsset("QControl-0.5.3-setup-win-x64.exe", 3_600_000,
            "https://github.com/czyj1145/Q-Control/releases/download/v0.5.3/QControl-0.5.3-setup-win-x64.exe")]);

    [Fact]
    public void 安装中拒绝下载不污染安装态的错误()
    {
        var download = new UpdateDownload();
        SetField(download, "_state", "installing");
        SetField(download, "_tag", "v0.5.3");
        SetField(download, "_error", null);

        var reply = download.Start(Latest());

        Assert.Equal(false, reply["ok"]?.GetValue<bool>());
        Assert.Contains("正在安装", ErrorOf(reply));
        Assert.Equal("installing", download.Snapshot()["state"]?.GetValue<string>());
        Assert.Null(ErrorOf(download.Snapshot()));
    }

    [Fact]
    public void 下载中拒绝安装不污染下载态的错误()
    {
        var download = new UpdateDownload();
        SetField(download, "_state", "downloading");
        SetField(download, "_file", "C:\\update\\QControl-0.5.3-setup-win-x64.exe");
        SetField(download, "_error", null);

        var reply = download.Install();

        Assert.Equal(false, reply["ok"]?.GetValue<bool>());
        Assert.Contains("还在下载", ErrorOf(reply));
        Assert.Equal("downloading", download.Snapshot()["state"]?.GetValue<string>());
        Assert.Null(ErrorOf(download.Snapshot()));
    }
}
