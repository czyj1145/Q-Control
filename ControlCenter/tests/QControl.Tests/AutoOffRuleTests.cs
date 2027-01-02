using QControl.Core.Lights;

namespace QControl.Tests;

/// <summary>
/// 空闲熄灯的判定顺序。原先埋在 <c>AppState.TryAutoOffBacklight</c> 的采样循环里 ——
/// 这里钉的是三条**顺序敏感性**：先恢复再熄、冷却期什么都不做、锁屏优先于闲置。
/// </summary>
public class AutoOffRuleTests
{
    private const int OneMinuteMs = 60_000;

    private static AutoOffAction Decide(
        int offBy = 0,
        bool locked = false,
        long idleMs = 0,
        bool coolingDown = false,
        int minutes = 5,
        bool onLock = true,
        bool retryDue = false,
        bool idleFalling = false)
        => AutoOffRule.Decide(offBy, locked, idleMs, coolingDown, minutes, onLock, retryDue, idleFalling);

    // ---- 灯亮着：什么时候熄 ----

    [Fact]
    public void 没人动也没锁屏_不动()
        => Assert.Equal(AutoOffAction.None, Decide(idleMs: OneMinuteMs));

    [Theory]
    [InlineData(5, 5 * OneMinuteMs)]   // 刚好到点就熄（>= 不是 >）
    [InlineData(5, 6 * OneMinuteMs)]
    [InlineData(1, OneMinuteMs)]
    public void 闲置到点熄灯(int minutes, long idle)
        => Assert.Equal(AutoOffAction.TurnOffIdle, Decide(idleMs: idle, minutes: minutes));

    [Fact]
    public void 差一毫秒不熄()
        => Assert.Equal(AutoOffAction.None, Decide(idleMs: 5 * OneMinuteMs - 1, minutes: 5));

    [Fact]
    public void 锁屏熄灯不受闲置分钟影响()
        => Assert.Equal(AutoOffAction.TurnOffLock, Decide(locked: true, idleMs: 0, minutes: 0, onLock: true));

    [Fact]
    public void 没开锁屏熄_锁着也不熄()
        => Assert.Equal(AutoOffAction.None, Decide(locked: true, idleMs: 0, minutes: 0, onLock: false));

    [Fact]
    public void 锁屏与闲置同时满足_按锁屏记原因()
        => Assert.Equal(AutoOffAction.TurnOffLock, Decide(locked: true, idleMs: 10 * OneMinuteMs, minutes: 5, onLock: true));

    [Fact]
    public void 冷却期内即使到点也不写()
        => Assert.Equal(AutoOffAction.None, Decide(idleMs: 10 * OneMinuteMs, coolingDown: true, minutes: 5));

    [Fact]
    public void 冷却期内锁屏也不写()
        => Assert.Equal(AutoOffAction.None, Decide(locked: true, coolingDown: true, minutes: 5, onLock: true));

    // ---- 灯已黑：什么时候恢复 ----

    [Fact]
    public void 解锁且刚有输入才恢复()
        => Assert.Equal(AutoOffAction.Restore, Decide(offBy: 1, idleMs: 0));

    [Fact]
    public void 解锁但两秒没动_继续黑着()
        => Assert.Equal(AutoOffAction.None, Decide(offBy: 1, idleMs: AutoOffRule.IdleResetMs));

    [Fact]
    public void 还锁着就不恢复()
        => Assert.Equal(AutoOffAction.None, Decide(offBy: 2, locked: true, idleMs: 0));

    [Fact]
    public void 熄灯状态下冷却期不阻止恢复()
        => Assert.Equal(AutoOffAction.Restore, Decide(offBy: 1, idleMs: 0, coolingDown: true));

    [Fact]
    public void 熄灯状态下不会再熄一次()
    {
        Assert.Equal(AutoOffAction.Restore, Decide(offBy: 1, idleMs: 0, locked: false));
        Assert.NotEqual(AutoOffAction.TurnOffIdle, Decide(offBy: 1, idleMs: 10 * OneMinuteMs, minutes: 5));
        Assert.NotEqual(AutoOffAction.TurnOffLock, Decide(offBy: 2, locked: true, onLock: true));
    }

    [Fact]
    public void 闲置阈值常量是两秒()
        => Assert.Equal(2_000, AutoOffRule.IdleResetMs);

    // ---- 恢复的可靠性：上次没恢复成功 / 拍被拖慢时不能把灯丢在黑里 ----

    [Fact]
    public void 上次恢复没成功_冷却过后不等输入直接再试()
        // 用户熄灯后动一下键鼠就停手等亮：写失败/被单飞挡掉后若还要求"2 秒内有输入"，
        // 就没有任何拍子会给 Restore，键盘黑到下一次输入（用户报"有概率不亮"的主因）。
        => Assert.Equal(AutoOffAction.Restore, Decide(offBy: 1, idleMs: 10 * OneMinuteMs, retryDue: true));

    [Fact]
    public void 锁屏时即使有重试待办也不恢复()
        => Assert.Equal(AutoOffAction.None, Decide(offBy: 1, locked: true, idleMs: 10 * OneMinuteMs, retryDue: true));

    [Fact]
    public void 没输入也没待办_继续黑着()
        => Assert.Equal(AutoOffAction.None, Decide(offBy: 1, idleMs: 10 * OneMinuteMs));

    [Fact]
    public void 空闲时钟在回退_说明有新输入_不看两秒窗口就恢复()
        // 采样拍被拖慢（EC 卡顿/满载）超过 2 秒时，绝对窗口会错过一次真实的"回来了"；
        // 边沿（本拍空闲比上拍短）不依赖拍间隔。
        => Assert.Equal(AutoOffAction.Restore, Decide(offBy: 1, idleMs: 10 * OneMinuteMs, idleFalling: true));

    [Fact]
    public void 边沿与待办都不能越过锁屏恢复()
    {
        Assert.Equal(AutoOffAction.None, Decide(offBy: 1, locked: true, idleMs: 10 * OneMinuteMs, idleFalling: true));
        Assert.Equal(AutoOffAction.None, Decide(offBy: 2, locked: true, idleMs: 0, retryDue: true, idleFalling: true));
    }
}
