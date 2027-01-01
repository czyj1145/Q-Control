namespace QControl.Core.Lights;

/// <summary>单区调色按地址提交。灯效、联动和跨区的连续编辑需要完整配色。</summary>
public readonly record struct BacklightEdit(string Message, int? Address = null)
{
    public BacklightEdit Merge(BacklightEdit newer) =>
        Address == newer.Address ? newer : new BacklightEdit(newer.Message);

    public int? SingleIndex(int[] addresses, bool linked, bool brightnessPending)
    {
        if (linked || brightnessPending || Address is not int addr ||
            addresses.Length != 3 || !addresses.Order().SequenceEqual(new[] { 3, 4, 5 })) return null;
        var index = Array.IndexOf(addresses, addr);
        return index >= 0 ? index : null;
    }
}
