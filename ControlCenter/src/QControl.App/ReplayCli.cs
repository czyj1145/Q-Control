using System.Text.Json.Nodes;
using QControl.Core.Devices;

namespace QControl.App;

/// <summary>
/// `--replay &lt;file&gt;`：离线回放一份采集包（`logs\adopt-*.json`）。
///
/// 把包当**输入**重跑 `PackImport.Import` 与 `AdoptGuide.Analyze`，再和包里记着的结论
/// 逐项比对（见 <see cref="PackReplay"/>）—— 给 CI 用的"不依赖真机 / 原厂硬件"的回归口：
/// 同一份夹具包每次构建后跑一遍，推断逻辑一漂移，退出码立刻变 1。
///
/// 只读、不碰 EC、不占端口、不提权（在 <c>ElevationPlan.ReadOnlyModes</c> 里），
/// 放在 Program 里与 `--import-pack` 同一位置（任何初始化之前）：日常实例正跑着也能安全执行。
///
/// 退出码约定（给脚本 / CI 判）：
///   0 = 回放一致（重算结果与包内记录逐项相同）；
///   1 = 有差异（导入阻塞项 / findings 与重算结果对不上）；
///   2 = 包读不了（文件不存在 / 不是合法 JSON / 顶层不是对象 / 根本不是采集包）。
/// </summary>
internal static class ReplayCli
{
    /// <summary>回放一致。</summary>
    internal const int ExitConsistent = 0;

    /// <summary>能回放，但和包内记录对不上。</summary>
    internal const int ExitDiff = 1;

    /// <summary>文件读不了 / 不是 JSON 对象 / 不是采集包。</summary>
    internal const int ExitBadPack = 2;

    private const int Width = 74;

    public static int Run(string packPath)
    {
        var rule = new string('-', Width);

        Console.WriteLine("Q-Control 采集包离线回放（只读：不建后端、不碰 EC、不占端口、不提权）");
        Console.WriteLine(rule);
        Console.WriteLine();

        // ---------------------------------------------------------------- 读包
        if (!File.Exists(packPath))
        {
            Console.Error.WriteLine($"[x] 找不到采集包：{packPath}");
            return ExitBadPack;
        }

        JsonObject? pack;
        try
        {
            pack = JsonNode.Parse(File.ReadAllText(packPath)) as JsonObject;
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[x] 这个文件不是合法的 JSON：{e.Message}");
            return ExitBadPack;
        }

        if (pack is null)
        {
            Console.Error.WriteLine("[x] 这个文件不是采集包（顶层不是 JSON 对象）。");
            return ExitBadPack;
        }

        // ---------------------------------------------------------------- 回放
        var result = PackReplay.Replay(pack);

        Console.WriteLine("  包        : " + Path.GetFullPath(packPath));
        Console.WriteLine("  采集时间  : " + Str(pack["created"]));
        Console.WriteLine("  采集程序  : " + Str(pack["app"]?["version"]));
        Console.WriteLine("  机型      : " + Join(" / ",
            Str(pack["identity"]?["system_vendor"]), Str(pack["identity"]?["system_product"])));
        Console.WriteLine();

        Console.WriteLine("  回放明细");
        foreach (var line in result.Summary) Console.WriteLine("    " + line);
        Console.WriteLine();

        if (result.Error is not null)
        {
            // 包本身不可用（导入失败 / 观察段结构坏了）：摘要已经说清哪一项，这里再给一行结论。
            Console.Error.WriteLine("[x] " + result.Error);
            Console.WriteLine(rule);
            Console.WriteLine("  包读不了：这不是一份能回放的采集包。");
            return ExitBadPack;
        }

        if (result.Differences.Count > 0)
        {
            Console.WriteLine($"  差异（{result.Differences.Count} 处）");
            foreach (var d in result.Differences) Console.WriteLine("    [x] " + d);
            Console.WriteLine();
        }

        Console.WriteLine(rule);
        Console.WriteLine(result.Consistent
            ? "  回放一致：重算结果与包内记录逐项相同。"
            : $"  回放不一致：{result.Differences.Count} 处与包内记录不同（见上面「差异」）。");
        return result.Verdict switch
        {
            ReplayVerdict.Consistent => ExitConsistent,
            ReplayVerdict.Mismatch => ExitDiff,
            _ => ExitBadPack,
        };
    }

    private static string Str(JsonNode? n)
        => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static string Join(string sep, params string[] parts)
        => string.Join(sep, parts.Where(p => !string.IsNullOrWhiteSpace(p)));
}
