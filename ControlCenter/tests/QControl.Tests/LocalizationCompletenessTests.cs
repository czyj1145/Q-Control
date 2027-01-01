using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using QControl.Core.Localization;

namespace QControl.Tests;

/// <summary>
/// 本地化完整性：源码里以字面量传给 <c>Loc.T("…")</c> 的中文必须都在 en.json 的 strings 里，
/// 稳定键（TKey）必须都在 en.json 的 keys 里。新增界面文案忘了补翻译会在这里直接失败。
/// </summary>
public class LocalizationCompletenessTests
{
    private static readonly Regex LocTCall =
        new(@"Loc\.T\(\s*""((?:[^""\\]|\\.)*)""\s*\)", RegexOptions.Compiled);

    private static readonly Regex KeyCall =
        new(@"(?:TKey|TranslateKey)\(\s*""([^""]+)""", RegexOptions.Compiled);

    [Fact]
    public void 所有精确文案都有英文翻译()
    {
        using var en = LoadEn();
        var strings = en.RootElement.GetProperty("strings");
        var missing = new List<string>();

        foreach (var file in SourceFiles("QControl.App", "*.cs").Concat(SourceFiles("QControl.Core", "*.cs")))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in LocTCall.Matches(text))
            {
                var zh = Unescape(m.Groups[1].Value);
                if (!Loc.HasCjk(zh)) continue;
                if (!strings.TryGetProperty(zh, out _))
                    missing.Add($"{Path.GetFileName(file)}: {zh}");
            }
        }

        Assert.True(missing.Count == 0,
            "缺少英文翻译（en.json strings）：\n" + string.Join("\n", missing.Distinct().Take(50)));
    }

    [Fact]
    public void XAML与代码使用的稳定键都存在()
    {
        using var en = LoadEn();
        var keys = en.RootElement.GetProperty("keys");
        var used = new HashSet<string>(StringComparer.Ordinal);

        foreach (var file in SourceFiles("QControl.App", "*.cs").Concat(SourceFiles("QControl.App", "*.xaml")))
        {
            var text = File.ReadAllText(file);
            foreach (Match m in KeyCall.Matches(text))
                used.Add(m.Groups[1].Value);
        }

        var missing = used.Where(k => !keys.TryGetProperty(k, out _)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        Assert.True(missing.Count == 0, "en.json keys 缺少：" + string.Join(", ", missing));
    }

    [Fact]
    public void 词典里没有重复键()
    {
        // JsonDocument 允许重复属性（TryGetProperty 取最后一个），写重了会静默覆盖。
        using var en = LoadEn();
        var duplicates = new List<string>();
        foreach (var section in new[] { "strings", "keys", "phrases" })
        {
            if (!en.RootElement.TryGetProperty(section, out var table)
                || table.ValueKind != JsonValueKind.Object) continue;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var prop in table.EnumerateObject())
                if (!seen.Add(prop.Name)) duplicates.Add($"{section}: {prop.Name}");
        }
        Assert.True(duplicates.Count == 0,
            "en.json 存在重复键（后者会覆盖前者）：\n" + string.Join("\n", duplicates));
    }

    [Fact]
    public void 欠压被拒的提示在英文里保留可识别的保护标记()
    {
        const string zh = "写后读回不一致（写 {0} mV，读回 {1} mV）：CPU 未接受电压偏移，"
                          + "可能被 BIOS 的 Undervolt Protection 或 Windows 内存完整性 / Hyper-V 阻止；"
                          + "功耗墙调整不受影响。";
        var en = Loc.TranslateIn(UiLanguage.En,
            string.Format(System.Globalization.CultureInfo.InvariantCulture, zh, -10, 0));
        Assert.Contains("Undervolt Protection", en, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("写后读回", en);
    }

    [Fact]
    public void 嵌入的Brotli词典与en_json一致()
    {
        // en.json.br 是随仓库提交的生成物（scripts/brotli-resource.cs）。改了 en.json 忘了重跑，
        // 英文界面就会继续用旧译文 —— 这里解压回读逐字节比对，CI 直接拦下。
        var enPath = RepoPaths.In("ControlCenter", "src", "QControl.Core", "Localization", "en.json");
        var brPath = RepoPaths.In("ControlCenter", "src", "QControl.Core", "Localization", "en.json.br");
        Assert.True(File.Exists(brPath),
            "缺少 en.json.br，请运行：dotnet run ControlCenter/scripts/brotli-resource.cs -- "
            + "ControlCenter/src/QControl.Core/Localization/en.json ControlCenter/src/QControl.Core/Localization/en.json.br");

        var expected = File.ReadAllBytes(enPath);
        using var fs = File.OpenRead(brPath);
        using var br = new BrotliStream(fs, CompressionMode.Decompress);
        using var plain = new MemoryStream();
        br.CopyTo(plain);
        Assert.True(plain.ToArray().AsSpan().SequenceEqual(expected),
            "en.json.br 与 en.json 不一致，请重跑 ControlCenter/scripts/brotli-resource.cs");
    }

    private static JsonDocument LoadEn()
        => JsonDocument.Parse(File.ReadAllText(
            RepoPaths.In("ControlCenter", "src", "QControl.Core", "Localization", "en.json")));

    private static IEnumerable<string> SourceFiles(string project, string pattern)
    {
        var root = RepoPaths.In("ControlCenter", "src", project);
        return Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
            .Where(p => !p.Contains(@"\bin\") && !p.Contains(@"\obj\") && !p.Contains(@"\_tmp\"));
    }

    private static string Unescape(string s)
        => s.Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t")
            .Replace("\\\"", "\"").Replace("\\\\", "\\");
}
