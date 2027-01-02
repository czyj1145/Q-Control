using System;
using System.IO;
using QControl.Boot;
using Xunit;

namespace QControl.Tests;

/// <summary>
/// 引导器的「拉起后确认真的起来了」判据（LaunchWatch）：
///   · 日志有新增 = 起来了（哪怕进程随后就退，--cli 这类合法的跑完就退也靠这条放行）；
///   · 进程秒退且零日志 = 没起来（apphost 阶段就死了，正是运行时残缺的样子）；
///   · 到点还活着但没日志 = 按可能只是慢处理，不干预（hostfxr 弹宿主错误对话框时
///     进程会挂着等用户点，对话框本身就在用户眼前，不需要我们再弹）。
/// 2027-01 用户报障「安装成功后打不开」：原来的 `Process.Start` 不等结果，
/// apphost 秒退照样报成功 —— 这组用例锁住分岔，防止把"慢"误判成"坏"、
/// 或把"--cli 跑完就退"误判成崩溃。
/// </summary>
public class LaunchWatchTests
{
    private sealed class Queue
    {
        private readonly bool[] _values;
        private int _i;
        public Queue(params bool[] values) => _values = values;
        public bool Next()
        {
            var v = _values[Math.Min(_i, _values.Length - 1)];
            _i++;
            return v;
        }
    }

    [Fact]
    public void 日志出现立即判定为起来了()
    {
        var logs = new Queue(false, true);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ok = LaunchWatch.Watch(() => true, logs.Next, 60_000);
        sw.Stop();
        Assert.True(ok);
        Assert.True(sw.ElapsedMilliseconds < 5_000);   // 不该等满窗口
    }

    [Fact]
    public void 进程秒退且零日志判定为没起来()
    {
        var alive = new Queue(true, false);            // 第一拍活着，随后退出
        var logs = new Queue(false, false, false);     // 始终没有日志
        var ok = LaunchWatch.Watch(alive.Next, logs.Next, 60_000);
        Assert.False(ok);
    }

    [Fact]
    public void 退出后日志姗姗来迟仍算成功()
    {
        var alive = new Queue(true, false);            // 第一拍活着，随后退出
        var logs = new Queue(false, false, true);      // 退出后再确认时日志有了
        var ok = LaunchWatch.Watch(alive.Next, logs.Next, 60_000);
        Assert.True(ok);
    }

    [Fact]
    public void 到点还活着但没日志按慢处理不干预()
    {
        var ok = LaunchWatch.Watch(() => true, () => false, 300);
        Assert.True(ok);
    }

    [Fact]
    public void 进程查询异常按活着处理()
    {
        var ok = LaunchWatch.Watch(() => throw new InvalidOperationException("句柄没了"), () => false, 300);
        Assert.True(ok);
    }

    // ================================================================ LogGrewSince

    [Fact]
    public void 新写入的日志算在涨()
    {
        var dir = Path.Combine(Path.GetTempPath(), "cc-launchwatch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "cc-" + DateTime.Now.ToString("yyyy-MM-dd") + ".log");
            File.WriteAllText(file, "x");
            File.SetLastWriteTime(file, DateTime.Now);
            Assert.True(LaunchWatch.LogGrewSince(new[] { dir }, DateTime.Now.AddMinutes(-1)));
            Assert.False(LaunchWatch.LogGrewSince(new[] { dir }, DateTime.Now.AddMinutes(1)));
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { /* 临时目录 */ }
        }
    }

    [Fact]
    public void 目录不存在或没有日志都算没涨()
    {
        var missing = Path.Combine(Path.GetTempPath(), "cc-launchwatch-缺-" + Guid.NewGuid().ToString("N"));
        Assert.False(LaunchWatch.LogGrewSince(new[] { missing }, DateTime.Now.AddMinutes(-1)));

        var empty = Path.Combine(Path.GetTempPath(), "cc-launchwatch-空-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            File.WriteAllText(Path.Combine(empty, "boot.log"), "x");   // 非 cc-*.log 不算
            Assert.False(LaunchWatch.LogGrewSince(new[] { empty }, DateTime.Now.AddMinutes(-1)));
        }
        finally
        {
            try { Directory.Delete(empty, true); } catch { /* 临时目录 */ }
        }
    }
}
