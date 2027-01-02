using QControl.Hal.Sys;

namespace QControl.App.Tests;

/// <summary>
/// ACPI 事件游标的离线回归：EventRecordID 在日志被清空 / 滚动归档后会从小号重新编起，
/// 游标必须只进不退，否则同一批事件会被当成「新事件」重复上报。全程内存构造，不碰事件日志。
/// </summary>
public class AcpiEventWatchCursorTests
{
    private static AcpiEvent Ev(long id) => new(id, AcpiEventPolicy.TimeoutId, DateTime.UtcNow);

    [Fact]
    public void 正常前进_取窗口内最大值()
    {
        Assert.Equal(9, AcpiEventWatch.NextCursor(5, [Ev(3), Ev(9), Ev(7)]));
    }

    [Fact]
    public void 首次扫描建立基线()
    {
        Assert.Equal(4, AcpiEventWatch.NextCursor(-1, [Ev(4), Ev(2)]));
    }

    [Fact]
    public void 日志清空后游标不倒退()
    {
        // 日志被清空：新事件 RecordId 从小号重新编起（1、2、3），历史游标是 500。
        // 旧行为照抄 found[^1] 会把游标拨回 3，下一拍 1~3 全部重复上报。
        Assert.Equal(500, AcpiEventWatch.NextCursor(500, [Ev(1), Ev(3), Ev(2)]));
    }

    [Fact]
    public void 窗口为空_游标原地不动()
    {
        Assert.Equal(42, AcpiEventWatch.NextCursor(42, []));
    }

    [Fact]
    public void RecordId缺失的事件不推进游标()
    {
        // RecordId 取不到时映射为 0，不该把游标拽回 0。
        Assert.Equal(7, AcpiEventWatch.NextCursor(7, [Ev(0), Ev(0)]));
    }
}
