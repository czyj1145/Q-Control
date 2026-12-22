using QControl.Core.Logs;

namespace QControl.Tests;

/// <summary>
/// 界面卡死转储（`logs\ui-stall-*.dmp`）的枚举、清理与保留策略。
///
/// 这类文件每份几百 MB，以前既不算日志占用、清理按钮也删不掉，也没有数量上限。
/// 现在纳入统计与「清理日志」，并自动只保留最新几份；测试钉住"只认 ui-stall-*.dmp、
/// 别的一律不碰"这条删除边界，以及保留的是最新而不是最旧。
/// </summary>
public class UiDumpStoreTests : IDisposable
{
    private readonly string _root;

    public UiDumpStoreTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "qcontrol-dumps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private string Write(string name, int bytes = 100)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllBytes(path, new byte[bytes]);
        return path;
    }

    [Theory]
    [InlineData("ui-stall-20261222-221429.dmp", true)]
    [InlineData("UI-STALL-20261222-221429.DMP", true)]
    [InlineData("ui-stall-20261222-221429.dmp.bak", false)]
    [InlineData("ui-stall-20261222-221429.log", false)]
    [InlineData("other-20261222-221429.dmp", false)]
    [InlineData("ui-stall-.dmp", true)]
    public void IsDump_only_matches_ui_stall_dmp(string name, bool expected)
        => Assert.Equal(expected, UiDumpStore.IsDump(name));

    [Fact]
    public void Scan_counts_only_top_level_dumps()
    {
        Write("ui-stall-20261222-221429.dmp", 600);
        Write("ui-stall-20261222-221430.DMP", 400);
        Write("cc-2026-12-22.log", 500);
        Write("crash-20261222-221429-000.log", 300);
        var sub = Path.Combine(_root, "sub");
        Directory.CreateDirectory(sub);
        File.WriteAllBytes(Path.Combine(sub, "ui-stall-20261222-221431.dmp"), new byte[999]);

        var stats = UiDumpStore.Scan(_root);

        Assert.Equal(2, stats.Files);
        Assert.Equal(1000, stats.Bytes);
        Assert.Equal(UiDumpStore.Stats.Empty, UiDumpStore.Scan(Path.Combine(_root, "nope")));
        Assert.Equal(UiDumpStore.Stats.Empty, UiDumpStore.Scan(null));
    }

    [Fact]
    public void Delete_removes_dumps_and_leaves_other_files()
    {
        var d1 = Write("ui-stall-20261222-221429.dmp", 600);
        var d2 = Write("ui-stall-20261222-221430.dmp", 400);
        var log = Write("cc-2026-12-22.log", 500);
        var other = Write("notes.dmp", 20);

        var (deleted, freed, failed) = UiDumpStore.Delete(_root);

        Assert.Equal(2, deleted);
        Assert.Equal(1000, freed);
        Assert.Equal(0, failed);
        Assert.False(File.Exists(d1));
        Assert.False(File.Exists(d2));
        Assert.True(File.Exists(log));
        Assert.True(File.Exists(other));
        Assert.Equal((0, 0L, 0), UiDumpStore.Delete(Path.Combine(_root, "nope")));
    }

    [Fact]
    public void Prune_keeps_newest_and_removes_older()
    {
        var old1 = Write("ui-stall-20261212-090000.dmp", 100);
        var old2 = Write("ui-stall-20261217-100000.dmp", 200);
        var keep1 = Write("ui-stall-20261219-180000.dmp", 300);
        var keep2 = Write("ui-stall-20261219-180005.dmp", 400);
        var other = Write("cc-2026-12-19.log", 50);

        var (deleted, freed, failed) = UiDumpStore.Prune(_root);

        Assert.Equal(2, deleted);
        Assert.Equal(300, freed);
        Assert.Equal(0, failed);
        Assert.False(File.Exists(old1));
        Assert.False(File.Exists(old2));
        Assert.True(File.Exists(keep1));
        Assert.True(File.Exists(keep2));
        Assert.True(File.Exists(other));
        Assert.Equal(2, UiDumpStore.Scan(_root).Files);
    }

    [Fact]
    public void Prune_with_zero_removes_all_and_missing_dir_is_noop()
    {
        var a = Write("ui-stall-20261222-221429.dmp", 600);
        var b = Write("ui-stall-20261222-221430.dmp", 400);

        var (deleted, freed, failed) = UiDumpStore.Prune(_root, keep: 0);

        Assert.Equal(2, deleted);
        Assert.Equal(1000, freed);
        Assert.Equal(0, failed);
        Assert.False(File.Exists(a));
        Assert.False(File.Exists(b));
        Assert.Equal((0, 0L, 0), UiDumpStore.Prune(Path.Combine(_root, "nope")));
        Assert.Equal((0, 0L, 0), UiDumpStore.Prune(_root, keep: -1));
    }
}
