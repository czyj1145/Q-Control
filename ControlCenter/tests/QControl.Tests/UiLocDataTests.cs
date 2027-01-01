using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace QControl.Tests;

/// <summary>
/// 引导器 / 安装器共用的 UiLocData.gz 是裁剪后的词典：只含 QControl.Boot / QControl.Setup
/// （含 csproj 链接进来的 src/Shared 源文件）里实际出现的文案（scripts/gen-uiloc-data.py 生成）。
/// 这里锁住两件事：词典条目与 en.json 一致；源码里出现且 en.json 已有翻译的文案（普通字面量、
/// 插值模板、逐字字符串、内层字面量、TKey 稳定键）都在词典里 —— 新增文案忘了重跑脚本时，
/// 英文界面会退回中文，在这里直接失败。
/// </summary>
public class UiLocDataTests
{
    private static readonly Regex UiLocTCall = new(@"UiLoc\.T\(\s*", RegexOptions.Compiled);
    private static readonly Regex UiLocTKeyCall = new(@"UiLoc\.TKey\(\s*""([^""]+)""", RegexOptions.Compiled);
    private static readonly Regex XamlLoc = new(@"\{loc:T(?:\s+([^}]*))?\}", RegexOptions.Compiled);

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
    public void 源码里已有翻译的文案都在词典里()
    {
        var (pairs, triples) = LoadData();
        var pairSet = pairs.Keys.ToHashSet(StringComparer.Ordinal);
        var tripleSet = triples.Select(t => t.Key).ToHashSet(StringComparer.Ordinal);
        using var en = LoadEn();
        var strings = en.RootElement.GetProperty("strings");
        var keys = en.RootElement.GetProperty("keys");

        // 与 gen-uiloc-data.py 相同的模板匹配规则：含 {0} 的键按 (.+?) 通配，长键优先。
        var rules = strings.EnumerateObject()
            .Where(p => Regex.IsMatch(p.Name, @"\{\d+\}"))
            .Select(p => (Key: p.Name, Regex: TemplateRegex(p.Name)))
            .OrderBy(r => -r.Key.Length)
            .ToList();

        var (texts, codeKeys, xamlKeys, _) = CollectUsedTexts();

        var missing = new List<string>();
        foreach (var text in texts)
        {
            string? hit;
            if (strings.TryGetProperty(text, out _))
            {
                hit = text;
            }
            else
            {
                hit = rules.FirstOrDefault(r => r.Regex.IsMatch(text)).Key;
                if (hit == null) continue; // en.json 没有翻译：英文界面按原文显示，不要求入词典
            }
            if (!pairSet.Contains(hit)) missing.Add(hit);
        }
        foreach (var key in codeKeys.Concat(xamlKeys))
        {
            if (keys.TryGetProperty(key, out _) && !tripleSet.Contains(key))
                missing.Add(key);
        }

        Assert.True(missing.Count == 0,
            "UiLocData.gz 缺少源码用到的文案，请重跑 ControlCenter/scripts/gen-uiloc-data.py：\n"
            + string.Join("\n", missing.Distinct().Take(30)));
    }

    /// <summary>扫描 Boot / Setup（含 csproj 链接的 Shared 源文件），收集候选文案与稳定键。</summary>
    private static (HashSet<string> Texts, HashSet<string> CodeKeys, HashSet<string> XamlKeys, int NonLiteral)
        CollectUsedTexts()
    {
        var texts = new HashSet<string>(StringComparer.Ordinal);
        var codeKeys = new HashSet<string>(StringComparer.Ordinal);
        var xamlKeys = new HashSet<string>(StringComparer.Ordinal);
        var nonLiteral = 0;

        foreach (var file in SourceFiles())
        {
            var src = File.ReadAllText(file);
            if (file.EndsWith(".cs", StringComparison.Ordinal))
            {
                foreach (Match m in UiLocTCall.Matches(src))
                {
                    var inner = new List<string>();
                    var got = ReadCsString(src, m.Index + m.Length, inner);
                    if (got == null) nonLiteral++;
                    else { texts.Add(got.Value.Text); foreach (var t in inner) texts.Add(t); }
                }
                foreach (Match m in UiLocTKeyCall.Matches(src))
                    codeKeys.Add(m.Groups[1].Value);
            }
            else if (file.EndsWith(".xaml", StringComparison.Ordinal))
            {
                foreach (Match m in XamlLoc.Matches(src))
                {
                    var value = (m.Groups[1].Success ? m.Groups[1].Value : "").Trim();
                    if (value.Length == 0) continue;
                    if (Regex.IsMatch(value, @"^X\d+$")) xamlKeys.Add(value);
                    else texts.Add(HtmlUnescape(value));
                }
            }
        }
        return (texts, codeKeys, xamlKeys, nonLiteral);
    }

    /// <summary>Boot / Setup 目录下的源码，加上两个 csproj 里 &lt;Compile Include="..\Shared\*.cs"&gt; 链接的文件。</summary>
    private static IEnumerable<string> SourceFiles()
    {
        static IEnumerable<string> Walk(string root) =>
            Directory.EnumerateFiles(root, "*.*", SearchOption.AllDirectories)
                .Where(p => (p.EndsWith(".cs", StringComparison.Ordinal) || p.EndsWith(".xaml", StringComparison.Ordinal))
                            && !p.Contains(@"\bin\") && !p.Contains(@"\obj\") && !p.Contains(@"\_tmp\"));

        foreach (var project in new[] { "QControl.Boot", "QControl.Setup" })
        {
            foreach (var f in Walk(RepoPaths.In("ControlCenter", "src", project))) yield return f;

            var csproj = File.ReadAllText(RepoPaths.In("ControlCenter", "src", project, project + ".csproj"));
            foreach (Match m in Regex.Matches(csproj, @"Include=""[^""]*\\Shared\\([^""']+\.cs)"""))
                yield return RepoPaths.In("ControlCenter", "src", "Shared", m.Groups[1].Value);
        }
    }

    // ------------------------------------------------------ C# 字面量解析（与 gen-uiloc-data.py 一致）

    private static readonly Dictionary<char, char> Escapes = new()
    {
        ['n'] = '\n', ['r'] = '\r', ['t'] = '\t', ['"'] = '"', ['\\'] = '\\',
        ['0'] = '\0', ['a'] = '\a', ['b'] = '\b', ['f'] = '\f', ['v'] = '\v',
    };

    /// <summary>
    /// 从 src[i] 读一个 C# 字面量（普通 / 逐字 / 内插），返回 (内容, 结束下标)；不是字面量返回 null。
    /// 插值表达式按出现顺序替换成 {0}、{1}…（与 en.json 模板占位符一致）；表达式里的字符串字面量
    /// 收进 inner —— UiLoc 翻译模板时也会翻译捕获到的中文参数。
    /// </summary>
    private static (string Text, int End)? ReadCsString(string src, int i, List<string>? inner)
    {
        var dollar = false;
        var verbatim = false;
        while (i < src.Length && (src[i] == '$' || src[i] == '@'))
        {
            if (src[i] == '$') dollar = true; else verbatim = true;
            i++;
        }
        if (i >= src.Length || src[i] != '"') return null;
        if (i + 2 < src.Length && src[i + 1] == '"' && src[i + 2] == '"') return null; // 原始字符串：不支持
        i++;
        var outBuf = new StringBuilder();
        var args = 0;
        while (i < src.Length)
        {
            var c = src[i];
            if (dollar && c == '{')
            {
                if (i + 1 < src.Length && src[i + 1] == '{') { outBuf.Append('{'); i += 2; continue; }
                var depth = 1;
                var j = i + 1;
                while (j < src.Length && depth > 0)
                {
                    var cj = src[j];
                    if (cj == '"')
                    {
                        var nested = ReadCsString(src, j, null);
                        if (nested != null)
                        {
                            inner?.Add(nested.Value.Text);
                            j = nested.Value.End;
                            continue;
                        }
                    }
                    if (cj == '\'')
                    {
                        j += 2;
                        while (j < src.Length && src[j] != '\'') j += src[j] == '\\' ? 2 : 1;
                        j++;
                        continue;
                    }
                    depth += cj == '{' ? 1 : cj == '}' ? -1 : 0;
                    j++;
                }
                outBuf.Append('{').Append(args).Append('}');
                args++;
                i = j;
                continue;
            }
            if (dollar && c == '}' && i + 1 < src.Length && src[i + 1] == '}') { outBuf.Append('}'); i += 2; continue; }
            if (c == '"')
            {
                if (verbatim && i + 1 < src.Length && src[i + 1] == '"') { outBuf.Append('"'); i += 2; continue; }
                return (outBuf.ToString(), i + 1);
            }
            if (c == '\\' && !verbatim)
            {
                var nxt = i + 1 < src.Length ? src[i + 1] : '\0';
                if (Escapes.TryGetValue(nxt, out var mapped)) { outBuf.Append(mapped); i += 2; continue; }
                if (nxt == 'u' && i + 5 < src.Length
                    && int.TryParse(src.Substring(i + 2, 4), System.Globalization.NumberStyles.HexNumber, null, out var code))
                {
                    outBuf.Append((char)code);
                    i += 6;
                    continue;
                }
            }
            outBuf.Append(c);
            i++;
        }
        return null;
    }

    /// <summary>与 UiLoc.BuildTemplateRegex / gen-uiloc-data.py template_regex 相同的模板匹配规则。</summary>
    private static Regex TemplateRegex(string tpl)
    {
        var sb = new StringBuilder("^");
        for (var i = 0; i < tpl.Length;)
        {
            if (tpl[i] == '{')
            {
                var j = tpl.IndexOf('}', i + 1);
                if (j > i + 1 && tpl.Substring(i + 1, j - i - 1).All(char.IsDigit))
                {
                    sb.Append("(.+?)");
                    i = j + 1;
                    continue;
                }
            }
            sb.Append(Regex.Escape(tpl[i].ToString()));
            i++;
        }
        sb.Append('$');
        return new Regex(sb.ToString(), RegexOptions.Singleline | RegexOptions.Compiled);
    }

    private static string HtmlUnescape(string s) => s
        .Replace("&lt;", "<").Replace("&gt;", ">").Replace("&quot;", "\"")
        .Replace("&apos;", "'").Replace("&amp;", "&");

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
}
