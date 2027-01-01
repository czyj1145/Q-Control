using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QControl.Tests;

/// <summary>
/// 引导器 / 安装器共用的 UiLocData.gz 是裁剪后的词典：只含 QControl.Boot / QControl.Setup
/// 源码里实际出现的文案（scripts/gen-uiloc-data.py 生成）。这里锁住两件事：词典条目与 en.json
/// 一致；源码里出现且 en.json 已有翻译的普通字面量文案都在词典里（新增文案忘了重跑脚本时，
/// 英文界面会退回中文）。
/// </summary>
public class UiLocDataTests
{
    private static readonly Regex UiLocLiteral =
        new(@"UiLoc\.T\(\s*""((?:[^""\\]|\\.)*)""\s*\)", RegexOptions.Compiled);
    private static readonly Regex XamlLocKey =
        new(@"\{loc:T\s+(X\d+)\}", RegexOptions.Compiled);

    [Fact]
    public void 裁剪词典与en_json同步()
    {
        var (pairs, triples) = LoadData();
        using var en = LoadEn();
        var strings = en.RootElement.GetProperty("strings");
        var keys = en.RootElement.GetProperty("keys");

        var stale = new List<string>();
        foreach (var (zh, enText) in pairs)
        {
            if (!strings.TryGetProperty(zh, out var cur) || cur.GetString() != enText)
                stale.Add(zh);
        }
        foreach (var (key, zh, enText) in triples)
        {
            if (!keys.TryGetProperty(key, out var cur)) { stale.Add(key); continue; }
            var parts = cur.EnumerateArray().Select(x => x.GetString()).ToArray();
            if (parts.Length != 2 || parts[0] != zh || parts[1] != enText) stale.Add(key);
        }

        Assert.True(stale.Count == 0,
            "UiLocData.gz 与 en.json 不一致，请重跑 ControlCenter/scripts/gen-uiloc-data.py：\n"
            + string.Join("\n", stale.Distinct().Take(30)));
    }

    [Fact]
    public void 源码里已有翻译的普通字面量都在词典里()
    {
        var (pairs, triples) = LoadData();
        var pairSet = pairs.Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
        var tripleSet = triples.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        using var en = LoadEn();
        var strings = en.RootElement.GetProperty("strings");
        var keys = en.RootElement.GetProperty("keys");

        var missing = new List<string>();
        foreach (var project in new[] { "QControl.Boot", "QControl.Setup" })
        {
            var root = RepoPaths.In("ControlCenter", "src", project);
            foreach (var file in Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                         .Where(p => (p.EndsWith(".cs") || p.EndsWith(".xaml"))
                                     && !p.Contains(@"\bin\") && !p.Contains(@"\obj\") && !p.Contains(@"\_tmp\")))
            {
                var text = File.ReadAllText(file);
                if (file.EndsWith(".cs"))
                {
                    foreach (Match m in UiLocLiteral.Matches(text))
                    {
                        var zh = Unescape(m.Groups[1].Value);
                        if (!strings.TryGetProperty(zh, out _)) continue;
                        if (!pairSet.Contains(zh)) missing.Add($"{Path.GetFileName(file)}: {zh}");
                    }
                }
                else
                {
                    foreach (Match m in XamlLocKey.Matches(text))
                    {
                        var key = m.Groups[1].Value;
                        if (keys.TryGetProperty(key, out _) && !tripleSet.Contains(key))
                            missing.Add($"{Path.GetFileName(file)}: {key}");
                    }
                }
            }
        }

        Assert.True(missing.Count == 0,
            "UiLocData.gz 缺少源码用到的文案，请重跑 ControlCenter/scripts/gen-uiloc-data.py：\n"
            + string.Join("\n", missing.Distinct().Take(30)));
    }

    private static (Dictionary<string, string> Pairs, List<(string Key, string Zh, string En)> Triples) LoadData()
    {
        var path = RepoPaths.In("ControlCenter", "src", "Shared", "UiLocData.gz");
        using var file = File.OpenRead(path);
        using var gz = new GZipStream(file, CompressionMode.Decompress);
        using var ms = new MemoryStream();
        gz.CopyTo(ms);
        var buf = ms.ToArray();

        Assert.True(buf.Length >= 13 && buf[0] == 'Q' && buf[1] == 'L' && buf[2] == 'O' && buf[3] == 'C' && buf[4] == 1,
            "UiLocData.gz 头非法（应由 scripts/gen-uiloc-data.py 生成）");
        var pairCount = BitConverter.ToInt32(buf, 5);
        var tripleCount = BitConverter.ToInt32(buf, 9);
        var parts = Encoding.UTF8.GetString(buf, 13, buf.Length - 13).Split('\0');
        Assert.Equal(pairCount * 2 + tripleCount * 3, parts.Length);

        var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
        var p = 0;
        for (var i = 0; i < pairCount; i++, p += 2) pairs[parts[p]] = parts[p + 1];
        var triples = new List<(string, string, string)>();
        for (var i = 0; i < tripleCount; i++, p += 3) triples.Add((parts[p], parts[p + 1], parts[p + 2]));
        return (pairs, triples);
    }

    private static JsonDocument LoadEn()
        => JsonDocument.Parse(File.ReadAllText(
            RepoPaths.In("ControlCenter", "src", "QControl.Core", "Localization", "en.json")));

    private static string Unescape(string s)
        => s.Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t")
            .Replace("\\\"", "\"").Replace("\\\\", "\\");
}
