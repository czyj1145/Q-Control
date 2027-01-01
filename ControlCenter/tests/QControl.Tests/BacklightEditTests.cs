using QControl.Core.Lights;

namespace QControl.Tests;

public class BacklightEditTests
{
    [Fact]
    public void PicksOnlyCommittedAddressRegardlessOfOrder()
    {
        var edit = new BacklightEdit("left", 5);
        Assert.Equal(0, edit.SingleIndex([5,4,3], false, false));
        Assert.Equal(2, edit.SingleIndex([3,4,5], false, false));
        Assert.Null(edit.SingleIndex([5,5,3], false, false));
        Assert.Null(edit.SingleIndex([4,3], false, false));
    }

    [Fact]
    public void GlobalChangesStillSendAllZones()
    {
        var edit = new BacklightEdit("middle", 4);
        Assert.Null(edit.SingleIndex([5,4,3], true, false));
        Assert.Null(edit.SingleIndex([5,4,3], false, true));
    }

    [Fact]
    public void CoalescingNeverDropsOtherZoneOrMode()
    {
        var left = new BacklightEdit("left", 5);
        var newer = new BacklightEdit("new", 5);
        var right = new BacklightEdit("right", 3);
        var mode = new BacklightEdit("mode");
        Assert.Equal(newer, left.Merge(newer));
        Assert.Null(left.Merge(right).Merge(right).Address);
        Assert.Null(mode.Merge(left).Address);
        Assert.Null(right.Merge(mode).Address);
    }
}
