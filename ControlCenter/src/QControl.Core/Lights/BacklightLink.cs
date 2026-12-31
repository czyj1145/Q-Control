using QControl.Core.Devices;

namespace QControl.Core.Lights;

public enum LinkTarget { None, Keyboard, ExtraLights }
public enum LinkOutcome { Saved, ColorFailed, SettingFailed }

public static class BacklightLink
{
    public static LinkTarget VisibleSwitch(string? extra, int zones, int lights)
        => extra is null
            ? (zones > 1 ? LinkTarget.Keyboard : LinkTarget.None)
            : (lights > 1 ? LinkTarget.ExtraLights : LinkTarget.None);

    /// <summary>
    /// 「神光同步」全同步总开关是否显示：机型具备可调色的 Logo 灯（地址 8）**或**尾灯（地址 7），
    /// 并且至少有两个可以一起变色的目标（有键盘分区，或者两颗独立灯珠都在）时显示。
    /// 只有一颗灯珠、键盘又不可调色（`zones == 0`，如只有亮度的机型）时没有可同步的第二路，不摆。
    /// </summary>
    public static bool ShowSyncAll(int zones, bool hasLogo, bool hasTail)
        => (hasLogo || hasTail) && (zones > 0 || (hasLogo && hasTail));

    public static long ActiveEffect(string? extra, long keyboard, IReadOnlyDictionary<string, long> effects)
        => extra is null ? keyboard : effects.TryGetValue(extra, out var own) ? own
            : keyboard == BacklightModes.EffectAmbilight ? 1 : keyboard;

    /// <summary>
    /// 一次灯珠调色要下发哪几颗：**灯珠联动开着就两颗都写**，否则只写点名的那颗。
    ///
    /// 为什么必须在这里定：后端对"点名了灯珠"的请求只写点名的那一颗（点哪颗只动哪颗，
    /// 是 2026-12-04 修"改 Logo 带动尾灯"的规矩）。界面在联动开着时把两颗都预览成新色，
    /// 若仍只发一颗，另一颗的硬件颜色就停在旧值 —— 用户看到的是"开关说同色，灯却不同色"。
    /// </summary>
    public static string[] WriteTargets(bool syncLights, string selected, IEnumerable<string> names)
    {
        var all = names.ToArray();
        // 名单里没有点名那颗 = 配置与界面短暂不一致，只写我们确知的那颗，不替别的灯猜颜色。
        if (!syncLights || all.Length < 2 || !all.Contains(selected, StringComparer.Ordinal))
            return [selected];
        return all;
    }

    // 一次成功的配色即使随后没能保存开关，也不重发旧颜色：有些灯珠原色读不回来。
    public static async Task<LinkOutcome> ChangeAsync(Func<Task<bool>>? applyColor, Func<Task<bool>> save)
    {
        if (applyColor is not null && !await applyColor()) return LinkOutcome.ColorFailed;
        return await save() ? LinkOutcome.Saved : LinkOutcome.SettingFailed;
    }
}
