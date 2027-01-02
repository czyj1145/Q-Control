using QControl.Shared;

namespace QControl.Tests;

/// <summary>
/// 安装器进程间互斥：挡住「软件内自动更新」和「手动双击向导」同时动一个安装目录。
/// 两笔安装事务交错提交会互相把对方的 backup 收走 —— 互斥从源头杜绝。
/// </summary>
[Collection("install-guard")]   // 共用一个全局命名互斥体，串行跑
public class InstallGuardTests
{
    [Fact]
    public void 能拿到互斥时返回守卫()
    {
        var guard = InstallGuard.TryAcquire();
        Assert.NotNull(guard);
        guard!.Dispose();
    }

    [Fact]
    public async Task 持有期间其他线程拿不到()
    {
        // 全程放在线程池线程上做：命名互斥的所有权按线程计，xUnit 给测试方法用的
        // 专用线程可能恰好被 Task.Run 复用，导致“换线程”的前提不成立。
        var acquired = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowRelease = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var holder = Task.Run(() =>
        {
            var g = InstallGuard.TryAcquire();
            acquired.SetResult(g is not null);
            allowRelease.Task.Wait(30_000);
            g?.Dispose();
        });

        Assert.True(await acquired.Task.WaitAsync(TimeSpan.FromSeconds(10)));

        var second = await Task.Run(() => InstallGuard.TryAcquire()).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Null(second);

        allowRelease.SetResult(true);
        await holder.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task 释放后其他线程能再拿到()
    {
        var guard = InstallGuard.TryAcquire();
        Assert.NotNull(guard);
        guard!.Dispose();

        var again = await Task.Run(() => InstallGuard.TryAcquire()).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotNull(again);
        again!.Dispose();
    }

    [Fact]
    public void 重复释放不抛异常()
    {
        var guard = InstallGuard.TryAcquire();
        Assert.NotNull(guard);
        guard!.Dispose();
        guard.Dispose();
    }
}
