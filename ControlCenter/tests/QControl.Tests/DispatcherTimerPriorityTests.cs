namespace QControl.Tests;

/// <summary>
/// 界面刷新时钟不许用 <c>DispatcherPriority.Background</c>：
/// 采集进度、引导步骤这些页面里跑着 <c>RepeatBehavior.Forever</c> 的脉动动画，
/// 动画时钟占着更高的 Render 优先级，Background 定时器会被无限期饿死 ——
/// 结果是「已运行」秒表、采集状态对时、引导步骤刷新停在旧值上不动。
/// </summary>
public sealed class DispatcherTimerPriorityTests
{
    [Fact]
    public void 周期性刷新时钟不用Background优先级()
    {
        var uiDir = RepoPaths.In("ControlCenter", "src", "QControl.App", "Ui");
        var offenders = Directory.EnumerateFiles(uiDir, "*.cs", SearchOption.AllDirectories)
            // 自检的一次性消息泵：它故意等布局/绑定跑完再继续，不是刷新时钟。
            .Where(p => !p.EndsWith("UiFitCheck.cs", StringComparison.Ordinal))
            .Where(p => File.ReadAllText(p).Contains("DispatcherPriority.Background", StringComparison.Ordinal))
            .Select(p => Path.GetFileName(p))
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToArray();

        Assert.Empty(offenders);
    }
}
