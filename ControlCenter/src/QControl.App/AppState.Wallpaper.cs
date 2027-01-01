using System.Text.Json.Nodes;

namespace QControl.App;

/// <summary>
/// 自定义背景图：配置只记文件名（<c>presets.ui.wallpaper</c>），文件本体拷在
/// model.json 同级 <c>state\wallpaper.*</c>（规则见 <see cref="WallpaperStore"/>）。
/// 导入 = 拷文件 + 落键；恢复默认 = 删文件 + 清键。纯 UI 偏好，不碰硬件，
/// 也与 EC / 采样 / 写许可完全无关。
/// </summary>
public sealed partial class AppState
{
    /// <summary>model.json 所在目录（安装版 = %ProgramData%\Q-Control；state\ 与 devices\ 同级）。</summary>
    private readonly string? _cfgDir;

    /// <summary>当前背景图完整路径（null = 没设置 / 文件已不在）。界面经 LocalApi.WallpaperFile 读。</summary>
    public string? WallpaperFile => WallpaperStore.Resolve(_cfgDir, Str(_model.Get("ui", "wallpaper")));

    /// <summary>处理 /api/app/settings 的 <c>wallpaper</c> 字段（导入一张新背景）。返回 null = 成功。</summary>
    public string? ImportWallpaper(string sourcePath)
    {
        if (_cfgDir is not { Length: > 0 }) return Loc.T("配置目录不可用，背景图没有保存");
        var (name, error) = WallpaperStore.Import(_cfgDir, sourcePath);
        if (error is { Length: > 0 }) return error;
        // 拷贝成功但落键失败（model.json 坏文件拒写）：如实报错，别让界面说"已设置"
        var r = _model.Set(["ui", "wallpaper"], JsonValue.Create(name));
        return r.Ok ? null : r.Error ?? Loc.T("保存失败");
    }

    /// <summary>处理 /api/app/settings 的 <c>wallpaper_clear</c> 字段（恢复默认背景）。返回 null = 成功。</summary>
    public string? ClearWallpaper()
    {
        if (_cfgDir is { Length: > 0 }) WallpaperStore.DeleteAll(Path.Combine(_cfgDir, "state"));
        // 清键写空串而不是删键：ModelStore.Set 只覆盖，不删。空串在 Resolve 里按"没设置"处理。
        var r = _model.Set(["ui", "wallpaper"], JsonValue.Create(""));
        return r.Ok ? null : r.Error ?? Loc.T("保存失败");
    }
}
