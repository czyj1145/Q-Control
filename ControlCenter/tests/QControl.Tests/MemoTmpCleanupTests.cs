using QControl.Core.Devices;

namespace QControl.Tests;

/// <summary>
/// 状态备忘类都是「先写唯一 .tmp 再 Move 覆盖」的原子写；写盘失败时半成品必须收掉。
///
/// 目标位被一个同名目录占住 ⇒ File.WriteAllText(tmp) 成功、File.Move(tmp, target, overwrite) 失败，
/// 正好复现"盘满 / 杀软占用 / 权限变化"留下的孤儿临时文件。
/// </summary>
public sealed class MemoTmpCleanupTests
{
    private static string NewRoot(out string target, string fileName)
    {
        var root = Path.Combine(Path.GetTempPath(),
                                "qcontrol-memo-tmp-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(root);
        target = Path.Combine(root, fileName);
        Directory.CreateDirectory(target);      // 目标位不是普通文件 ⇒ 原子替换必然失败
        return root;
    }

    private static void TryDelete(string dir)
    {
        try { Directory.Delete(dir, recursive: true); } catch { }
    }

    [Fact]
    public void GfxModeMemo写失败不留临时文件()
    {
        var root = NewRoot(out var target, "gfx-modes.json");
        try
        {
            var memo = new GfxModeMemo(target);
            memo.Acknowledge("machine");
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void GfxSwitchJournal写失败不留临时文件()
    {
        var root = NewRoot(out var target, "gfx-switch.json");
        try
        {
            var journal = new GfxSwitchJournal(target);
            journal.RecordPending(2, 1, DateTimeOffset.Now);
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void FanCountMemo写失败不留临时文件()
    {
        var root = NewRoot(out var target, "fan-count.json");
        try
        {
            var memo = new FanCountMemo(target);
            memo.Set("machine", 2, "sys_probe");
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { TryDelete(root); }
    }

    [Fact]
    public void FanRpmScaleMemo写失败不留临时文件()
    {
        var root = NewRoot(out var target, "fan-rpm-peak.json");
        try
        {
            var memo = new FanRpmScaleMemo(target);
            memo.Observe("machine", 6000, null);
            Assert.Empty(Directory.GetFiles(root, "*.tmp"));
        }
        finally { TryDelete(root); }
    }
}
