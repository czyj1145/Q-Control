using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;

namespace QControl.Shared;

/// <summary>
/// 安装器 / 绿色版引导器的轻量本地化（net48 不能引用 net10 的 QControl.Core）。
/// 与主程序的 Loc 同一套口径：中文（含繁中）→ 中文，其余语言 → 英文；
/// 中文原文为 key 查英文词典，插值模板按 {0}/{1} 捕获回填。
/// </summary>
public static class UiLoc
{
    public enum Lang { Zh, En }

    private static readonly object Gate = new object();
    private static bool _loaded;
    private static Dictionary<string, string> _strings = new Dictionary<string, string>(StringComparer.Ordinal);
    private static Dictionary<string, string> _zhKeys = new Dictionary<string, string>(StringComparer.Ordinal);
    private static Dictionary<string, string> _enKeys = new Dictionary<string, string>(StringComparer.Ordinal);
    private static List<KeyValuePair<Regex, string>> _rules = new List<KeyValuePair<Regex, string>>();

    public static Lang Current { get; private set; } = Lang.Zh;

    public static bool IsEnglish => Current == Lang.En;

    /// <summary>自动识别：系统 UI 语言是中文（zh / zh-CN / zh-TW / zh-Hant …）用中文，否则英文。</summary>
    public static void ConfigureFromSystem(CultureInfo? culture = null)
    {
        // 调试 / 截图可强制指定：QCONTROL_LANG=en|zh
        var forced = Environment.GetEnvironmentVariable("QCONTROL_LANG");
        if (string.Equals(forced, "en", StringComparison.OrdinalIgnoreCase)) { Current = Lang.En; return; }
        if (string.Equals(forced, "zh", StringComparison.OrdinalIgnoreCase)) { Current = Lang.Zh; return; }
        var c = culture ?? CultureInfo.CurrentUICulture;
        Current = IsChinese(c) ? Lang.Zh : Lang.En;
    }

    public static bool IsChinese(CultureInfo? culture)
    {
        for (var c = culture; c != null && !string.IsNullOrEmpty(c.Name); c = c.Parent)
        {
            if (string.Equals(c.TwoLetterISOLanguageName, "zh", StringComparison.OrdinalIgnoreCase)) return true;
            if (c.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static string T(string? text)
    {
        if (text == null || text.Length == 0) return text ?? "";
        if (Current != Lang.En || !HasCjk(text)) return text;
        return Translate(text, 0);
    }

    public static string TKey(string key)
    {
        EnsureLoaded();
        if (Current == Lang.En)
            return _enKeys.TryGetValue(key, out var en) ? en : key;
        return _zhKeys.TryGetValue(key, out var zh) ? zh : key;
    }

    private static bool HasCjk(string s)
    {
        foreach (var ch in s)
            if ((ch >= '\u4e00' && ch <= '\u9fff')
                || (ch >= '\u3000' && ch <= '\u303f')
                || (ch >= '\uff00' && ch <= '\uffef')) return true;
        return false;
    }

    private static string Translate(string text, int depth)
    {
        EnsureLoaded();
        if (_strings.TryGetValue(text, out var exact)) return exact;
        foreach (var rule in _rules)
        {
            var m = rule.Key.Match(text);
            if (!m.Success) continue;
            var args = new object[m.Groups.Count - 1];
            for (var i = 1; i < m.Groups.Count; i++)
            {
                var cap = m.Groups[i].Value;
                args[i - 1] = depth < 2 && HasCjk(cap) ? Translate(cap, depth + 1) : cap;
            }
            try { return string.Format(CultureInfo.InvariantCulture, rule.Value, args); }
            catch (FormatException) { return rule.Value; }
        }
        return text;
    }

    private static void EnsureLoaded()
    {
        if (_loaded) return;
        lock (Gate)
        {
            if (_loaded) return;
            try
            {
                if (!TryLoadData(out var parts, out var pairCount, out var tripleCount))
                    throw new InvalidOperationException("UiLocData resource is missing or corrupted");

                var p = 0;
                for (var i = 0; i < pairCount; i++, p += 2)
                    if (parts[p].Length > 0) _strings[parts[p]] = parts[p + 1];

                for (var i = 0; i < tripleCount; i++, p += 3)
                {
                    _zhKeys[parts[p]] = parts[p + 1];
                    _enKeys[parts[p]] = parts[p + 2];
                }

                foreach (var kv in _strings)
                {
                    if (!Regex.IsMatch(kv.Key, @"\{\d+\}")) continue;
                    var rx = BuildTemplateRegex(kv.Key);
                    if (rx != null) _rules.Add(new KeyValuePair<Regex, string>(rx, kv.Value));
                }
                _rules.Sort((a, b) => b.Key.ToString().Length.CompareTo(a.Key.ToString().Length));
            }
            catch
            {
                _strings = new Dictionary<string, string>(StringComparer.Ordinal);
                _zhKeys = new Dictionary<string, string>(StringComparer.Ordinal);
                _enKeys = new Dictionary<string, string>(StringComparer.Ordinal);
                _rules = new List<KeyValuePair<Regex, string>>();
            }
            _loaded = true;
        }
    }

    // 数据由 scripts/gen-uiloc-data.py 从 Core/Localization/en.json 生成并压缩为嵌入资源：
    // 头 4 字节 "QLOC" + 版本 1 字节 + 两个 int32（StringPairs 对数 / KeyTriples 组数），
    // 其后是 UTF-8 的 NUL 分隔字符串表（先逐对中文/英文，再逐组 key/中文/英文）。
    private const string DataResource = "QControl.Shared.UiLocData.gz";

    private static bool TryLoadData(out string[] parts, out int pairCount, out int tripleCount)
    {
        parts = new string[0];
        pairCount = 0;
        tripleCount = 0;
        using (var res = typeof(UiLoc).Assembly.GetManifestResourceStream(DataResource))
        {
            if (res == null) return false;
            using (var gz = new GZipStream(res, CompressionMode.Decompress))
            using (var ms = new MemoryStream())
            {
                gz.CopyTo(ms);
                var buf = ms.ToArray();
                if (buf.Length < 13 || buf[0] != 'Q' || buf[1] != 'L' || buf[2] != 'O' || buf[3] != 'C' || buf[4] != 1)
                    return false;
                pairCount = ReadInt32(buf, 5);
                tripleCount = ReadInt32(buf, 9);
                if (pairCount < 0 || tripleCount < 0) return false;
                var want = (long)pairCount * 2 + (long)tripleCount * 3;
                if (want > int.MaxValue) return false;
                var table = Encoding.UTF8.GetString(buf, 13, buf.Length - 13).Split('\0');
                if (table.Length != want) return false;
                parts = table;
                return true;
            }
        }
    }

    private static int ReadInt32(byte[] buf, int offset)
    {
        return buf[offset] | (buf[offset + 1] << 8) | (buf[offset + 2] << 16) | (buf[offset + 3] << 24);
    }

    private static Regex? BuildTemplateRegex(string template)
    {
        var sb = new StringBuilder("^");
        var i = 0;
        while (i < template.Length)
        {
            if (template[i] == '{')
            {
                var j = template.IndexOf('}', i + 1);
                int n;
                if (j > i + 1 && int.TryParse(template.Substring(i + 1, j - i - 1), out n))
                {
                    sb.Append("(.+?)");
                    i = j + 1;
                    continue;
                }
            }
            sb.Append(Regex.Escape(template[i].ToString()));
            i++;
        }
        sb.Append('$');
        try { return new Regex(sb.ToString(), RegexOptions.Singleline); }
        catch { return null; }
    }
}
