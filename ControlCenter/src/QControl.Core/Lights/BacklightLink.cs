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

    public static long ActiveEffect(string? extra, long keyboard, IReadOnlyDictionary<string, long> effects)
        => extra is null ? keyboard : effects.TryGetValue(extra, out var own) ? own
            : keyboard == BacklightModes.EffectAmbilight ? 1 : keyboard;

    // 一次成功的配色即使随后没能保存开关，也不重发旧颜色：有些灯珠原色读不回来。
    public static async Task<LinkOutcome> ChangeAsync(Func<Task<bool>>? applyColor, Func<Task<bool>> save)
    {
        if (applyColor is not null && !await applyColor()) return LinkOutcome.ColorFailed;
        return await save() ? LinkOutcome.Saved : LinkOutcome.SettingFailed;
    }
}
