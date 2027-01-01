using System.IO;
using System.Text.Json.Nodes;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace QControl.App;

/// <summary>
/// 自定义背景图（<c>presets.ui.wallpaper</c>）的文件管理。
///
/// 存储规则：导入的图片**拷贝**一份到 model.json 同级的 <c>state\</c> 目录（改名
/// <c>wallpaper&lt;原后缀&gt;</c>），配置里只记文件名 —— 用户移动 / 删除原图不影响背景。
/// 同一时间只有一张：导入时先清掉旧后缀的残留，<c>state\</c> 里不堆孤儿文件。
/// 解码限界也在 <see cref="Decode"/> 里（最长边 2560px，竖图横图统一处理）。
/// </summary>
internal static class WallpaperStore
{
    public static readonly string[] Extensions = [".jpg", ".jpeg", ".png", ".bmp", ".webp"];

    /// <summary>超过就拒收：常见照片 ≤ 20MB，64MB 已经超出"照片"的范畴（多半是选错了文件）。</summary>
    private const long MaxBytes = 64 * 1024 * 1024;

    /// <summary>
    /// 配置里记的文件名 → 完整路径（文件已不在就返回 null）。只认**纯文件名**：
    /// 配置是用户可手改的，带路径分隔符或 <c>..</c> 的一律不解析，
    /// 否则 <c>ui.wallpaper</c> 会变成"把任意文件读进界面"的入口。
    /// </summary>
    public static string? Resolve(string? cfgDir, string? stored)
    {
        if (cfgDir is not { Length: > 0 } || stored is not { Length: > 0 }) return null;
        if (stored.Contains('/') || stored.Contains('\\') || stored.Contains("..")) return null;
        if (!Extensions.Contains(Path.GetExtension(stored).ToLowerInvariant())) return null;
        var path = Path.Combine(cfgDir, "state", stored);
        return File.Exists(path) ? path : null;
    }

    /// <summary>
    /// 导入一张背景图：校验后缀与大小 → 先拷到临时文件 → 调 <paramref name="commit"/>
    /// 落键（由调用方过 ModelStore 的坏文件拒写保护）→ 成功后才替换 <c>state\</c> 里的旧图。
    /// <para>
    /// 顺序不能反：早先先删旧图再拷新图，拷贝失败 / 写键失败 / 用户选的就是当前
    /// <c>state\wallpaper.*</c> 时，旧背景会被删掉而配置还指着它，界面直接丢图。
    /// 现在任何一步失败都保留旧图，落键失败还会把旧图按原文件名放回。
    /// </para>
    /// error 非 null 表示没导入（旧背景没动）。
    /// </summary>
    public static (string? Name, string? Error) Import(string cfgDir, string sourcePath,
        Func<string, string?>? commit = null)
    {
        try
        {
            if (!File.Exists(sourcePath)) return (null, Loc.T("找不到所选图片"));
            var ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            if (!Extensions.Contains(ext)) return (null, Loc.T("只支持 jpg / jpeg / png / bmp / webp 图片"));
            if (new FileInfo(sourcePath).Length > MaxBytes) return (null, Loc.T("图片文件超过 64MB，没有导入"));

            var stateDir = Path.Combine(cfgDir, "state");
            Directory.CreateDirectory(stateDir);
            var name = "wallpaper" + ext;
            var dest = Path.Combine(stateDir, name);
            var staging = Path.Combine(stateDir, ".import-" + Guid.NewGuid().ToString("N") + ext);
            var oldPath = Directory.EnumerateFiles(stateDir, "wallpaper.*").FirstOrDefault();
            var backup = oldPath is null ? null
                : Path.Combine(stateDir, ".backup-" + Guid.NewGuid().ToString("N") + Path.GetExtension(oldPath));
            void Rollback()
            {
                // 旧图按原文件名放回（AppState 同时把内存/配置键恢复成旧值）
                TryDelete(dest);
                if (backup is not null && oldPath is not null)
                    try { File.Copy(backup, oldPath, overwrite: true); }
                    catch { /* 被占用就留着，下次清理再试 */ }
            }

            try
            {
                // 上一张图可能还在被界面解码（文件句柄短暂未放），重试几次再认输
                CopyRetry(sourcePath, staging);
                if (backup is not null && oldPath is not null)
                    File.Copy(oldPath, backup, overwrite: true);

                DeleteAll(stateDir);
                MoveRetry(staging, dest);

                var commitError = commit?.Invoke(name);
                if (commitError is { Length: > 0 })
                {
                    Rollback();
                    return (null, commitError);
                }
                return (name, null);
            }
            catch (Exception e)
            {
                Rollback();
                return (null, Loc.T("导入失败：") + e.Message);
            }
            finally
            {
                TryDelete(staging);
                if (backup is not null) TryDelete(backup);
            }
        }
        catch (Exception e)
        {
            return (null, Loc.T("导入失败：") + e.Message);
        }
    }

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* 被占用就留着 */ }
    }

    private static void CopyRetry(string src, string dest)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.Copy(src, dest, overwrite: true); return; }
            catch (IOException) when (attempt < 3) { Thread.Sleep(150); }
        }
    }

    private static void MoveRetry(string src, string dest)
    {
        for (var attempt = 0; ; attempt++)
        {
            try { File.Move(src, dest, overwrite: true); return; }
            catch (IOException) when (attempt < 3) { Thread.Sleep(150); }
        }
    }

    /// <summary>删掉 <c>state\</c> 里所有 <c>wallpaper.*</c>（换图清旧后缀、恢复默认都走这里）。</summary>
    /// <param name="stateDir">state 目录本身（不是配置根）。</param>
    public static void DeleteAll(string stateDir)
    {
        try
        {
            if (!Directory.Exists(stateDir)) return;
            foreach (var old in Directory.EnumerateFiles(stateDir, "wallpaper.*"))
                try { File.Delete(old); }
                catch { /* 被占用就留着：键一清就没人读它，下次导入 / 清理会再试 */ }
        }
        catch { /* 目录不可读就算了：清不干净不构成失败 */ }
    }

    /// <summary>解码限界：最长边压到这个宽度（等比缩），显存占用封顶在几十 MB。</summary>
    public const int MaxDecodeSide = 2560;

    /// <summary>
    /// 解码背景图（后台线程调用，失败返回 null）。必须走 <see cref="BitmapImage.StreamSource"/>
    /// 而不是 UriSource：文件名固定是 <c>wallpaper.&lt;后缀&gt;</c>，换了内容路径不变，
    /// UriSource 会命中 WPF 按 URI 的解码缓存，换图后界面继续显示上一张 —— 同后缀
    /// 换图"怎么切都是旧图"的根因。整文件先读进内存再解，文件句柄也用完即放。
    /// </summary>
    public static ImageSource? Decode(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);
            // 先只读头拿原始尺寸：固定压宽度会把竖图解成 2560 宽 × 巨高（2000×8000 的
            // 竖照要吃 100+MB），按最长边夹才能把内存真正封顶；小于上限就按原尺寸解，
            // 小图被 DecodePixelWidth 放大只会白白吃显存。
            var (w, h) = ProbeSize(bytes);
            var img = new BitmapImage();
            img.BeginInit();
            img.CacheOption = BitmapCacheOption.OnLoad;   // 解码完即释放内存流
            if (w >= h && w > MaxDecodeSide) img.DecodePixelWidth = MaxDecodeSide;
            else if (h > w && h > MaxDecodeSide) img.DecodePixelHeight = MaxDecodeSide;
            img.StreamSource = new MemoryStream(bytes);
            img.EndInit();
            img.Freeze();                                 // 跨线程交给 UI 用
            return img;
        }
        catch { return null; }   // 图刚被下一张换掉 / 内容不是有效图片：保持现状
    }

    /// <summary>只读图片头拿尺寸（不解码像素）；读不出就返回 (0,0)，按原尺寸兜底。</summary>
    private static (int W, int H) ProbeSize(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var frame = BitmapFrame.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch { return (0, 0); }
    }
}
